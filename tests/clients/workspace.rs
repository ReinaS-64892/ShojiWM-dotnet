//! Check both sides of an ext-workspace activation, at manager.done boundaries.
use std::collections::HashMap;
use wayland_client::{
    Connection, Dispatch, QueueHandle, WEnum, delegate_noop, event_created_child,
    globals::{GlobalListContents, registry_queue_init},
    protocol::wl_registry,
};
use wayland_protocols::ext::workspace::v1::client::{
    ext_workspace_group_handle_v1::ExtWorkspaceGroupHandleV1 as Group,
    ext_workspace_handle_v1::{self as workspace, ExtWorkspaceHandleV1 as Handle},
    ext_workspace_manager_v1::{self as manager, ExtWorkspaceManagerV1 as Manager},
};

#[derive(Default)]
struct State {
    spaces: HashMap<Handle, (String, bool)>,
    done: bool,
}
delegate_noop!(State: ignore Group);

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

impl Dispatch<Manager, ()> for State {
    event_created_child!(State, Manager, [
        manager::EVT_WORKSPACE_GROUP_OPCODE => (Group, ()),
        manager::EVT_WORKSPACE_OPCODE => (Handle, ()),
    ]);
    fn event(
        s: &mut Self,
        _: &Manager,
        event: manager::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let manager::Event::Done = event {
            s.done = true;
        }
    }
}

impl Dispatch<Handle, ()> for State {
    fn event(
        s: &mut Self,
        h: &Handle,
        event: workspace::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        match event {
            workspace::Event::Id { id } => s.spaces.entry(h.clone()).or_default().0 = id,
            workspace::Event::State {
                state: WEnum::Value(flags),
            } => {
                s.spaces.entry(h.clone()).or_default().1 = flags.contains(workspace::State::Active)
            }
            workspace::Event::Removed => {
                s.spaces.remove(h);
            }
            _ => {}
        }
    }
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let conn = Connection::connect_to_env()?;
    let (globals, mut queue) = registry_queue_init::<State>(&conn)?;
    let manager: Manager = globals.bind(&queue.handle(), 1..=1, ())?;
    let mut s = State::default();
    let mut args = std::env::args().skip(1);
    let before = args.next().unwrap();
    let after = args.next().unwrap();
    let count: usize = args
        .next()
        .map(|value| value.parse())
        .transpose()?
        .unwrap_or(2);
    for expected in [&before, &after] {
        while !s.done {
            queue.blocking_dispatch(&mut s)?;
        }
        s.done = false;
        assert_eq!(s.spaces.len(), count);
        let active: Vec<_> = s
            .spaces
            .values()
            .filter(|(_, active)| *active)
            .map(|(name, _)| name)
            .collect();
        assert_eq!(active, [expected]);
        if expected == &before {
            let (handle, _) = s
                .spaces
                .iter()
                .find(|(_, (id, _))| id == &after)
                .expect("missing target workspace");
            handle.activate();
            manager.commit();
        }
    }
    Ok(())
}
