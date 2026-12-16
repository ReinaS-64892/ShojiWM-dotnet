//! Driven by validate-nested through stdin. XDG pairs decoration mode with
//! xdg_surface.configure. KDE sends independent mode events.
use std::{
    io::{self, Write},
    os::fd::AsFd,
};
use wayland_client::{
    Connection, Dispatch, QueueHandle, WEnum, delegate_noop,
    globals::{GlobalListContents, registry_queue_init},
    protocol::{wl_buffer, wl_compositor, wl_registry, wl_shm, wl_shm_pool, wl_surface},
};
use wayland_protocols::xdg::{
    decoration::zv1::client::{
        zxdg_decoration_manager_v1::ZxdgDecorationManagerV1,
        zxdg_toplevel_decoration_v1::{self as decoration, Mode},
    },
    shell::client::{xdg_surface, xdg_toplevel, xdg_wm_base},
};

use wayland_protocols_misc::server_decoration::client::{
    org_kde_kwin_server_decoration as kde,
    org_kde_kwin_server_decoration_manager::OrgKdeKwinServerDecorationManager,
};

enum Policy {
    Xdg(decoration::ZxdgToplevelDecorationV1),
    Kde(kde::OrgKdeKwinServerDecoration),
}

#[derive(Default)]
struct State {
    ready: bool,
    pending: Option<Mode>,
    configured: Option<Mode>,
}

delegate_noop!(State: ignore wl_compositor::WlCompositor);
delegate_noop!(State: ignore wl_surface::WlSurface);
delegate_noop!(State: ignore wl_shm::WlShm);
delegate_noop!(State: ignore wl_shm_pool::WlShmPool);
delegate_noop!(State: ignore wl_buffer::WlBuffer);
delegate_noop!(State: ignore xdg_toplevel::XdgToplevel);
delegate_noop!(State: ignore ZxdgDecorationManagerV1);
delegate_noop!(State: ignore OrgKdeKwinServerDecorationManager);

impl Dispatch<kde::OrgKdeKwinServerDecoration, ()> for State {
    fn event(
        state: &mut Self,
        _: &kde::OrgKdeKwinServerDecoration,
        event: kde::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let kde::Event::Mode { mode } = event {
            state.configured = Some(match mode {
                WEnum::Value(kde::Mode::Client) => Mode::ClientSide,
                WEnum::Value(kde::Mode::Server) => Mode::ServerSide,
                other => panic!("unexpected KDE mode {other:?}"),
            });
        }
    }
}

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

impl Dispatch<decoration::ZxdgToplevelDecorationV1, ()> for State {
    fn event(
        state: &mut Self,
        _: &decoration::ZxdgToplevelDecorationV1,
        event: decoration::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let decoration::Event::Configure {
            mode: WEnum::Value(mode),
        } = event
        {
            state.pending = Some(mode);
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
            state.ready = true;
            if let Some(mode) = state.pending.take() {
                state.configured = Some(mode);
            }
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
    let surface = compositor.create_surface(q, ());
    let xdg = wm.get_xdg_surface(&surface, q, ());
    let top = xdg.get_toplevel(q, ());
    top.set_app_id("shoji.decoration.probe".into());
    let policy = match std::env::args().nth(1).as_deref() {
        Some("kde") => {
            let manager: OrgKdeKwinServerDecorationManager = globals.bind(q, 1..=1, ())?;
            Policy::Kde(manager.create(&surface, q, ()))
        }
        Some("xdg") => {
            let manager: ZxdgDecorationManagerV1 = globals.bind(q, 1..=1, ())?;
            Policy::Xdg(manager.get_toplevel_decoration(&top, q, ()))
        }
        _ => return Err("expected kde or xdg".into()),
    };
    let file = tempfile::tempfile()?;
    const SIZE: i32 = 160;
    let bytes = SIZE * SIZE * 4;
    file.set_len(bytes as u64)?;
    let pool = shm.create_pool(file.as_fd(), bytes, q, ());
    let buffer = pool.create_buffer(0, SIZE, SIZE, SIZE * 4, wl_shm::Format::Xrgb8888, q, ());
    let mut state = State::default();
    for command in io::stdin().lines() {
        state.configured = None;
        match (&policy, command?.as_str()) {
            (_, "initial") => surface.commit(),
            (Policy::Xdg(xdg), "request") => xdg.set_mode(Mode::ClientSide),
            (Policy::Xdg(xdg), "unset") => xdg.unset_mode(),
            (Policy::Kde(kde), "request") => kde.request_mode(kde::Mode::Client),
            (Policy::Kde(kde), "server") => kde.request_mode(kde::Mode::Server),
            (_, "metadata") => top.set_title("prefer-client".into()),
            (_, "reload") => (),
            (_, "quit") => break,
            (_, other) => panic!("unexpected probe command {other}"),
        }
        while !state.ready || state.configured.is_none() {
            queue.blocking_dispatch(&mut state)?;
        }
        surface.attach(Some(&buffer), 0, 0);
        surface.damage(0, 0, SIZE, SIZE);
        surface.commit();
        queue.roundtrip(&mut state)?;
        println!("{:?}", state.configured.unwrap());
        io::stdout().flush()?;
    }
    match policy {
        Policy::Xdg(xdg) => xdg.destroy(),
        Policy::Kde(kde) => kde.release(),
    }
    top.destroy();
    xdg.destroy();
    surface.destroy();
    conn.flush()?;
    Ok(())
}
