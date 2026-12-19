//! Exercises the real launcher/trait/host boundary without starting a compositor.
use shojiwm_dotnet::DotNetLauncher;
use shojiwm_lib::{
    runtime_api::{
        ConfigRuntime, DecorationRequest, HostMessage, LaunchContext, ReloadPreparation,
        RuntimeEvent, RuntimeHost, RuntimeLauncher, RuntimeReply, RuntimeRequest,
    },
    ssd::{
        DecorationNode, DecorationNodeKind, WaylandWindowAction, WaylandWindowSnapshot,
        WindowAction,
    },
};
use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
};

fn await_preparation(host: &RuntimeHost) -> Result<(), String> {
    let start = std::time::Instant::now();
    loop {
        while let Some(message) = host.pop() {
            if let HostMessage::ReloadReady(result) = message {
                return result;
            }
        }
        assert!(
            start.elapsed() < std::time::Duration::from_secs(125),
            "reload timed out"
        );
        std::thread::sleep(std::time::Duration::from_millis(10));
    }
}

fn reload(runtime: &mut dyn ConfigRuntime, host: &RuntimeHost) -> Result<(), String> {
    assert!(matches!(
        runtime.prepare_reload().map_err(|e| e.to_string())?,
        ReloadPreparation::Pending
    ));
    await_preparation(host)?;
    runtime.reload().map_err(|e| e.to_string())
}

struct Directory(PathBuf);
impl Directory {
    fn new() -> Self {
        let dir = std::env::temp_dir().join(format!(
            "shoji-runtime-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir(&dir).unwrap();
        Self(dir)
    }
}
impl Drop for Directory {
    fn drop(&mut self) {
        fs::remove_dir_all(&self.0).unwrap();
    }
}

fn label(node: &DecorationNode) -> Option<&str> {
    if let DecorationNodeKind::Label(label) = &node.kind {
        return Some(&label.text);
    }
    node.children.iter().find_map(label)
}
fn handler(node: &DecorationNode) -> Option<&str> {
    if let DecorationNodeKind::Button(button) = &node.kind
        && let WindowAction::RuntimeHandler(id) = &button.action
    {
        return Some(id);
    }
    node.children.iter().find_map(handler)
}
fn key(id: &str) -> RuntimeRequest<'_> {
    RuntimeRequest::Input(shojiwm_lib::runtime_api::InputRequest::KeyBinding { binding_id: id })
}

fn request_handler(id: &str) -> RuntimeRequest<'_> {
    RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
        window_id: "1",
        handler_id: id,
    })
}
fn evaluate(
    runtime: &mut dyn shojiwm_lib::runtime_api::ConfigRuntime,
    window: &WaylandWindowSnapshot,
) -> DecorationNode {
    let reply = runtime
        .request(
            1234.0,
            RuntimeRequest::Decoration(DecorationRequest::Evaluate {
                window,
                preview: false,
            }),
        )
        .unwrap();
    let RuntimeReply::Evaluation(result) = reply else {
        panic!("wrong evaluation reply");
    };
    result.node
}

#[test]
#[ignore = "requires built .NET projects and SHOJI_TEST_DOTNET_RUNTIME / SHOJI_TEST_DOTNET_FIXTURE"]
fn real_launcher_lifecycle_host_reload_rollback_and_shutdown() {
    let bootstrap = PathBuf::from(std::env::var_os("SHOJI_TEST_DOTNET_RUNTIME").unwrap())
        .canonicalize()
        .unwrap();
    let original = PathBuf::from(std::env::var_os("SHOJI_TEST_DOTNET_FIXTURE").unwrap())
        .canonicalize()
        .unwrap();
    let directory = Directory::new();
    let config_dir = directory.0.join("config");
    fs::create_dir(&config_dir).unwrap();
    for entry in fs::read_dir(original.parent().unwrap()).unwrap() {
        let entry = entry.unwrap();
        if entry.file_type().unwrap().is_file() {
            fs::copy(entry.path(), config_dir.join(entry.file_name())).unwrap();
        }
    }
    let config = config_dir.join(original.file_name().unwrap());
    let ipc = directory.0.join("runtime.sock");
    // A previous compositor exited without unlinking its IPC socket.
    drop(std::os::unix::net::UnixListener::bind(&ipc).unwrap());
    assert!(ipc.exists());
    let occupied = directory.0.join("runtime.sock.occupied");
    fs::write(&occupied, "preserve").unwrap();
    let traces = directory.0.join("threads.log");
    let disposal = directory.0.join("disposal.log");
    let settings = |text: &str, failure: &str| {
        fs::write(
            config_dir.join("fixture-settings.json"),
            serde_json::to_vec(&serde_json::json!({
                "text": text, "failure": failure, "threadMarker": traces, "marker": disposal, "ipc": ipc,
            }))
            .unwrap(),
        )
        .unwrap();
    };
    settings("initial", "");
    let host = RuntimeHost::detached();
    let context = LaunchContext {
        config_path: Some(config),
        runtime_dir: bootstrap.parent().map(Path::to_owned),
        dev: false,
        extra: BTreeMap::new(),
        host: host.clone(),
    };
    let mut runtime = DotNetLauncher.launch(context);
    assert!(!traces.exists(), "launcher executed config before preload");
    runtime.preload().unwrap();
    runtime.preload().unwrap();
    assert_eq!(
        fs::read_to_string(&traces).unwrap().lines().count(),
        1,
        "preload called OnEnable or loaded twice"
    );
    assert!(host.pop().is_none());
    runtime.enable().unwrap();
    runtime.enable().unwrap();
    let Some(HostMessage::Env(env)) = host.pop() else {
        panic!("missing initial environment")
    };
    assert_eq!(
        env.publish,
        ["SHOJI_TEST_SHARED", "XCURSOR_SIZE", "XCURSOR_THEME"]
    );
    assert_eq!(env.operations.len(), 4);
    assert_eq!(env.operations[2].value.as_deref(), Some("test"));
    assert_eq!(env.operations[3].value.as_deref(), Some("32"));
    assert!(
        matches!(host.pop(), Some(HostMessage::Cursor(cursor)) if cursor.theme == "test" && cursor.size == 32 && !cursor.reload)
    );
    assert_eq!(env.operations[0].key, "SHOJI_TEST_SHARED");
    assert_eq!(env.operations[0].value.as_deref(), Some("設定"));
    assert_eq!(env.operations[1].key, "SHOJI_TEST_REMOVED");
    assert!(env.operations[1].value.is_none());
    let Some(HostMessage::Workspace(config)) = host.pop() else {
        panic!("missing workspace config")
    };
    assert_eq!(config.groups.len(), 1);
    let group = &config.groups[0];
    assert_eq!(group.id, "desk");
    assert_eq!(group.outputs, ["DP-1", "DP-2"]);
    assert_eq!(group.workspaces.len(), 2);
    assert!(group.workspaces[0].active);
    let work = &group.workspaces[1];
    assert_eq!((&*work.id, &*work.name), ("作業", "Work"));
    assert_eq!(work.coordinates, [1, 0]);
    assert!(work.urgent && work.hidden && !work.active);
    let Some(HostMessage::KeyBindings(keys)) = host.pop() else {
        panic!("missing initial bindings")
    };
    assert!(
        matches!(host.pop(), Some(HostMessage::Pointer(pointer)) if pointer.window_move_modifier.as_deref() == Some("Super+Shift") && pointer.window_resize_modifier.as_deref() == Some("Alt"))
    );
    assert_eq!(keys.entries.len(), 3);
    let tap = keys.entries.iter().find(|key| key.id == "tap").unwrap();
    assert_eq!(
        tap.on,
        shojiwm_lib::runtime_key_binding::RuntimeKeyBindingPhase::Release
    );
    assert!(
        keys.entries
            .iter()
            .any(|key| key.id == "操作" && key.shortcut == "Super+F2")
    );
    assert!(
        keys.entries
            .iter()
            .any(|key| key.shortcut == "Super+WheelScrollUp")
    );
    use shojiwm_lib::runtime_process::{
        RuntimeProcessEntry, RuntimeProcessLaunch, RuntimeProcessReloadPolicy,
        RuntimeProcessRestartPolicy, RuntimeProcessRunPolicy,
    };
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if filter.pointer_move && filter.pointer_move_async && filter.gesture_swipe && filter.gesture_swipe_async)
    );
    let Some(HostMessage::Process(processes)) = host.pop() else {
        panic!("missing process config")
    };
    assert_eq!(processes.entries.len(), 2);
    assert!(
        matches!(&processes.entries[0], RuntimeProcessEntry::Service {
        id, launch: RuntimeProcessLaunch::Shell { command }, restart: RuntimeProcessRestartPolicy::OnFailure,
        reload: RuntimeProcessReloadPolicy::AlwaysRestart, ..
    } if id == "daemon" && command == "printf test")
    );
    assert!(matches!(&processes.entries[1], RuntimeProcessEntry::Once {
        id, launch: RuntimeProcessLaunch::Command { command }, cwd: Some(cwd), env,
        run_policy: RuntimeProcessRunPolicy::OncePerConfigVersion
    } if id == "session" && command == &["once", "日本語"] && env["DEMO"] == "値" && Path::new(cwd) == config_dir.join("subdir")));
    assert!(matches!(host.pop(), Some(HostMessage::Debug(update)) if !update.fps_counter));
    let Some(HostMessage::ProcessActions(startup)) = host.pop() else {
        panic!("missing startup")
    };
    assert_eq!(startup.len(), 1);
    assert!(
        matches!(&startup[0].launch, RuntimeProcessLaunch::Command { command } if command == &["startup"])
    );
    assert!(host.pop().is_none());
    let rect = shojiwm_lib::ssd::WindowPositionSnapshot {
        x: 0.5,
        y: 0.0,
        width: 800.0,
        height: 600.0,
    };
    let window = WaylandWindowSnapshot {
        id: "1".into(),
        title: "Kitty 日本語".into(),
        app_id: Some("kitty".into()),
        position: rect,
        rect,
        is_focused: true,
        is_floating: true,
        is_maximized: false,
        is_fullscreen: false,
        is_xwayland: false,
        decoration: Default::default(),
        size_constraints: Default::default(),
        is_resizable: true,
        is_transient: false,
        parent_id: None,
        icon: None,
        interaction: Default::default(),
    };
    exercise_surface_effects(runtime.as_mut());
    exercise_policy(runtime.as_mut(), &window, true);
    assert!(!fs::read_to_string(&traces).unwrap().contains("open-1:"));
    exercise_window_requests(runtime.as_mut(), &host, &window, &traces);
    exercise_preconfigured_component(runtime.as_mut(), &host, &window, &traces);
    exercise_window_lifecycle(runtime.as_mut(), &host, &window, &traces, &config_dir);
    let background = |runtime: &mut dyn ConfigRuntime| {
        let RuntimeReply::BackgroundEffect(effect) = runtime
            .request(
                0.,
                RuntimeRequest::Effect(shojiwm_lib::runtime_api::EffectRequest::Background),
            )
            .unwrap()
        else {
            panic!("missing background reply")
        };
        effect.map(|value| value.effect.capture_padding)
    };
    assert_eq!(background(runtime.as_mut()), Some(7));
    let tree = evaluate(runtime.as_mut(), &window);
    assert_eq!(label(&tree), Some("initial"));
    let old_handler = handler(&tree).unwrap().to_string();
    let mut changed = window.clone();
    changed.title = "patch-label".into();
    let mut cached = |snapshot: &WaylandWindowSnapshot, force_full| {
        let result = runtime
            .request(
                1234.,
                RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                    window_id: "1",
                    window: Some(snapshot),
                    force_full,
                }),
            )
            .unwrap();
        let RuntimeReply::CachedEvaluation(result) = result else {
            panic!("unexpected cached reply")
        };
        result
    };
    let patched = cached(&changed, false);
    assert!(patched.window_effects.is_none());
    assert!(patched.node.is_none() && !patched.managed_window_only);
    assert_eq!(patched.dirty_node_ids, ["root.Label[0]"]);
    assert_eq!(patched.node_patches.len(), 1);
    assert_eq!(
        label(patched.node_patches[0].replacement_node().unwrap()),
        Some("差分")
    );
    let unchanged = cached(&changed, false);
    assert!(
        unchanged.managed_window_only
            && unchanged.node.is_none()
            && unchanged.node_patches.is_empty()
    );
    let full = cached(&window, true);
    assert_eq!(
        handler(full.node.as_ref().unwrap()),
        Some(old_handler.as_str())
    );
    assert!(full.node_patches.is_empty());
    let effects = full.window_effects.unwrap();
    let behind = effects.behind.unwrap();
    assert_eq!(behind.outsets.right, 6);
    assert!(matches!(
        behind.effect.input,
        shojiwm_lib::ssd::EffectInput::WindowSource(
            shojiwm_lib::ssd::WindowSourceInclude::RootSurface
        )
    ));
    let front = effects.in_front.unwrap();
    assert_eq!((front.outsets.left, front.outsets.top), (3, 0));
    assert!(effects.replace.is_some() && effects.behind_root_surface.is_some());
    assert!(effects.replace_subsurfaces.is_some() && effects.behind_subsurfaces.is_some());
    exercise_pointer_hooks(runtime.as_mut(), &host, &traces);
    let mut rejected = window.clone();
    rejected.title = "reject-native-render".into();
    let failure = runtime.request(
        1234.5,
        RuntimeRequest::Decoration(DecorationRequest::Evaluate {
            window: &rejected,
            preview: false,
        }),
    );
    assert!(matches!(failure, Err(error) if error.to_string().contains("FontWeight")));
    // The visible button must still close the window, even though the rejected
    // tree reused its ID for a focus callback.
    let reply = runtime
        .request(1235.0, request_handler(&old_handler))
        .unwrap();
    assert!(
        matches!(reply, RuntimeReply::Handler(reply) if reply.invoked && reply.window_effects.is_some() && reply.actions.len() == 1 && reply.actions[0].action == WaylandWindowAction::Close)
    );
    let cached = runtime
        .request(
            1236.0,
            RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                window_id: "1",
                window: None,
                force_full: false,
            }),
        )
        .unwrap();
    assert!(
        matches!(cached, RuntimeReply::CachedEvaluation(reply) if reply.node.is_none() && reply.actions.is_empty())
    );
    assert!(matches!(
        runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if !tick.dirty && tick.next_poll_in_ms.is_none()
    ));
    assert!(matches!(runtime.request(0.0, key("missing")).unwrap(),
        RuntimeReply::KeyBinding(reply) if !reply.invoked && reply.actions.is_empty()));
    assert!(matches!(runtime.request(0.0, key("操作")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.invoked && reply.actions.len() == 1 && reply.actions[0].action == WaylandWindowAction::Focus));
    assert!(matches!(runtime.request(0.0, key("wheel")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.invoked));
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations.len() == 3 && env.operations[0].value.as_deref() == Some("wheel") && env.publish == ["XCURSOR_SIZE", "XCURSOR_THEME"])
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Cursor(cursor)) if cursor.theme == "test" && cursor.size == 32 && cursor.reload)
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Pointer(pointer)) if pointer.window_move_modifier.as_deref() == Some("Super+Shift") && pointer.window_resize_modifier.as_deref() == Some("Ctrl"))
    );
    let Some(HostMessage::Process(live)) = host.pop() else {
        panic!("missing process registration from key callback")
    };
    assert!(matches!(live.entries.as_slice(), [
        RuntimeProcessEntry::Service { id, launch: RuntimeProcessLaunch::Command { command },
            cwd: Some(cwd), restart: RuntimeProcessRestartPolicy::Never, .. },
        RuntimeProcessEntry::Once { id: extra, run_policy: RuntimeProcessRunPolicy::OncePerSession, .. },
        retained,
    ] if id == "daemon" && command == &["updated"] && Path::new(cwd) == config_dir.join("work")
        && extra == "extra" && retained == &processes.entries[1]));
    let Some(HostMessage::ProcessActions(actions)) = host.pop() else {
        panic!("missing spawn")
    };
    assert_eq!(actions.len(), 1);
    assert_eq!(
        actions[0].cwd.as_deref().map(Path::new),
        Some(config_dir.join("work").as_path())
    );
    assert!(
        matches!(&actions[0].launch, RuntimeProcessLaunch::Command { command } if command == &["terminal", "two words"])
    );
    exercise_animation_frames(runtime.as_mut(), &host);
    let mut subscriber = window.clone();
    subscriber.id = "5".into();
    assert_eq!(
        label(&evaluate(runtime.as_mut(), &subscriber)),
        Some("count=0")
    );
    // Focus is an effect input only. Refresh it even when the managed
    // runtime and the evaluator agree that the composition tree is unchanged.
    for focused in [false, true] {
        subscriber.is_focused = focused;
        let update = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
            window_id: "5",
            window: Some(&subscriber),
            force_full: false,
        });
        assert!(matches!(runtime.request(2000., update).unwrap(),
            RuntimeReply::CachedEvaluation(reply) if reply.managed_window_only &&
                reply.node.is_none() && reply.node_patches.is_empty() &&
                reply.window_effects.is_some() != focused));
    }
    let mut opacity_window = window.clone();
    opacity_window.id = "6".into();
    assert_eq!(
        label(&evaluate(runtime.as_mut(), &opacity_window)),
        Some(opacity_window.title.as_str())
    );
    opacity_window.title = "new title".into();
    opacity_window.is_focused = false;
    let title_update = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
        window_id: "6",
        window: Some(&opacity_window),
        force_full: false,
    });
    assert!(matches!(runtime.request(2000., title_update).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if !reply.managed_window.interactive
            && reply.node_patches.len() == 1
            && label(reply.node_patches[0].replacement_node().unwrap()) == Some("new title")));
    let cached_opacity = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
        window_id: "6",
        window: None,
        force_full: false,
    });
    let cached_signal = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
        window_id: "5",
        window: None,
        force_full: false,
    });
    assert!(matches!(runtime.request(2000.25, key("tap")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.invoked && reply.dirty && reply.dirty_window_ids == ["5", "6"]
        && reply.dirty_managed_window_ids == ["6"]
        && reply.dirty_window_node_ids.len() == 1
        && reply.dirty_window_node_ids["5"] == ["root.Box[0]", "root.Label[2]"]
        && reply.next_poll_in_ms == Some(10)));
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("2000.25"))
    );
    assert!(matches!(runtime.request(2001., cached_opacity).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.managed_window_only && reply.node.is_none()
            && reply.node_patches.is_empty() && reply.managed_window.transform.opacity == 0.5));
    assert!(matches!(runtime.request(2001., cached_signal).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.node_patches.len() == 2 &&
        label(reply.node_patches[0].replacement_node().unwrap()) == Some("count=1") &&
        label(reply.node_patches[1].replacement_node().unwrap()) == Some("count=1") &&
        reply.node_patches[1].replacement_node().unwrap().style.opacity == Some(0.5)));
    assert!(matches!(runtime.request(2002., cached_signal).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.node_patches.is_empty() && reply.managed_window_only));
    assert!(
        matches!(runtime.request(2007.75, RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if !tick.dirty && tick.next_poll_in_ms == Some(3))
    );
    assert!(matches!(runtime.request(1999., key("missing")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.next_poll_in_ms == Some(3)));
    assert!(
        matches!(runtime.request(2010.25, RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.dirty && tick.runtime_dirty && tick.dirty_window_ids == ["5", "6"]
        && tick.dirty_managed_window_ids == ["6"]
        && tick.dirty_window_node_ids["5"] == ["root.Box[0]", "root.Label[2]"]
        && tick.next_poll_in_ms == Some(50)
        && tick.actions.len() == 1 && tick.actions[0].action == WaylandWindowAction::Focus)
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("2010.25"))
    );
    assert!(matches!(runtime.request(2011., cached_signal).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.node_patches.len() == 2 &&
        label(reply.node_patches[0].replacement_node().unwrap()) == Some("count=2") &&
        reply.node_patches[1].replacement_node().unwrap().style.opacity == Some(1.0)));
    assert!(matches!(runtime.request(2011., cached_opacity).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.managed_window_only && reply.node.is_none()
            && reply.node_patches.is_empty() && reply.managed_window.transform.opacity == 1.0));
    let rendered = || fs::read_to_string(&traces).unwrap();
    assert_eq!(rendered().matches("opacity-root:").count(), 1);
    assert_eq!(rendered().matches("counter-label:").count(), 3);
    assert_eq!(rendered().matches("counter-root:").count(), 1);
    assert_eq!(rendered().matches("counter-client:").count(), 1);
    let full = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
        window_id: "5",
        window: None,
        force_full: true,
    });
    assert!(matches!(runtime.request(2011.5, full).unwrap(),
        RuntimeReply::CachedEvaluation(reply) if reply.node.is_some() && reply.node_patches.is_empty()));
    assert_eq!(rendered().matches("counter-label:").count(), 4);
    assert_eq!(rendered().matches("counter-root:").count(), 2);
    assert_eq!(rendered().matches("counter-client:").count(), 2);
    runtime
        .request(
            2012.,
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "6" }),
        )
        .unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("6"))
    );
    runtime
        .request(
            2012.,
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "5" }),
        )
        .unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("5"))
    );
    evaluate(runtime.as_mut(), &window);
    use std::io::{BufRead, BufReader, Write};
    use std::os::unix::net::UnixStream;
    let connect = || {
        let stream = UnixStream::connect(&ipc).unwrap();
        stream
            .set_read_timeout(Some(std::time::Duration::from_secs(3)))
            .unwrap();
        BufReader::new(stream)
    };
    let read = |stream: &mut BufReader<UnixStream>| {
        let mut line = String::new();
        stream.read_line(&mut line).unwrap();
        serde_json::from_str::<serde_json::Value>(&line).unwrap()
    };
    let tick_ipc = |runtime: &mut dyn ConfigRuntime| {
        let start = std::time::Instant::now();
        while !host.take_wake_request() {
            assert!(
                start.elapsed().as_secs() < 3,
                "IPC did not wake the compositor"
            );
            std::thread::sleep(std::time::Duration::from_millis(1));
        }
        runtime.request(0., RuntimeRequest::SchedulerTick).unwrap()
    };
    let mut client = connect();
    writeln!(client.get_mut(), r#"{{"id":1,"method":"generation"}}"#).unwrap();
    tick_ipc(runtime.as_mut());
    assert_eq!(
        read(&mut client),
        serde_json::json!({"id":1,"result":"initial"})
    );
    for failure in [
        "constructor",
        "restore",
        "enable",
        "render",
        "tree",
        "background",
        "effect",
        "key",
        "size",
        "pointer",
        "ipc",
    ] {
        settings("rejected", failure);
        assert!(
            reload(runtime.as_mut(), &host).is_err(),
            "reload accepted {failure}"
        );
        assert!(
            host.pop().is_none(),
            "candidate config escaped before commit"
        );
        assert_eq!(background(runtime.as_mut()), Some(7));
        assert!(matches!(runtime.request(0.0, key("操作")).unwrap(),
            RuntimeReply::KeyBinding(reply) if reply.invoked && reply.actions[0].action == WaylandWindowAction::Focus));
        assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("initial"));
        assert!(
            matches!(runtime.request(0.0, request_handler(&old_handler)).unwrap(), RuntimeReply::Handler(reply) if reply.invoked)
        );
    }
    assert_eq!(fs::read_to_string(occupied).unwrap(), "preserve");
    writeln!(client.get_mut(), r#"{{"id":2,"method":"generation"}}"#).unwrap();
    tick_ipc(runtime.as_mut());
    assert_eq!(
        read(&mut client),
        serde_json::json!({"id":2,"result":"initial"})
    );
    use shojiwm_lib::runtime_api::WorkspaceRequest;
    use shojiwm_lib::runtime_workspace::RuntimeWorkspaceActivateRequestSnapshot;
    let activate = |runtime: &mut dyn ConfigRuntime, id: &str, group: Option<&str>| {
        let event = RuntimeWorkspaceActivateRequestSnapshot {
            workspace_id: id.into(),
            group_id: group.map(str::to_owned),
        };
        let reply = runtime
            .request(
                0.0,
                RuntimeRequest::Workspace(WorkspaceRequest::Activate(&event)),
            )
            .unwrap();
        let RuntimeReply::Handler(reply) = reply else {
            panic!("unexpected workspace reply")
        };
        reply
    };
    // Failed reloads must preserve the previous generation's listeners.
    for (id, group) in [("作業", Some("desk")), ("main", None)] {
        let reply = activate(runtime.as_mut(), id, group);
        assert!(
            reply.invoked
                && reply.actions.len() == 1
                && reply.actions[0].action == WaylandWindowAction::Focus
        );
        let Some(HostMessage::Workspace(update)) = host.pop() else {
            panic!("missing workspace change")
        };
        for workspace in update.groups[0].workspaces.iter() {
            assert_eq!(workspace.active, workspace.id == id);
        }
        assert!(host.pop().is_none());
    }
    // Failed reloads preserve polls. A late tick runs a poll only once.
    assert!(
        matches!(runtime.request(2300., RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if !tick.dirty && tick.next_poll_in_ms == Some(50)
        && tick.actions.len() == 1 && tick.actions[0].action == WaylandWindowAction::Close)
    );
    writeln!(client.get_mut(), r#"{{"id":10,"method":"pending"}}"#).unwrap();
    tick_ipc(runtime.as_mut());
    settings("after", "");
    reload(runtime.as_mut(), &host).unwrap();
    assert!(
        client.fill_buf().unwrap().is_empty(),
        "old connection survived commit"
    );
    assert_eq!(background(runtime.as_mut()), None);
    assert!(matches!(host.pop(), Some(HostMessage::Workspace(config)) if config.groups.is_empty()));
    assert!(!activate(runtime.as_mut(), "main", None).invoked);
    assert!(
        matches!(host.pop(), Some(HostMessage::KeyBindings(update)) if update.entries.len() == 1 && update.entries[0].id == "new")
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Pointer(pointer)) if pointer.window_move_modifier.is_none() && pointer.window_resize_modifier.is_none())
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if !filter.pointer_move && !filter.pointer_move_async && !filter.gesture_swipe && !filter.gesture_swipe_async)
    );
    assert!(matches!(host.pop(), Some(HostMessage::Process(update)) if update.entries.is_empty()));
    assert!(matches!(host.pop(), Some(HostMessage::Debug(update)) if update.fps_counter));
    assert!(host.pop().is_none());
    assert!(
        matches!(runtime.request(2400., RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.next_poll_in_ms.is_none() && tick.actions.is_empty())
    );
    let mut client = connect();
    let mut second = connect();
    writeln!(second.get_mut(), r#"{{"id":3,"method":"generation"}}"#).unwrap();
    tick_ipc(runtime.as_mut());
    assert_eq!(
        read(&mut second),
        serde_json::json!({"id":3,"result":"after"})
    );
    writeln!(client.get_mut(), r#"{{"method":"notify","params":7}}"#).unwrap();
    tick_ipc(runtime.as_mut());
    assert_eq!(
        read(&mut client),
        serde_json::json!({"event":"private","payload":7})
    );
    let event = serde_json::json!({"event":"all","payload":7});
    assert_eq!(read(&mut client), event);
    assert_eq!(read(&mut second), event);
    for (method, error) in [
        ("missing", "unknown method: missing"),
        ("fail", "IPC failure"),
    ] {
        writeln!(client.get_mut(), r#"{{"method":"{method}","id":4}}"#).unwrap();
        tick_ipc(runtime.as_mut());
        assert_eq!(read(&mut client), serde_json::json!({"id":4,"error":error}));
    }
    writeln!(
        client.get_mut(),
        r#"{{"id":5,"method":"echo","params":"日本語"}}"#
    )
    .unwrap();
    tick_ipc(runtime.as_mut());
    tick_ipc(runtime.as_mut());
    assert_eq!(
        read(&mut client),
        serde_json::json!({"id":5,"result":"日本語"})
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("日本語"))
    );
    let tree = evaluate(runtime.as_mut(), &window);
    assert_eq!(label(&tree), Some("after"));
    let mut probe = window.clone();
    probe.title = "reload-state".into();
    assert_eq!(
        label(&evaluate(runtime.as_mut(), &probe)),
        Some("1/initialcount=2")
    );
    let tree = evaluate(runtime.as_mut(), &window);
    exercise_policy(runtime.as_mut(), &window, false);
    let activate_event = shojiwm_lib::ssd::WindowActivateRequestEventSnapshot {
        source: shojiwm_lib::ssd::WindowActivateRequestSourceSnapshot::XdgActivation,
        timestamp: 9,
    };
    assert!(
        matches!(runtime.request(0., RuntimeRequest::Window(shojiwm_lib::runtime_api::WindowRequest::Activate { window: &window, event: &activate_event })).unwrap(),
        RuntimeReply::WindowStateRequest(result) if !result.invoked && result.actions.is_empty())
    );
    let new_handler = handler(&tree).unwrap().to_string();
    assert_ne!(new_handler, old_handler);
    assert!(matches!(runtime.request(0.0, key("操作")).unwrap(),
        RuntimeReply::KeyBinding(reply) if !reply.invoked));
    assert!(matches!(runtime.request(0.0, key("new")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.invoked && reply.actions[0].action == WaylandWindowAction::Close));
    let Some(HostMessage::KeyBindings(update)) = host.pop() else {
        panic!("missing dynamic key bindings")
    };
    assert_eq!(update.entries.len(), 2);
    assert_eq!(update.entries[0].id, "bad");
    assert_eq!(update.entries[1].id, "new");
    assert_eq!(update.entries[1].shortcut, "Super+WheelScrollDown");
    assert!(
        matches!(host.pop(), Some(HostMessage::Debug(debug)) if debug.fps_counter && debug.profile)
    );
    assert!(
        matches!(runtime.request(0., key("bad")), Err(error) if error.to_string().contains("Super"))
    );
    assert!(host.pop().is_none());
    assert!(matches!(runtime.request(0., key("new")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.invoked && reply.actions[0].action == WaylandWindowAction::Focus));
    assert!(
        matches!(host.pop(), Some(HostMessage::KeyBindings(update)) if update.entries.is_empty())
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Debug(debug)) if !debug.fps_counter && debug.profile)
    );
    assert!(matches!(runtime.request(0., key("new")).unwrap(),
        RuntimeReply::KeyBinding(reply) if !reply.invoked));
    assert!(
        matches!(runtime.request(0.0, request_handler(&old_handler)).unwrap(), RuntimeReply::Handler(reply) if !reply.invoked)
    );
    assert!(
        matches!(runtime.request(0.0, request_handler(&new_handler)).unwrap(), RuntimeReply::Handler(reply) if reply.invoked)
    );

    let Some(HostMessage::ProcessActions(actions)) = host.pop() else {
        panic!("button did not spawn")
    };
    assert_eq!(actions.len(), 1);
    assert!(
        matches!(&actions[0].launch, RuntimeProcessLaunch::Shell { command } if command == "button")
    );
    // Owned event snapshots survive generation changes and are delivered in the
    // next managed request without retaining borrowed Rust values.
    let output = shojiwm_lib::ssd::WaylandOutputSnapshot {
        name: "test".into(),
        description: None,
        make: None,
        model: None,
        serial: None,
        connector: None,
        enabled: true,
        resolution: None,
        position: shojiwm_lib::ssd::OutputPositionSnapshot { x: 0, y: 0 },
        scale: 1.0,
        transform: Default::default(),
        available_modes: vec![],
        subpixel: Default::default(),
        detected_subpixel: Default::default(),
    };
    let mut displays = BTreeMap::from([("test".into(), output.clone())]);
    let expected_displays = 1;
    runtime.post(0.0, RuntimeEvent::DisplayState(displays.clone()));
    use shojiwm_lib::runtime_input::{RuntimeInputDeviceKindSnapshot, RuntimeInputDeviceSnapshot};
    let mut devices = BTreeMap::from([(
        "keyboard".into(),
        RuntimeInputDeviceSnapshot {
            name: "keyboard".into(),
            sysname: None,
            vendor: None,
            product: None,
            kind: RuntimeInputDeviceKindSnapshot {
                keyboard: true,
                pointer: false,
                touchpad: false,
                touch: false,
                tablet_tool: false,
                tablet_pad: false,
                gesture: false,
                switch_device: false,
            },
        },
    )]);
    runtime.post(0.0, RuntimeEvent::InputState(devices.clone()));
    settings("environment", "");
    reload(runtime.as_mut(), &host).unwrap();
    let Some(HostMessage::Env(env)) = host.pop() else {
        panic!("missing device events")
    };
    assert_eq!(env.operations.len(), 2);
    assert_eq!(env.operations[0].key, "INPUT_EVENT");
    assert_eq!(env.operations[1].key, "OUTPUT_EVENT");
    assert!(
        env.operations
            .iter()
            .all(|op| op.value.as_deref() == Some("1/0/0"))
    );
    use shojiwm_lib::config::{
        RuntimeDisplayModePreference, RuntimeOutputMode, RuntimeOutputPositionPreference,
        RuntimeOutputSubpixel, RuntimeOutputTransform,
    };
    let Some(HostMessage::Display(config)) = host.pop() else {
        panic!("missing displays")
    };
    let main = config.outputs["test"].as_ref().unwrap();
    assert_eq!(main.mode(), RuntimeOutputMode::Extend);
    assert_eq!(main.scale, Some(1.25));
    assert_eq!(main.transform, Some(RuntimeOutputTransform::Rotate90));
    assert_eq!(main.subpixel, Some(RuntimeOutputSubpixel::HorizontalRgb));
    assert_eq!(
        main.resolution,
        Some(RuntimeDisplayModePreference::Exact {
            width: 2560,
            height: 1440,
            refresh_rate: Some(144.0)
        })
    );
    assert_eq!(
        main.position,
        Some(RuntimeOutputPositionPreference::Exact { x: -1280, y: 0 })
    );
    let spare = config.outputs["spare"].as_ref().unwrap();
    assert_eq!(
        spare.resolution,
        Some(RuntimeDisplayModePreference::Best("best".into()))
    );
    assert_eq!(
        spare.position,
        Some(RuntimeOutputPositionPreference::Auto("auto".into()))
    );
    let mirror = config.outputs["mirror"].as_ref().unwrap();
    assert_eq!(mirror.mode(), RuntimeOutputMode::Mirror);
    assert_eq!(mirror.source.as_deref(), Some("test"));
    assert_eq!(
        config.outputs["disabled"].as_ref().unwrap().mode(),
        RuntimeOutputMode::Disabled
    );
    assert!(config.outputs["reset"].is_none() && config.outputs["second"].is_none());
    assert!(
        matches!(host.pop(), Some(HostMessage::KeyBindings(update)) if update.entries.is_empty())
    );
    assert!(matches!(host.pop(), Some(HostMessage::Pointer(_))));
    let Some(HostMessage::Input(input)) = host.pop() else {
        panic!("missing input config")
    };
    let global = input.config.global.unwrap();
    assert_eq!(global.keyboard.unwrap().repeat_rate, Some(31));
    let pointer = global.pointer.unwrap();
    assert_eq!(pointer.natural_scroll, Some(true));
    assert_eq!(
        pointer.motion_space,
        Some(shojiwm_lib::runtime_input::RuntimeInputMotionSpace::Physical)
    );
    let touchpad = global.touchpad.unwrap();
    assert_eq!(touchpad.tap_to_click, Some(true));
    assert_eq!(touchpad.scroll_factor, Some(1.25));
    assert_eq!(
        input.config.device["keyboard"]
            .as_ref()
            .unwrap()
            .keyboard
            .as_ref()
            .unwrap()
            .layout
            .as_deref(),
        Some("us")
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if !filter.pointer_move && !filter.pointer_move_async && !filter.gesture_swipe && !filter.gesture_swipe_async)
    );
    assert!(matches!(host.pop(), Some(HostMessage::Process(update)) if update.entries.is_empty()));
    assert!(
        matches!(host.pop(), Some(HostMessage::Debug(debug)) if !debug.fps_counter && !debug.profile)
    );
    assert!(matches!(runtime.request(0.0, key("new")).unwrap(),
        RuntimeReply::KeyBinding(reply) if !reply.invoked));
    assert_eq!(
        label(&evaluate(runtime.as_mut(), &window)),
        Some(format!("displays:{expected_displays};inputs:1").as_str())
    );
    // Verify output hotplug and a metadata-only change that must not republish the same settings.
    displays.get_mut("test").unwrap().description = Some("changed".into());
    runtime.post(0.0, RuntimeEvent::DisplayState(displays.clone()));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("0/1/0"))
    );
    assert!(host.pop().is_none());
    displays.insert(
        "second".into(),
        shojiwm_lib::ssd::WaylandOutputSnapshot {
            name: "second".into(),
            ..output
        },
    );
    runtime.post(0.0, RuntimeEvent::DisplayState(displays.clone()));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("1/0/0"))
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Display(config)) if config.outputs["second"].is_some())
    );
    displays.remove("second");
    runtime.post(0.0, RuntimeEvent::DisplayState(displays));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("0/0/1"))
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Display(config)) if config.outputs["second"].is_none())
    );
    // Flush posted snapshots on a tick. Equal state or an unchanged factory
    // result must not trigger a configuration feedback loop.
    runtime.post(0.0, RuntimeEvent::InputState(devices.clone()));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(host.pop().is_none());
    devices.get_mut("keyboard").unwrap().vendor = Some(42);
    runtime.post(0.0, RuntimeEvent::InputState(devices));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("0/1/0"))
    );
    assert!(host.pop().is_none());
    runtime.post(0.0, RuntimeEvent::InputState(BTreeMap::new()));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("0/0/1"))
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Input(update)) if update.config.device["keyboard"].is_none())
    );
    let layout = shojiwm_lib::keyboard_layout::KeyboardLayoutSnapshot {
        index: 1,
        name: "日本語".into(),
    };
    runtime.post(0.0, RuntimeEvent::KeyboardLayout(layout.clone()));
    let tick = runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(
        matches!(tick, RuntimeReply::SchedulerTick(result) if result.actions.len() == 1 && result.actions[0].action == WaylandWindowAction::Focus)
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("1/日本語"))
    );
    runtime.post(0.0, RuntimeEvent::KeyboardLayout(layout));
    runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap();
    assert!(host.pop().is_none());
    let reply = runtime
        .request(
            0.0,
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "1" }),
        )
        .unwrap();
    assert!(matches!(reply, RuntimeReply::Done));
    runtime.shutdown();
    assert!(!ipc.exists(), "IPC path survived shutdown");
    runtime.shutdown();
    assert!(runtime.reload().is_err());
    drop(runtime);
    let trace = fs::read_to_string(&traces).unwrap();
    let ids: std::collections::HashSet<_> = trace
        .lines()
        .map(|line| line.split(':').nth(1).unwrap())
        .collect();
    assert_eq!(ids.len(), 1, "config callbacks changed managed thread");
    for operation in [
        "constructor",
        "persist",
        "restore",
        "enable",
        "render",
        "handler",
        "key",
        "workspace",
        "poll",
        "ipc",
        "ipc-cancel",
        "move-end",
        "swipe",
        "disable",
        "dispose",
    ] {
        assert!(
            trace.lines().any(|line| line.starts_with(operation)),
            "missing {operation}"
        );
    }
    let disposed = fs::read_to_string(disposal).unwrap();
    assert!(
        disposed.contains("dispose:initial")
            && disposed.contains("dispose:after")
            && disposed.contains("dispose:environment")
    );
}

fn test_window() -> WaylandWindowSnapshot {
    WaylandWindowSnapshot {
        id: "1".into(),
        title: "test".into(),
        app_id: None,
        position: Default::default(),
        rect: Default::default(),
        is_focused: true,
        is_floating: true,
        is_maximized: false,
        is_fullscreen: false,
        is_xwayland: false,
        decoration: Default::default(),
        size_constraints: Default::default(),
        is_resizable: true,
        is_transient: false,
        parent_id: None,
        icon: None,
        interaction: Default::default(),
    }
}

#[test]
#[ignore = "requires .NET 10 SDK and the built development runtime"]
fn desktop_project_restores_workspace_assignments_across_reload() {
    let host = RuntimeHost::detached();
    let mut runtime = DotNetLauncher.launch(LaunchContext {
        config_path: Some(
            Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("dotnet/ShojiWM.Desktop/ShojiWM.Desktop.csproj"),
        ),
        runtime_dir: None,
        dev: true,
        extra: BTreeMap::new(),
        host: host.clone(),
    });
    runtime.preload().unwrap();
    runtime.enable().unwrap();
    let runtime = runtime.as_mut();
    let check = |runtime: &mut dyn ConfigRuntime,
                 window: &WaylandWindowSnapshot,
                 workspace: &str,
                 visible: bool| {
        let RuntimeReply::Evaluation(result) = runtime
            .request(
                0.,
                RuntimeRequest::Decoration(DecorationRequest::Evaluate {
                    window,
                    preview: false,
                }),
            )
            .unwrap()
        else {
            panic!("missing evaluation")
        };
        let managed = result.managed_window;
        assert_eq!(managed.workspace.unwrap(), workspace);
        assert_eq!(managed.visible, visible);
        assert_eq!(managed.interactive, visible);
    };
    let mut first = test_window();
    check(runtime, &first, "1", true);
    for id in ["workspace-move-3", "workspace-select-2"] {
        assert!(
            matches!(runtime.request(0., key(id)).unwrap(), RuntimeReply::KeyBinding(reply) if reply.invoked)
        );
    }
    first.is_focused = false;
    let second = WaylandWindowSnapshot {
        id: "2".into(),
        ..test_window()
    };
    check(runtime, &first, "3", false);
    check(runtime, &second, "2", true);
    reload(runtime, &host).unwrap();
    check(runtime, &first, "3", false);
    check(runtime, &second, "2", true);
    assert!(
        matches!(runtime.request(0., key("workspace-select-3")).unwrap(), RuntimeReply::KeyBinding(reply) if reply.invoked)
    );
    check(runtime, &first, "3", true);
    check(runtime, &second, "2", false);
    runtime.shutdown();
}

#[test]
#[ignore = "requires .NET 10 SDK and the built development runtime"]
fn dev_boot_builds_and_renders_default_config_without_overrides() {
    use shojiwm_lib::runtime_api::{RuntimeBoot, cli::CommonArgs};
    let args = CommonArgs {
        dev: true,
        ..Default::default()
    };
    let mut runtime =
        RuntimeBoot::new(Box::new(DotNetLauncher), &args).launch(RuntimeHost::detached());
    runtime.preload().unwrap();
    runtime.enable().unwrap();
    let result = runtime.evaluate_window(&test_window(), 0).unwrap();
    assert_eq!(label(&result.node), Some("test · Wayland"));
    assert!(handler(&result.node).is_some());
    runtime.shutdown();
}

#[test]
#[ignore = "requires .NET 10 SDK and SHOJI_TEST_DOTNET_RUNTIME"]
fn project_build_reload_keeps_active_config_on_build_failure() {
    let directory = Directory::new();
    let project = directory.0.join("Config.csproj");
    let api = Path::new(env!("CARGO_MANIFEST_DIR")).join("dotnet/ShojiWM/ShojiWM.csproj");
    let gate = directory.0.join("hold-build");
    let pid = directory.0.join("build-pid");
    let script = directory.0.join("gate.sh");
    fs::write(
        &script,
        format!(
            "#!/bin/sh\necho $$ > '{}'\nwhile test -f '{}'; do sleep 0.1; done\n",
            pid.display(),
            gate.display()
        ),
    )
    .unwrap();
    fs::write(&project, format!(r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><ProjectReference Include="{}" /></ItemGroup><Target Name="TestGate" BeforeTargets="CoreCompile" Condition="Exists('{}')"><Exec Command="sh '{}'" /></Target></Project>"#, api.display(), gate.display(), script.display())).unwrap();
    fs::write(
        directory.0.join("NuGet.Config"),
        "<configuration><packageSources><clear /></packageSources></configuration>",
    )
    .unwrap();
    let source = directory.0.join("Config.cs");
    let config_source = |text: &str| {
        format!(
            r#"using ShojiWM;
public sealed class Config : IWindowConfig {{
    public CompositionNode RenderWindow(WaylandWindow w, RenderContext c) =>
        new WindowBorder {{ Children = [new Label {{ Text = "{text}" }}, new Image {{ Src = "icons/{text}.svg" }}, new ClientWindow()] }};
}}"#
        )
    };
    fs::write(&source, config_source("before")).unwrap();
    let bootstrap = PathBuf::from(std::env::var_os("SHOJI_TEST_DOTNET_RUNTIME").unwrap())
        .canonicalize()
        .unwrap();
    let host = RuntimeHost::detached();
    let context = LaunchContext {
        config_path: Some(directory.0.join("Config.dll")),
        runtime_dir: bootstrap.parent().map(Path::to_owned),
        dev: true,
        extra: BTreeMap::from([("dotnet-project".into(), project.to_str().unwrap().into())]),
        host: host.clone(),
    };
    let mut runtime = DotNetLauncher.launch(context);
    runtime.preload().unwrap();
    runtime.enable().unwrap();
    let window = test_window();
    let check_assets = |tree: &shojiwm_lib::ssd::DecorationNode, text: &str| {
        assert_eq!(label(tree), Some(text));
        assert!(
            matches!(&tree.children[1].kind, DecorationNodeKind::Image(image)
            if Path::new(&image.src) == directory.0.join(format!("icons/{text}.svg")))
        );
    };
    check_assets(&evaluate(runtime.as_mut(), &window), "before");
    exercise_policy(runtime.as_mut(), &window, false);
    fs::write(&source, "not valid C#").unwrap();
    assert!(matches!(
        runtime.prepare_reload().unwrap(),
        ReloadPreparation::Pending
    ));
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("before"));
    assert!(
        await_preparation(&host)
            .unwrap_err()
            .contains("build failed")
    );
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("before"));
    fs::write(&source, config_source("after")).unwrap();
    fs::write(&gate, "hold").unwrap();
    assert!(matches!(
        runtime.prepare_reload().unwrap(),
        ReloadPreparation::Pending
    ));
    assert!(matches!(
        runtime.prepare_reload().unwrap(),
        ReloadPreparation::Pending
    ));
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("before"));
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(120);
    while !pid.exists() {
        assert!(std::time::Instant::now() < deadline);
        std::thread::sleep(std::time::Duration::from_millis(10));
    }
    assert!(
        runtime
            .reload()
            .unwrap_err()
            .to_string()
            .contains("still running")
    );
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("before"));
    fs::remove_file(&gate).unwrap();
    await_preparation(&host).unwrap();
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("before"));
    runtime.reload().unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::KeyBindings(update)) if update.entries.is_empty())
    );
    assert!(matches!(host.pop(), Some(HostMessage::Pointer(_))));
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if !filter.pointer_move && !filter.pointer_move_async && !filter.gesture_swipe && !filter.gesture_swipe_async)
    );
    assert!(matches!(host.pop(), Some(HostMessage::Process(update)) if update.entries.is_empty()));
    assert!(host.pop().is_none(), "duplicate reload notification");
    check_assets(&evaluate(runtime.as_mut(), &window), "after");
    // Saving a broken source must report the error without a reload key.
    fs::write(&source, "invalid automatic edit").unwrap();
    assert!(
        await_preparation(&host)
            .unwrap_err()
            .contains("build failed")
    );
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("after"));

    // A save during compilation is picked up after the prepared assembly
    // has been consumed. The first build may already see the latest edit.
    fs::remove_file(&pid).unwrap();
    fs::write(&gate, "hold").unwrap();
    fs::write(&source, config_source("automatic")).unwrap();
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(120);
    while !pid.exists() {
        assert!(
            std::time::Instant::now() < deadline,
            "watcher did not retry"
        );
        std::thread::sleep(std::time::Duration::from_millis(10));
    }
    fs::write(&source, config_source("last edit")).unwrap();
    assert_eq!(label(&evaluate(runtime.as_mut(), &window)), Some("after"));
    fs::remove_file(&gate).unwrap();
    await_preparation(&host).unwrap();
    runtime.reload().unwrap();
    await_preparation(&host).unwrap();
    runtime.reload().unwrap();
    assert_eq!(
        label(&evaluate(runtime.as_mut(), &window)),
        Some("last edit")
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::KeyBindings(update)) if update.entries.is_empty())
    );
    assert!(matches!(host.pop(), Some(HostMessage::Pointer(_))));
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if !filter.pointer_move && !filter.pointer_move_async && !filter.gesture_swipe && !filter.gesture_swipe_async)
    );
    assert!(matches!(host.pop(), Some(HostMessage::Process(update)) if update.entries.is_empty()));
    // Cancel a real blocked compiler, including its MSBuild Exec descendant.
    fs::remove_file(&pid).unwrap();
    fs::write(&gate, "hold").unwrap();
    runtime.prepare_reload().unwrap();
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(120);
    while !pid.exists() {
        assert!(std::time::Instant::now() < deadline);
        std::thread::sleep(std::time::Duration::from_millis(10));
    }
    let child = fs::read_to_string(&pid).unwrap();
    let start = std::time::Instant::now();
    runtime.shutdown();
    assert!(start.elapsed() < std::time::Duration::from_secs(5));
    // Orphans can briefly be zombies until init reaps them, but must not run.
    let path = format!("/proc/{}/stat", child.trim());
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(1);
    loop {
        match fs::read_to_string(&path) {
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => break,
            Ok(stat) if stat.rsplit_once(") ").unwrap().1.starts_with('Z') => break,
            _ => {
                assert!(
                    std::time::Instant::now() < deadline,
                    "build descendant remained running"
                );
                std::thread::sleep(std::time::Duration::from_millis(10));
            }
        }
    }
    assert!(host.pop().is_none());
    // Drop is also a shutdown boundary, even if the caller omits shutdown().
    drop(runtime);
}

fn exercise_pointer_hooks(runtime: &mut dyn ConfigRuntime, host: &RuntimeHost, traces: &Path) {
    use shojiwm_lib::runtime_api::InputRequest;
    use shojiwm_lib::ssd::{
        GestureSwipeEventSnapshot, GestureSwipePhaseSnapshot, PointerHitTargetSnapshot,
        PointerModifierStateSnapshot, PointerMoveEventSnapshot, PointerMovePointSnapshot,
    };
    let mut motion = PointerMoveEventSnapshot {
        position: PointerMovePointSnapshot { x: 4., y: 8. },
        delta: PointerMovePointSnapshot { x: 1., y: -0.5 },
        target: PointerHitTargetSnapshot::Window {
            window_id: "1".into(),
        },
        output_name: Some("画面".into()),
        modifiers: PointerModifierStateSnapshot {
            logo: true,
            alt: false,
            ctrl: false,
            shift: false,
        },
        timestamp: 0,
    };
    let swipe = GestureSwipeEventSnapshot {
        phase: GestureSwipePhaseSnapshot::End,
        fingers: 3,
        position: None,
        delta_x: 0.,
        delta_y: 0.,
        total_x: 17.,
        total_y: 0.,
        velocity_x: 0.,
        velocity_y: -3.,
        output_name: None,
        device: None,
        timestamp: 125,
    };

    // Throwing after removal must restore the subscription without changing the host filter.
    assert!(
        runtime
            .request(
                0.,
                RuntimeRequest::Input(InputRequest::PointerMove(&motion))
            )
            .is_err()
    );
    assert!(host.pop().is_none());
    motion.timestamp = 123;
    assert!(
        matches!(runtime.request(0., RuntimeRequest::Input(InputRequest::PointerMove(&motion))).unwrap(),
        RuntimeReply::PointerHook(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Focus
        && result.dirty && result.dirty_window_ids == ["1"]
        && result.dirty_window_node_ids["1"] == ["root.Label[0]"])
    );
    assert!(
        matches!(host.pop(), Some(HostMessage::EventFilter(filter)) if !filter.pointer_move && filter.pointer_move_async && filter.gesture_swipe && filter.gesture_swipe_async)
    );
    assert!(
        matches!(runtime.request(0., RuntimeRequest::Input(InputRequest::PointerMove(&motion))).unwrap(),
        RuntimeReply::PointerHook(result) if !result.invoked)
    );
    assert!(
        matches!(runtime.request(0., RuntimeRequest::Input(InputRequest::GestureSwipe(&swipe))).unwrap(),
        RuntimeReply::PointerHook(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Close)
    );

    motion.target = PointerHitTargetSnapshot::Layer {
        layer_id: "layer-1".into(),
    };
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(4);
    let wait = || {
        assert!(
            std::time::Instant::now() < deadline,
            "async hooks blocked or timed out"
        );
        std::thread::sleep(std::time::Duration::from_millis(5));
    };
    runtime.post(0., RuntimeEvent::PointerMove(motion.clone()));
    while !fs::read_to_string(traces).unwrap().contains("move-start:") {
        wait();
    }
    assert!(host.pop().is_none());
    // A terminal swipe must survive later motion while the callback awaits.
    runtime.post(0., RuntimeEvent::GestureSwipe(swipe));
    runtime.post(0., RuntimeEvent::PointerMove(motion));
    fs::write(format!("{}.release", traces.display()), "").unwrap();
    let next = || loop {
        if let Some(message) = host.pop() {
            break message;
        }
        wait();
    };
    assert!(
        matches!(next(), HostMessage::Env(env) if env.operations[0].value.as_deref() == Some("layer-1"))
    );
    assert!(
        matches!(next(), HostMessage::PointerHookResult(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Focus
        && result.dirty && result.dirty_window_ids == ["1"]
        && result.dirty_window_node_ids["1"] == ["root.Label[0]"])
    );
    assert!(
        matches!(next(), HostMessage::PointerHookResult(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Close)
    );
}

fn test_layer(id: &str, output: &str) -> shojiwm_lib::ssd::WaylandLayerSnapshot {
    use shojiwm_lib::ssd::window_model::*;
    WaylandLayerSnapshot {
        id: id.into(),
        namespace: Some("パネル".into()),
        layer: LayerKindSnapshot::Top,
        output_name: output.into(),
        position: LayerPositionSnapshot {
            x: -1,
            y: 0,
            width: 800,
            height: 30,
        },
        anchor: LayerAnchorSnapshot {
            top: true,
            bottom: false,
            left: true,
            right: true,
        },
        exclusive_zone: LayerExclusiveZoneSnapshot::Exclusive { size: 30 },
        exclusive_edge: Some(LayerEdgeSnapshot::Top),
        margin: LayerMarginSnapshot {
            left: 2,
            ..Default::default()
        },
        keyboard_interactivity: KeyboardInteractivitySnapshot::OnDemand,
        desired_size: LayerDesiredSizeSnapshot {
            width: 0,
            height: 30,
        },
    }
}

fn exercise_animation_frames(runtime: &mut dyn ConfigRuntime, host: &RuntimeHost) {
    use shojiwm_lib::runtime_api::EffectRequest;
    let mut window = test_window();
    window.id = "transform".into();
    // Opening during the sizing probe starts the track. The first real frame
    // must restart it at the precise compositor time, including sub-milliseconds.
    let preview = RuntimeRequest::Decoration(DecorationRequest::Evaluate {
        window: &window,
        preview: true,
    });
    assert!(matches!(runtime.request(1250.25, preview).unwrap(),
        RuntimeReply::Evaluation(r) if r.transform.opacity == 0.));
    assert!(matches!(runtime.request(1275.25, preview).unwrap(),
        RuntimeReply::Evaluation(r) if r.transform.opacity == 0.25));
    let transform = RuntimeRequest::Decoration(DecorationRequest::Evaluate {
        window: &window,
        preview: false,
    });
    assert!(
        matches!(runtime.request(1300.25, transform).unwrap(), RuntimeReply::Evaluation(r)
        if !r.managed_window.managed && r.transform.opacity == 0.
        && r.managed_window.surface_policy.as_ref().is_some_and(|policy|
            policy.opaque_region == shojiwm_lib::ssd::OpaqueRegionPolicy::Ignore)
        && r.transform.scale_x == 0.5 && r.transform.translate_x == -5.)
    );
    for (now, progress) in [(1350.25, 0.5), (1400.25, 1.)] {
        assert!(
            matches!(runtime.request(now, RuntimeRequest::SchedulerTick).unwrap(),
            RuntimeReply::SchedulerTick(tick) if tick.dirty_window_ids == ["transform"]
            && tick.dirty_managed_window_ids == ["transform"] && tick.dirty_window_node_ids.is_empty())
        );
        let cached = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
            window_id: "transform",
            window: None,
            force_full: false,
        });
        assert!(
            matches!(runtime.request(now, cached).unwrap(), RuntimeReply::CachedEvaluation(r)
            if r.managed_window_only && !r.managed_window.managed && r.node_patches.is_empty()
            && r.managed_window.surface_policy.is_some() == (progress < 1.)
            && r.transform.opacity == progress as f32 && r.transform.scale_x == 0.5 + 0.5 * progress
            && r.managed_window.transform.scale_y == r.transform.scale_x)
        );
    }
    runtime
        .request(
            1400.25,
            RuntimeRequest::Decoration(DecorationRequest::Closed {
                window_id: "transform",
            }),
        )
        .unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("transform"))
    );

    window.id = "animated".into();
    let start = 1500.25;
    let render = RuntimeRequest::Decoration(DecorationRequest::Evaluate {
        window: &window,
        preview: false,
    });
    assert!(
        matches!(runtime.request(start, render).unwrap(), RuntimeReply::Evaluation(result)
        if label(&result.node) == Some("0") && result.next_poll_in_ms == Some(0))
    );
    let layer = [test_layer("animated", "display")];
    let layers = |snapshots| {
        RuntimeRequest::Effect(EffectRequest::Layers {
            output_name: "display",
            layers: snapshots,
        })
    };
    runtime.request(start, layers(&layer)).unwrap();
    assert!(
        matches!(runtime.request(start + 25., RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.dirty && !tick.runtime_dirty
        && tick.dirty_window_node_ids["animated"] == ["root.Label[0]"]
        && tick.dirty_window_ids == ["animated"] && tick.dirty_layer_ids == ["animated"]
        && tick.next_poll_in_ms == Some(0))
    );
    let cached = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
        window_id: "animated",
        window: None,
        force_full: false,
    });
    // A wall-clock request behind the predicted frame must not rewind either track.
    assert!(matches!(runtime.request(start + 20., cached).unwrap(),
        RuntimeReply::CachedEvaluation(result) if result.node_patches.len() == 1
        && label(result.node_patches[0].replacement_node().unwrap()) == Some("25")));
    let RuntimeReply::LayerEffects(result) = runtime.request(start + 25., layers(&layer)).unwrap()
    else {
        panic!("expected animated layer");
    };
    let behind = result.effects[0]
        .effects
        .as_ref()
        .unwrap()
        .behind
        .as_ref()
        .unwrap();
    assert!(
        matches!(&behind.effect.pipeline[0], shojiwm_lib::ssd::EffectStage::DualKawaseBlur(blur) if blur.radius == 6)
    );
    // A cached evaluation alone must advance time before consulting the cache.
    assert!(matches!(runtime.request(start + 50., cached).unwrap(),
        RuntimeReply::CachedEvaluation(result) if result.node_patches.len() == 1
        && label(result.node_patches[0].replacement_node().unwrap()) == Some("50")));
    runtime.request(start + 50., layers(&[])).unwrap();
    assert!(
        matches!(runtime.request(start + 100., RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.dirty_window_ids == ["animated"]
        && tick.dirty_window_node_ids["animated"] == ["root.Label[0]"]
        && tick.dirty_layer_ids.is_empty() && tick.next_poll_in_ms.is_none())
    );
    assert!(matches!(runtime.request(start + 100., cached).unwrap(),
        RuntimeReply::CachedEvaluation(result) if label(result.node_patches[0].replacement_node().unwrap()) == Some("100")));
    runtime
        .request(
            start + 100.,
            RuntimeRequest::Decoration(DecorationRequest::Closed {
                window_id: "animated",
            }),
        )
        .unwrap();
    assert!(
        matches!(host.pop(), Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("animated"))
    );
}

fn exercise_surface_effects(runtime: &mut dyn ConfigRuntime) {
    use shojiwm_lib::{
        runtime_api::EffectRequest,
        ssd::{EffectRegion, OpaqueRegionPolicy, window_model::*},
    };
    let mut layers = vec![
        test_layer("bar", "画面"),
        test_layer("other", "DP-1"),
        test_layer("plain", "画面"),
    ];
    layers[1].exclusive_zone = LayerExclusiveZoneSnapshot::DontCare;
    layers[2].exclusive_zone = LayerExclusiveZoneSnapshot::Neutral;
    let request = |layers| {
        RuntimeRequest::Effect(EffectRequest::Layers {
            output_name: "画面",
            layers,
        })
    };
    let RuntimeReply::LayerEffects(reply) = runtime.request(0., request(&layers)).unwrap() else {
        panic!("missing layer effects")
    };
    let [bar, plain] = reply.effects.as_slice() else {
        panic!("expected two layers")
    };
    assert_eq!(bar.layer_id, "bar");
    assert_eq!(
        bar.effects
            .as_ref()
            .unwrap()
            .behind
            .as_ref()
            .unwrap()
            .region,
        EffectRegion::BlurRegion
    );
    assert_eq!(plain.layer_id, "plain");
    assert!(plain.effects.is_none());
    assert!(matches!(runtime.request(0.,key("操作")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.next_poll_in_ms == Some(0) && reply.dirty_window_ids.is_empty()));
    assert!(
        matches!(runtime.request(0.,RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.dirty && !tick.runtime_dirty && tick.dirty_layer_ids == ["bar"]
        && tick.dirty_window_ids.is_empty() && tick.next_poll_in_ms.is_none())
    );
    let RuntimeReply::LayerEffects(reply) = runtime.request(0., request(&layers)).unwrap() else {
        panic!("missing refreshed layers")
    };
    let behind = reply.effects[0]
        .effects
        .as_ref()
        .unwrap()
        .behind
        .as_ref()
        .unwrap();
    assert!(
        matches!(behind.effect.pipeline.as_slice(), [shojiwm_lib::ssd::EffectStage::DualKawaseBlur(blur)] if blur.radius == 5)
    );
    // Destruction before a pending tick cancels the invalidation and removes its subscription.
    runtime.request(0., key("操作")).unwrap();
    runtime.request(0., request(&[])).unwrap();
    assert!(
        matches!(runtime.request(0.,RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if !tick.dirty && tick.dirty_layer_ids.is_empty())
    );
    assert!(matches!(runtime.request(0.,key("操作")).unwrap(),
        RuntimeReply::KeyBinding(reply) if reply.next_poll_in_ms == Some(0)));
    // The last reader disappeared. Flush the global invalidation exactly once.
    for expected in [true, false] {
        assert!(
            matches!(runtime.request(0., RuntimeRequest::SchedulerTick).unwrap(),
            RuntimeReply::SchedulerTick(tick) if tick.runtime_dirty == expected && tick.dirty == expected
            && tick.dirty_layer_ids.is_empty() && tick.next_poll_in_ms.is_none())
        );
    }
    // An effect on one output reads a single coordinate from a layer on another.
    let mut pair = [test_layer("mirror", "画面"), test_layer("source", "DP-1")];
    let mirror = |runtime: &mut dyn ConfigRuntime,
                  pair: &[shojiwm_lib::ssd::WaylandLayerSnapshot],
                  radius| {
        let RuntimeReply::LayerEffects(reply) = runtime
            .request(
                0.,
                RuntimeRequest::Effect(EffectRequest::Layers {
                    output_name: "画面",
                    layers: pair,
                }),
            )
            .unwrap()
        else {
            panic!("missing mirror effect")
        };
        let behind = reply.effects[0]
            .effects
            .as_ref()
            .unwrap()
            .behind
            .as_ref()
            .unwrap();
        assert!(
            matches!(&behind.effect.pipeline[0], shojiwm_lib::ssd::EffectStage::DualKawaseBlur(blur) if blur.radius == radius)
        );
        assert!(reply.next_poll_in_ms.is_none());
    };
    let source = |runtime: &mut dyn ConfigRuntime,
                  pair: &[shojiwm_lib::ssd::WaylandLayerSnapshot]| {
        let RuntimeReply::LayerEffects(reply) = runtime
            .request(
                0.,
                RuntimeRequest::Effect(EffectRequest::Layers {
                    output_name: "DP-1",
                    layers: pair,
                }),
            )
            .unwrap()
        else {
            panic!("missing source effect")
        };
        reply.next_poll_in_ms
    };
    mirror(runtime, &pair, 3);
    pair[1].position.x += 1;
    assert_eq!(source(runtime, &pair), None);
    pair[1].position.y = 4;
    assert_eq!(source(runtime, &pair), Some(0));
    assert!(
        matches!(runtime.request(0., RuntimeRequest::SchedulerTick).unwrap(),
        RuntimeReply::SchedulerTick(tick) if tick.dirty && !tick.runtime_dirty
        && tick.dirty_layer_ids == ["mirror"] && tick.dirty_window_ids.is_empty())
    );
    mirror(runtime, &pair, 7);
    assert_eq!(source(runtime, &pair), None);
    runtime.request(0., request(&[])).unwrap();
    let invalid = test_layer("invalid", "画面");
    assert!(
        runtime
            .request(0., request(std::slice::from_ref(&invalid)))
            .is_err()
    );
    assert!(runtime.request(0., request(&[])).is_ok());
    let popup = WaylandPopupSnapshot {
        id: "popup".into(),
        parent_id: "bar".into(),
        parent_kind: PopupParentKindSnapshot::Layer,
        output_name: "画面".into(),
        position: invalid.position,
    };
    let mut popups = vec![popup.clone(), popup.clone(), popup];
    popups[1].id = "skip".into();
    popups[1].output_name = "DP-1".into();
    popups[2].id = "menu".into();
    popups[2].parent_kind = PopupParentKindSnapshot::Window;
    let request = |popups| {
        RuntimeRequest::Effect(EffectRequest::Popups {
            output_name: "画面",
            popups,
        })
    };
    let RuntimeReply::PopupEffects(reply) = runtime.request(0., request(&popups)).unwrap() else {
        panic!("missing popup effects")
    };
    let [popup, menu] = reply.effects.as_slice() else {
        panic!("expected two popups")
    };
    assert_eq!(popup.popup_id, "popup");
    assert_eq!(
        popup.surface_policy.unwrap().opaque_region,
        OpaqueRegionPolicy::Ignore
    );
    assert_eq!(
        popup
            .effects
            .as_ref()
            .unwrap()
            .replace
            .as_ref()
            .unwrap()
            .outsets
            .top,
        4
    );
    assert_eq!(menu.popup_id, "menu");
    assert!(menu.effects.is_none() && menu.surface_policy.is_none());
    let bad = WaylandPopupSnapshot {
        id: "invalid".into(),
        ..popups[0].clone()
    };
    assert!(
        runtime
            .request(0., request(std::slice::from_ref(&bad)))
            .is_err()
    );
    assert!(
        matches!(runtime.request(0.,request(&[])).unwrap(),RuntimeReply::PopupEffects(reply) if reply.effects.is_empty())
    );
}

fn exercise_interactions(runtime: &mut dyn ConfigRuntime, window: &WaylandWindowSnapshot) {
    let mut changed = window.clone();
    changed.title = "move-button".into();
    let initial = evaluate(runtime, &changed);
    let id = handler(&initial).unwrap();
    for step in 1..=2 {
        let request = RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
            window_id: &changed.id,
            handler_id: id,
        });
        let RuntimeReply::Handler(reply) = runtime.request(0., request).unwrap() else {
            panic!("expected placement reply")
        };
        assert!(reply.invoked && reply.node.is_none());
        assert_eq!(reply.dirty_window_ids, [changed.id.as_str()]);
        assert_eq!(reply.dirty_managed_window_ids, reply.dirty_window_ids);
        assert_eq!(reply.actions[0].action, WaylandWindowAction::Focus);
        let managed = reply.managed_window.as_ref().unwrap();
        assert_eq!(managed.z_index, Some(step));
        assert_eq!(reply.transform.unwrap().translate_x, f64::from(step * 12));
        for snapshot in [None, Some(&changed)] {
            let request = RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                window_id: &changed.id,
                window: snapshot,
                force_full: false,
            });
            let RuntimeReply::CachedEvaluation(cached) = runtime.request(0., request).unwrap()
            else {
                panic!("expected cached placement")
            };
            assert!(
                cached.managed_window_only
                    && cached.node.is_none()
                    && cached.node_patches.is_empty()
            );
            assert_eq!(cached.managed_window.z_index, managed.z_index);
            assert_eq!(cached.transform, managed.transform);
        }
    }
    exercise_default_composition(runtime, window);
    changed.title = "buttons-first".into();
    let tree = evaluate(runtime, &changed);
    let button = &tree.children[0];
    assert_eq!(button.stable_id.as_deref(), Some("root.Button#先頭"));
    let hover = button.interaction.hover_change.as_ref().unwrap();
    let active = button.interaction.active_change.as_ref().unwrap();
    changed.title = "buttons-last".into();
    let reordered = evaluate(runtime, &changed);
    assert_eq!(reordered.children[1], *button);
    for (id, action) in [
        (hover.handler_for(true), WaylandWindowAction::Maximize),
        (active.handler_for(true), WaylandWindowAction::Fullscreen),
        (active.handler_for(false), WaylandWindowAction::Unfullscreen),
        (hover.handler_for(false), WaylandWindowAction::Unmaximize),
        (handler(button).unwrap(), WaylandWindowAction::Focus),
    ] {
        let request = RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
            window_id: &changed.id,
            handler_id: id,
        });
        assert!(
            matches!(runtime.request(0.,request).unwrap(),RuntimeReply::Handler(result)
            if result.invoked && result.actions.len() == 1 && result.actions[0].action == action)
        );
    }
    evaluate(runtime, window);
    let removed = RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
        window_id: &changed.id,
        handler_id: hover.handler_for(true),
    });
    assert!(
        matches!(runtime.request(0., removed).unwrap(), RuntimeReply::Handler(result)
        if !result.invoked && result.actions.is_empty())
    );
}

fn exercise_default_composition(runtime: &mut dyn ConfigRuntime, original: &WaylandWindowSnapshot) {
    use shojiwm_lib::ssd::WindowDecorationModeSnapshot;
    let mut window = original.clone();
    window.title = "default-composition".into();
    window.decoration.mode = WindowDecorationModeSnapshot::Server;
    let tree = evaluate(runtime, &window);
    assert!(matches!(tree.kind, DecorationNodeKind::WindowBorder));
    assert_eq!(label(&tree), Some(window.title.as_str()));
    let button = &tree.children[0].children[0].children[3];
    assert!(
        matches!(&button.kind, DecorationNodeKind::Button(b) if b.action == WindowAction::Close)
    );
    let hover = button.interaction.hover_change.as_ref().unwrap();
    let active = button.interaction.active_change.as_ref().unwrap();
    for (id, rgb) in [
        (hover.handler_for(true), [0xb3, 0x26, 0x26]),
        (active.handler_for(true), [0xd6, 0x3b, 0x3b]),
        (active.handler_for(false), [0xb3, 0x26, 0x26]),
        (hover.handler_for(false), [0x8a, 0x1c, 0x1c]),
    ] {
        let request = RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
            window_id: &window.id,
            handler_id: id,
        });
        let RuntimeReply::Handler(reply) = runtime.request(0., request).unwrap() else {
            panic!("expected default button reply")
        };
        assert!(reply.invoked && reply.actions.is_empty());
        let tree = reply.node.unwrap();
        let color = tree.children[0].children[0].children[3]
            .style
            .background
            .unwrap();
        assert_eq!([color.r, color.g, color.b], rgb);
    }
}

fn exercise_images(
    runtime: &mut dyn ConfigRuntime,
    window: &WaylandWindowSnapshot,
    config_dir: &Path,
) {
    use shojiwm_lib::ssd::{ImageFit, WindowIconSnapshot};
    let mut changed = window.clone();
    changed.title = "image-fixture".into();
    changed.icon = Some(WindowIconSnapshot {
        name: Some("端末".into()),
        bytes: None,
    });
    let tree = evaluate(runtime, &changed);
    assert!(matches!(tree.children[0].kind, DecorationNodeKind::AppIcon));
    for (child, (path, fit)) in tree.children[1..4].iter().zip([
        ("画像.png", ImageFit::Contain),
        ("cover.png", ImageFit::Cover),
        ("fill.png", ImageFit::Fill),
    ]) {
        let DecorationNodeKind::Image(image) = &child.kind else {
            panic!("expected image")
        };
        assert_eq!(Path::new(&image.src), config_dir.join(path));
        assert_eq!(image.fit, fit);
    }
    assert_eq!(label(&tree.children[4]), Some("端末"));
    assert_eq!(
        tree.children[4].style.font_weight.as_ref().unwrap(),
        "semibold"
    );
    assert_eq!(tree.children[5].style.font_weight.as_ref().unwrap(), 550);
    assert!(tree.children[0].style.font_weight.is_none());
}

fn exercise_shaders(
    runtime: &mut dyn ConfigRuntime,
    window: &WaylandWindowSnapshot,
    config_dir: &Path,
) {
    let mut changed = window.clone();
    changed.title = "shader-dim".into();
    let shader = evaluate(runtime, &changed);
    let DecorationNodeKind::ShaderEffect(node) = shader.kind else {
        panic!("expected shader effect")
    };
    use shojiwm_lib::ssd::{
        EffectAlphaMode, EffectInput, EffectInvalidationPolicy, EffectStage,
        ShaderUniformValue as Uniform,
    };
    assert_eq!(node.shader.alpha, EffectAlphaMode::Preserve);
    assert_eq!(node.shader.capture_padding, 8);
    assert!(matches!(
        node.shader.invalidate,
        EffectInvalidationPolicy::Manual {
            dirty_when: false,
            base: Some(_)
        }
    ));
    let EffectInput::Shader(input) = node.shader.input else {
        panic!("expected shader input")
    };
    assert_eq!(
        Path::new(&input.shader.path),
        config_dir.join("source.glsl")
    );
    assert!(matches!(&input.textures["mask"], EffectInput::Image(path)
        if Path::new(path) == config_dir.join("textures/mask.png")));
    assert_eq!(input.uniforms["level"], Uniform::Float(0.4));
    let [
        EffectStage::DualKawaseBlur(blur),
        EffectStage::RenderTo {
            target,
            depends_on: Some(deps),
            ..
        },
        EffectStage::Save(name),
        EffectStage::Shader(stage),
        EffectStage::Blend { alpha, .. },
        EffectStage::Unit(_),
    ] = node.shader.pipeline.as_slice()
    else {
        panic!("unexpected effect stages")
    };
    assert_eq!((blur.radius, blur.passes), (10, 3));
    assert_eq!(deps.len(), 1);
    assert_eq!(name, "blurred");
    assert_eq!(*alpha, 0.5);
    assert_eq!(Path::new(&stage.shader.path), config_dir.join("glass.glsl"));
    assert_eq!(
        stage.textures["previous"],
        EffectInput::State(target.clone())
    );
    assert_eq!(
        stage.uniforms["points"],
        Uniform::Vec2Array(vec![[1., 2.], [3., 4.]])
    );
    assert_eq!(stage.uniforms["tint"], Uniform::Vec4([0.4, 0.1, 0.2, 1.]));

    use shojiwm_lib::runtime_api::{CompositionPatch, SHADER_INPUT_STAGE_INDEX};
    let mut cached = |title: &str| {
        changed.title = title.into();
        let RuntimeReply::CachedEvaluation(result) = runtime
            .request(
                1234.,
                RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                    window_id: &changed.id,
                    window: Some(&changed),
                    force_full: false,
                }),
            )
            .unwrap()
        else {
            panic!("expected cached shader")
        };
        result
    };
    let updated = cached("shader-bright");
    assert!(updated.node.is_none() && !updated.managed_window_only);
    assert!(updated.window_effect_uniform_only);
    assert_eq!(updated.dirty_node_ids, ["root"]);
    assert!(matches!(updated.node_patches.as_slice(), [
        CompositionPatch::ShaderUniform { stage_index: SHADER_INPUT_STAGE_INDEX, name: level, value: Uniform::Float(0.8), .. },
        CompositionPatch::ShaderUniform { stage_index: 3, name: tint, value: Uniform::Vec4([0.8, 0.1, 0.2, 1.]), .. }
    ] if level == "level" && tint == "tint"));
    let same = cached("shader-bright");
    assert!(same.node_patches.is_empty() && !same.window_effect_uniform_only);
    // An array length change requires replacing the shader. The earlier
    // input uniform change must not remain as a second, redundant patch.
    let resized = cached("shader-resized");
    assert!(!resized.window_effect_uniform_only);
    assert!(
        matches!(resized.node_patches.as_slice(), [CompositionPatch::ReplaceNode { node_id, .. }] if node_id == "root")
    );
    // The array and uniform values stay fixed. Padding and manual invalidation
    // changes each require replacing the shader rather than a uniform patch.
    for (title, dirty) in [("shader-padding", false), ("shader-dirty", true)] {
        let result = cached(title);
        let [CompositionPatch::ReplaceNode { node, .. }] = result.node_patches.as_slice() else {
            panic!("expected shader replacement for {title}")
        };
        let DecorationNodeKind::ShaderEffect(node) = &node.kind else {
            panic!("expected shader effect")
        };
        assert_eq!(node.shader.capture_padding, 12);
        assert_eq!(
            node.shader.invalidate,
            EffectInvalidationPolicy::Manual {
                dirty_when: dirty,
                base: Some(Box::new(EffectInvalidationPolicy::OnSourceDamageBox {
                    damage_padding: 6
                })),
            }
        );
        assert!(cached(title).node_patches.is_empty());
    }
    assert!(!cached("effect-only-dim").window_effect_uniform_only);
    let effect = cached("effect-only-bright");
    assert!(
        effect.managed_window_only
            && effect.node_patches.is_empty()
            && effect.window_effect_uniform_only
    );
    let slot = effect.window_effects.unwrap().behind.unwrap();
    assert!(
        matches!(&slot.effect.pipeline[0], EffectStage::Shader(stage)
        if Path::new(&stage.shader.path) == config_dir.join("background.glsl")
            && stage.uniforms["level"] == Uniform::Float(0.8))
    );
    assert!(!cached("effect-only-expanded").window_effect_uniform_only);
}

fn exercise_preconfigured_component(
    runtime: &mut dyn ConfigRuntime,
    host: &RuntimeHost,
    original: &WaylandWindowSnapshot,
    traces: &Path,
) {
    let mut window = original.clone();
    window.id = "recipient".into();
    evaluate(runtime, &window);
    window.id = "preconfigure".into();
    for (title, preview, expected) in [
        ("opening", true, "changes=0/opening"),
        ("sizing", true, "changes=1/sizing"),
        ("visible", false, "changes=2/visible"),
    ] {
        window.title = title.into();
        let request = RuntimeRequest::Decoration(DecorationRequest::Evaluate {
            window: &window,
            preview,
        });
        let RuntimeReply::Evaluation(result) = runtime.request(0., request).unwrap() else {
            panic!("missing component evaluation");
        };
        assert_eq!(label(&result.node), Some(expected));
        if title == "opening" {
            assert!(
                matches!(result.actions.as_slice(), [action] if action.window_id == window.id
                && action.action == WaylandWindowAction::Focus)
            );
        } else if preview {
            assert!(result.actions.is_empty());
        } else {
            // Registration order wins over cross-window emission order. The
            // deferred action still precedes the fresh one for the same window.
            let actions: Vec<_> = result
                .actions
                .iter()
                .map(|action| (action.window_id.as_str(), action.action))
                .collect();
            assert_eq!(
                actions,
                [
                    ("recipient", WaylandWindowAction::Maximize),
                    ("recipient", WaylandWindowAction::Minimize),
                    ("preconfigure", WaylandWindowAction::Focus),
                ]
            );
        }
    }
    for window_id in ["preconfigure", "recipient"] {
        runtime
            .request(
                0.,
                RuntimeRequest::Decoration(DecorationRequest::Closed { window_id }),
            )
            .unwrap();
        assert!(matches!(host.pop(), Some(HostMessage::Env(env))
            if env.operations[0].value.as_deref() == Some(window_id)));
    }
    assert_eq!(
        fs::read_to_string(traces)
            .unwrap()
            .matches("preconfigure-cleanup:")
            .count(),
        1
    );
}

fn exercise_window_lifecycle(
    runtime: &mut dyn ConfigRuntime,
    host: &RuntimeHost,
    original: &WaylandWindowSnapshot,
    traces: &Path,
    config_dir: &Path,
) {
    let mut window = original.clone();
    window.id = "2".into();
    window.is_focused = false;
    for _ in 0..2 {
        let result = runtime
            .request(
                0.,
                RuntimeRequest::Decoration(DecorationRequest::Evaluate {
                    window: &window,
                    preview: true,
                }),
            )
            .unwrap();
        let RuntimeReply::Evaluation(result) = result else {
            panic!("missing preview")
        };
        let managed = result.managed_window;
        assert!(managed.managed && managed.idle && managed.visible && managed.interactive);
        assert_eq!(managed.workspace.unwrap(), "work");
        assert_eq!(managed.visible_outputs.unwrap(), ["A", "B"]);
        assert_eq!(managed.rect.unwrap().x, -10.5);
        assert_eq!(managed.transform, result.transform);
        assert_eq!(managed.transform.opacity, 0.);
        assert_eq!(managed.transform.origin.x, 0.5);
        assert_eq!(managed.transform.scale_x, 2.);
        assert_eq!(managed.transform.scale_y, 1.5);
        assert_eq!(managed.transform.translate_x, 12.);
        assert_eq!(managed.allow_tearing, Some(false));
        assert_eq!(managed.z_index, Some(-1));
        assert_eq!(
            managed.surface_policy.unwrap().opaque_region,
            shojiwm_lib::ssd::OpaqueRegionPolicy::Ignore
        );
        assert!(
            matches!(host.pop(), Some(HostMessage::ProcessActions(actions)) if actions.len() == 1)
        );
    }
    window.is_focused = true;
    evaluate(runtime, &window);
    let reply = runtime
        .request(
            1234.,
            RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                window_id: "2",
                window: Some(&window),
                force_full: false,
            }),
        )
        .unwrap();
    let RuntimeReply::CachedEvaluation(result) = reply else {
        panic!("missing cached result")
    };
    assert!(result.managed_window_only && result.node.is_none());
    assert_eq!(result.managed_window.workspace.unwrap(), 3);
    assert!(result.managed_window.visible_outputs.unwrap().is_empty());
    assert_eq!(result.managed_window.transform.opacity, 0.75);
    exercise_interactions(runtime, &window);
    exercise_images(runtime, &window, config_dir);
    exercise_shaders(runtime, &window, config_dir);
    let start = |window_id| RuntimeRequest::Decoration(DecorationRequest::StartClose { window_id });
    use shojiwm_lib::ssd::{
        ManagedWindowAnimationEasingSnapshot as Easing, ManagedWindowAnimationMode as Mode,
    };
    let RuntimeReply::Handler(result) = runtime.request(100., start("2")).unwrap() else {
        panic!("missing close result")
    };
    assert!(
        result.invoked
            && result.close_animation_duration_ms == Some(150)
            && result.next_poll_in_ms == Some(150)
    );
    let [cancel, schedule] = result.actions.as_slice() else {
        panic!("expected cancel and schedule")
    };
    assert_eq!(cancel.action, WaylandWindowAction::CancelAnimation);
    assert_eq!(cancel.channel.as_deref(), Some("入場"));
    assert_eq!(schedule.action, WaylandWindowAction::ScheduleAnimation);
    assert_eq!(schedule.window_id, "2");
    let animation = schedule.animation.as_ref().unwrap();
    assert_eq!(animation.channel, "default");
    let rect = animation.rect.as_ref().unwrap();
    assert_eq!(
        (rect.mode, rect.duration, rect.to.width),
        (Mode::Override, 120, 320.)
    );
    assert!(rect.from.is_none());
    let offset = animation.offset.as_ref().unwrap();
    assert_eq!(
        (offset.mode, offset.duration, offset.easing),
        (Mode::Add, 1, Easing::Linear)
    );
    assert_eq!((offset.from.unwrap().x, offset.to.y), (1., 8.));
    let opacity = animation.opacity.as_ref().unwrap();
    assert_eq!(
        (opacity.mode, opacity.from, opacity.to),
        (Mode::Multiply, Some(1.), 0.)
    );
    assert_eq!(
        opacity.easing,
        Easing::CubicBezier {
            x1: 0.1,
            y1: 0.2,
            x2: 0.3,
            y2: 0.4
        }
    );
    assert!(
        matches!(runtime.request(120., start("2")).unwrap(), RuntimeReply::Handler(result)
        if result.next_poll_in_ms == Some(130) && result.actions.is_empty())
    );
    assert!(
        matches!(runtime.request(249., RuntimeRequest::SchedulerTick).unwrap(), RuntimeReply::SchedulerTick(tick)
        if tick.next_poll_in_ms == Some(1) && tick.actions.is_empty())
    );
    assert!(
        matches!(runtime.request(250., RuntimeRequest::SchedulerTick).unwrap(), RuntimeReply::SchedulerTick(tick)
        if tick.next_poll_in_ms.is_none() && tick.actions.len() == 1 && tick.actions[0].window_id == "2" && tick.actions[0].action == WaylandWindowAction::FinalizeClose)
    );
    assert!(
        matches!(runtime.request(260., start("2")).unwrap(), RuntimeReply::Handler(result)
        if result.next_poll_in_ms.is_none() && result.actions.is_empty())
    );
    for _ in 0..2 {
        runtime
            .request(
                260.,
                RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "2" }),
            )
            .unwrap();
    }
    assert!(
        matches!(host.pop(),Some(HostMessage::Env(env)) if env.operations[0].value.as_deref() == Some("2"))
    );
    assert!(host.pop().is_none());
    assert!(
        matches!(runtime.request(260., start("2")).unwrap(), RuntimeReply::Handler(result) if !result.invoked)
    );
    let trace = fs::read_to_string(traces).unwrap();
    let phases: Vec<_> = trace
        .lines()
        .filter_map(|line| line.split_once(':').map(|(name, _)| name))
        .filter(|name| name.contains("-2"))
        .collect();
    assert_eq!(
        phases,
        [
            "open-2",
            "initial-2",
            "focus-2-False",
            "focus-2-True",
            "first-2",
            "closing-2",
            "closed-2"
        ]
    );

    window.id = "3".into();
    evaluate(runtime, &window);
    assert!(
        matches!(runtime.request(270., start("3")).unwrap(),RuntimeReply::Handler(result)
        if result.actions.len() == 1 && result.actions[0].action == WaylandWindowAction::FinalizeClose)
    );
    runtime
        .request(
            271.,
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "3" }),
        )
        .unwrap();
    assert!(matches!(host.pop(), Some(HostMessage::Env(_))));
}

fn exercise_window_requests(
    runtime: &mut dyn ConfigRuntime,
    host: &RuntimeHost,
    original: &WaylandWindowSnapshot,
    traces: &Path,
) {
    use shojiwm_lib::{runtime_api::WindowRequest, ssd::*};
    let mut window = original.clone();
    window.id = "4".into();
    let point = WindowResizePointSnapshot { x: 3.5, y: 1. };
    let motion = WindowMoveEventSnapshot {
        source: WindowMoveSourceSnapshot::Modifier,
        phase: WindowMovePhaseSnapshot::Update,
        start_pointer: point,
        current_pointer: point,
        delta: point,
        start_rect: window.rect,
        current_rect: window.rect,
        output_name: Some("画面".into()),
        modifiers: PointerModifierStateSnapshot {
            logo: false,
            alt: false,
            ctrl: false,
            shift: true,
        },
        timestamp: 20,
    };
    let moving = RuntimeRequest::Window(WindowRequest::Move {
        window_id: "4",
        event: &motion,
    });
    assert!(
        matches!(runtime.request(1., moving).unwrap(),RuntimeReply::WindowMove(result) if !result.invoked)
    );
    let source = WindowStateRequestSourceSnapshot::ClientCsd;
    let maximize = WindowMaximizeRequestEventSnapshot {
        maximized: true,
        source,
        timestamp: 2,
    };
    let minimize = WindowMinimizeRequestEventSnapshot {
        minimized: true,
        source,
        timestamp: 3,
    };
    let fullscreen = WindowFullscreenRequestEventSnapshot {
        fullscreen: true,
        output_name: Some("画面".into()),
        source,
        timestamp: 4,
    };
    let activate = WindowActivateRequestEventSnapshot {
        source: WindowActivateRequestSourceSnapshot::XdgActivation,
        timestamp: 5,
    };
    for (request, action) in [
        (
            WindowRequest::Maximize {
                window: &window,
                event: &maximize,
            },
            WaylandWindowAction::Maximize,
        ),
        (
            WindowRequest::Minimize {
                window: &window,
                event: &minimize,
            },
            WaylandWindowAction::Minimize,
        ),
        (
            WindowRequest::Fullscreen {
                window: &window,
                event: &fullscreen,
            },
            WaylandWindowAction::Fullscreen,
        ),
        (
            WindowRequest::Activate {
                window: &window,
                event: &activate,
            },
            WaylandWindowAction::Focus,
        ),
    ] {
        assert!(
            matches!(runtime.request(2.,RuntimeRequest::Window(request)).unwrap(),
            RuntimeReply::WindowStateRequest(result) if result.invoked && result.actions.len() == 1 && result.actions[0].window_id == "4" && result.actions[0].action == action)
        );
    }
    let trace = fs::read_to_string(traces).unwrap();
    assert_eq!(trace.matches("open-4:").count(), 1);
    assert!(!trace.contains("first-4:"));
    evaluate(runtime, &window);
    assert_eq!(
        fs::read_to_string(traces)
            .unwrap()
            .matches("first-4:")
            .count(),
        1
    );
    assert!(
        matches!(runtime.request(20.,moving).unwrap(),RuntimeReply::WindowMove(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Focus)
    );
    let resize = WindowResizeEventSnapshot {
        source: WindowResizeSourceSnapshot::ClientCsd,
        phase: WindowResizePhaseSnapshot::Start,
        edges: WindowResizeEdgesSnapshot {
            left: false,
            right: true,
            top: true,
            bottom: false,
        },
        start_pointer: point,
        current_pointer: point,
        delta: point,
        start_rect: window.rect,
        current_rect: window.rect,
        output_name: None,
        timestamp: 21,
    };
    let resizing = RuntimeRequest::Window(WindowRequest::Resize {
        window_id: "4",
        event: &resize,
    });
    assert!(
        matches!(runtime.request(21.,resizing).unwrap(),RuntimeReply::WindowResize(result) if result.invoked && result.actions[0].action == WaylandWindowAction::Close)
    );
    runtime
        .request(
            22.,
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id: "4" }),
        )
        .unwrap();
    assert!(matches!(host.pop(), Some(HostMessage::Env(_))));
    assert!(
        matches!(runtime.request(23.,resizing).unwrap(),RuntimeReply::WindowResize(result) if !result.invoked)
    );
}

fn exercise_policy(
    runtime: &mut dyn ConfigRuntime,
    window: &WaylandWindowSnapshot,
    customized: bool,
) {
    use shojiwm_lib::ssd::{
        WindowDecorationModeSnapshot as Mode, WindowDecorationPolicyContextSnapshot,
        WindowDecorationPolicyReasonSnapshot, WindowDecorationProtocolSnapshot,
    };
    let mut context = WindowDecorationPolicyContextSnapshot {
        protocol: WindowDecorationProtocolSnapshot::XdgDecorationV1,
        client_preference: Some(Mode::Client),
        can_negotiate: true,
        reason: WindowDecorationPolicyReasonSnapshot::ClientRequest,
    };
    if customized {
        let mut invalid = window.clone();
        invalid.title = "invalid policy".into();
        assert!(
            runtime
                .request(
                    0.,
                    RuntimeRequest::Decoration(DecorationRequest::Policy {
                        window: &invalid,
                        context: &context
                    })
                )
                .unwrap_err()
                .to_string()
                .contains("Unknown window decoration mode")
        );
    }
    let expected = if customized {
        Mode::Client
    } else {
        Mode::Server
    };
    assert!(
        matches!(runtime.request(0.,RuntimeRequest::Decoration(DecorationRequest::Policy {window,context:&context})).unwrap(), RuntimeReply::DecorationPolicy(result) if result.mode == expected)
    );
    context.client_preference = None;
    assert!(
        matches!(runtime.request(0.,RuntimeRequest::Decoration(DecorationRequest::Policy {window,context:&context})).unwrap(), RuntimeReply::DecorationPolicy(result) if result.mode == Mode::Server)
    );
}
