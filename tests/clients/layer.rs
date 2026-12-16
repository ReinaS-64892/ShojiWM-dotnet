//! A transparent layer and a transparent child popup. Only compositor effects add color.
use std::os::fd::AsFd;
use wayland_client::{
    Connection, Dispatch, QueueHandle, delegate_noop,
    globals::{GlobalListContents, registry_queue_init},
    protocol::{wl_buffer, wl_compositor, wl_registry, wl_shm, wl_shm_pool, wl_surface},
};
use wayland_protocols::xdg::shell::client::{xdg_popup, xdg_positioner, xdg_surface, xdg_wm_base};
use wayland_protocols_wlr::layer_shell::v1::client::{
    zwlr_layer_shell_v1 as shell, zwlr_layer_surface_v1 as layer,
};
#[derive(Default)]
struct State {
    layer_ready: bool,
    popup_ready: bool,
}
delegate_noop!(State: ignore shell::ZwlrLayerShellV1);
delegate_noop!(State: ignore xdg_positioner::XdgPositioner);
delegate_noop!(State: ignore wl_compositor::WlCompositor);
delegate_noop!(State: ignore wl_surface::WlSurface);
delegate_noop!(State: ignore wl_shm::WlShm);
delegate_noop!(State: ignore wl_shm_pool::WlShmPool);
delegate_noop!(State: ignore wl_buffer::WlBuffer);
impl Dispatch<wl_registry::WlRegistry, GlobalListContents> for State {
    fn event(
        _: &mut Self,
        _: &wl_registry::WlRegistry,
        _: wl_registry::Event,
        _: &GlobalListContents,
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
    }
}

impl Dispatch<xdg_wm_base::XdgWmBase, ()> for State {
    fn event(
        _: &mut Self,
        wm: &xdg_wm_base::XdgWmBase,
        event: xdg_wm_base::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let xdg_wm_base::Event::Ping { serial } = event {
            wm.pong(serial);
        }
    }
}

impl Dispatch<layer::ZwlrLayerSurfaceV1, ()> for State {
    fn event(
        state: &mut Self,
        surface: &layer::ZwlrLayerSurfaceV1,
        event: layer::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        match event {
            layer::Event::Configure { serial, .. } => {
                surface.ack_configure(serial);
                state.layer_ready = true;
            }
            layer::Event::Closed => panic!("layer closed"),
            _ => {}
        }
    }
}
impl Dispatch<xdg_surface::XdgSurface, ()> for State {
    fn event(
        state: &mut Self,
        surface: &xdg_surface::XdgSurface,
        event: xdg_surface::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let xdg_surface::Event::Configure { serial } = event {
            surface.ack_configure(serial);
            state.popup_ready = true;
        }
    }
}
impl Dispatch<xdg_popup::XdgPopup, ()> for State {
    fn event(
        _: &mut Self,
        _: &xdg_popup::XdgPopup,
        event: xdg_popup::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let xdg_popup::Event::PopupDone = event {
            panic!("popup dismissed");
        }
    }
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    let conn = Connection::connect_to_env()?;
    let (globals, mut queue) = registry_queue_init::<State>(&conn)?;
    let q = &queue.handle();
    let compositor: wl_compositor::WlCompositor = globals.bind(q, 1..=4, ())?;
    let wm: xdg_wm_base::XdgWmBase = globals.bind(q, 1..=1, ())?;
    let shm: wl_shm::WlShm = globals.bind(q, 1..=1, ())?;
    let shell: shell::ZwlrLayerShellV1 = globals.bind(q, 1..=1, ())?;
    const WIDTH: i32 = 160;
    const HEIGHT: i32 = 40;
    let file = tempfile::tempfile()?;
    let bytes = WIDTH * HEIGHT * 4;
    file.set_len(bytes as u64)?;
    let pool = shm.create_pool(file.as_fd(), bytes, q, ());
    let map = |s: &wl_surface::WlSurface| {
        let buffer =
            pool.create_buffer(0, WIDTH, HEIGHT, WIDTH * 4, wl_shm::Format::Argb8888, q, ());
        s.attach(Some(&buffer), 0, 0);
        s.damage(0, 0, WIDTH, HEIGHT);
        s.commit();
    };
    let mut state = State::default();
    let bar = compositor.create_surface(q, ());
    let role = shell.get_layer_surface(
        &bar,
        None,
        shell::Layer::Top,
        "shoji.layer.probe".into(),
        q,
        (),
    );
    role.set_anchor(layer::Anchor::Top | layer::Anchor::Left);
    role.set_size(WIDTH as u32, HEIGHT as u32);
    role.set_margin(10, 0, 0, 700);
    bar.commit();
    while !state.layer_ready {
        queue.blocking_dispatch(&mut state)?;
    }
    map(&bar);
    queue.roundtrip(&mut state)?;
    let child = compositor.create_surface(q, ());
    let xdg = wm.get_xdg_surface(&child, q, ());
    let pos = wm.create_positioner(q, ());
    pos.set_size(WIDTH, HEIGHT);
    pos.set_anchor_rect(0, 0, WIDTH, HEIGHT);
    pos.set_anchor(xdg_positioner::Anchor::BottomLeft);
    pos.set_gravity(xdg_positioner::Gravity::BottomRight);
    let popup = xdg.get_popup(None, &pos, q, ());
    role.get_popup(&popup);
    child.commit();
    while !state.popup_ready {
        queue.blocking_dispatch(&mut state)?;
    }
    xdg.set_window_geometry(0, 0, WIDTH, HEIGHT);
    map(&child);
    queue.roundtrip(&mut state)?;
    // The harness closes stdin once it has sampled both surfaces after reload.
    std::io::stdin().read_line(&mut String::new())?;
    popup.destroy();
    xdg.destroy();
    child.destroy();
    role.destroy();
    bar.destroy();
    queue.roundtrip(&mut state)?;
    Ok(())
}
