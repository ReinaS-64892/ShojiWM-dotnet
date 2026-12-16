use std::{
    collections::{BTreeMap, BTreeSet, HashMap},
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
};

use super::{
    assets::Assets,
    host::InProcessDotNetHost,
    native::{
        BridgeError, ConfigUpdates, DeviceStateRequest, EvaluateCachedRequest,
        EvaluateCandidatePreviewRequest, EvaluatePreviewRequest, EvaluateRequest,
        EvaluationContext, EvaluationResponse, InvokeHandlerRequest, WorkspaceActivateRequest,
    },
};
use crate::pointer::Hook;
use shojiwm_lib::runtime_api::{HostMessage, RuntimeHost};
use shojiwm_lib::runtime_input::RuntimeInputDeviceSnapshot;
use shojiwm_lib::runtime_process::RuntimeProcessEntry;
use shojiwm_lib::ssd::DecorationPointerMoveAsyncInvocation;
use shojiwm_lib::ssd::{
    DecorationCachedEvaluationResult, DecorationEvaluationError, DecorationEvaluationResult,
    DecorationEvaluator, DecorationHandlerInvocation, DecorationTree, WaylandOutputSnapshot,
    WaylandWindowSnapshot,
};

/// Managed bridge reusing upstream's public snapshot, tree and reply types.
#[derive(Debug, Clone)]
pub struct DotNetDecorationEvaluator {
    component: PathBuf,
    config: PathBuf,
    config_dir: PathBuf,
    state: Arc<Mutex<RuntimeState>>,
    pending: Option<Arc<PendingAssembly>>,
    // Drops after pending cleanup and the state/host, so config dependencies
    // remain available during abort/dispose as well as ordinary shutdown.
    generation: Option<Arc<super::assembly::GenerationDirectory>>,
    runtime_host: RuntimeHost,
}

/// A prepared candidate must be aborted when validation, a newer save or event
/// delivery cancels it. The lease holds no old generation/assembly directory.
#[derive(Debug)]
struct PendingAssembly {
    state: Arc<Mutex<RuntimeState>>,
    completed: AtomicBool,
}

impl Drop for PendingAssembly {
    fn drop(&mut self) {
        if !self.completed.load(Ordering::Acquire) {
            let owner = DotNetDecorationEvaluator {
                component: PathBuf::new(),
                config_dir: PathBuf::new(),
                config: PathBuf::new(),
                state: self.state.clone(),
                generation: None,
                pending: None,
                runtime_host: RuntimeHost::detached(),
            };
            if let Ok(mut state) = owner.lock() {
                if let Err(error) = owner.use_host(&mut state, |host| host.abort_assembly()) {
                    tracing::warn!(%error, "failed to abort prepared C# assembly");
                }
            }
        }
    }
}

#[derive(Debug)]
struct CachedWindow {
    snapshot: WaylandWindowSnapshot,
    result: DecorationEvaluationResult,
    tree_id: u64,
}

impl CachedWindow {
    // Keep the validated tree in the cache. Only copy it into the reply when
    // the compositor cannot address the changes as patches.
    fn update(&mut self, previous: Option<&Self>) -> DecorationCachedEvaluationResult {
        let mut reply = self.unchanged();
        reply.actions = std::mem::take(&mut self.result.actions);
        if !previous.is_some_and(|old| {
            super::composition::changes(
                &old.result.node,
                &self.result.node,
                &mut reply.node_patches,
            )
        }) {
            reply.node_patches.clear();
            reply.node = Some(self.result.node.clone());
            reply.managed_window_only = false;
            return reply;
        }
        reply.window_effect_uniform_only = super::composition::window_uniform_only(
            previous.and_then(|old| old.result.window_effects.as_ref()),
            self.result.window_effects.as_ref(),
        );
        reply.managed_window_only = reply.node_patches.is_empty();
        reply.dirty_node_ids = reply
            .node_patches
            .iter()
            .map(|p| p.node_id().to_owned())
            .collect();
        // Multiple shader uniforms of the same node are emitted together.
        reply.dirty_node_ids.dedup();
        reply
    }

    fn unchanged(&self) -> DecorationCachedEvaluationResult {
        DecorationCachedEvaluationResult {
            node: None,
            node_patches: Vec::new(),
            transform: self.result.transform,
            managed_window: self.result.managed_window.clone(),
            window_effects: self.result.window_effects.clone(),
            window_effect_uniform_only: false,
            dirty_node_ids: Vec::new(),
            managed_window_only: true,
            next_poll_in_ms: self.result.next_poll_in_ms,
            actions: Vec::new(),
        }
    }
}

#[derive(Debug)]
enum DirtyScope {
    Full,
    Managed,
    Nodes(BTreeSet<String>),
}

impl DirtyScope {
    fn merge(&mut self, next: Self) {
        match (&mut *self, next) {
            (Self::Nodes(paths), Self::Nodes(more)) => paths.extend(more),
            (Self::Managed, Self::Managed) => {}
            _ => *self = Self::Full,
        }
    }
}

#[derive(Debug, Default)]
struct RuntimeState {
    // Notification and cache invalidation have different lifetimes. Sending a
    // dirty ID does not mean the compositor has re-evaluated that window yet.
    notify: BTreeSet<String>,
    runtime_dirty: bool,
    dirty_layers: BTreeSet<String>,
    stale: BTreeMap<String, DirtyScope>,
    scheduler: super::scheduler::Scheduler,
    background: Option<shojiwm_lib::ssd::BackgroundEffectConfig>,
    has_workspace_config: bool,
    has_input_config: bool,
    layout: Option<shojiwm_lib::keyboard_layout::KeyboardLayoutSnapshot>,
    host: Option<InProcessDotNetHost>,
    failure: Option<String>,
    displays: BTreeMap<String, WaylandOutputSnapshot>,
    inputs: BTreeMap<String, RuntimeInputDeviceSnapshot>,
    windows: BTreeMap<String, CachedWindow>,
}

// The public reply types share window fields, but only a scheduler tick
// carries global and layer invalidations. Log the final, merged delivery.
static DEBUG_SSD: std::sync::LazyLock<bool> = std::sync::LazyLock::new(|| {
    std::env::var_os("SHOJI_SSD_SUPPRESSION_DEBUG").is_some_and(|v| !v.is_empty())
});

fn log_dirty(
    global: bool,
    layers: &[String],
    windows: &[String],
    managed: &[String],
    nodes: &HashMap<String, Vec<String>>,
    actions: &[shojiwm_lib::ssd::RuntimeWindowAction],
    delay: Option<u64>,
) {
    use std::io::Write;
    if !*DEBUG_SSD || (!global && layers.is_empty() && windows.is_empty()) {
        return;
    }
    let details = serde_json::json!({
        "runtimeDirty": global,
        "dirtyWindowIds": windows,
        "dirtyLayerIds": layers,
        "dirtyManagedWindowIds": managed,
        "dirtyWindowNodeIds": nodes,
        "dirtyLayerNodeIds": {},
        "actions": actions.iter().map(|action| serde_json::json!({
            "windowId": action.window_id, "action": action.action,
        })).collect::<Vec<_>>(),
        "nextPollInMs": delay,
    });
    let _ = writeln!(
        std::io::stdout(),
        "ssd-suppression runtime-collect-dirty {details}"
    );
}

impl RuntimeState {
    fn next_delay(&self, next_close: Option<u64>) -> Option<u64> {
        if self.runtime_dirty || !self.notify.is_empty() || !self.dirty_layers.is_empty() {
            // Ask for a tick to deliver invalidations absent from this reply.
            Some(0)
        } else {
            self.scheduler.delay().into_iter().chain(next_close).min()
        }
    }

    fn invalidate(&mut self, id: String, scope: DirtyScope) {
        self.notify.insert(id.clone());
        match self.stale.entry(id) {
            std::collections::btree_map::Entry::Vacant(entry) => {
                entry.insert(scope);
            }
            std::collections::btree_map::Entry::Occupied(mut entry) => entry.get_mut().merge(scope),
        }
    }

    fn drain_windows(
        &mut self,
        ids: &mut Vec<String>,
        managed: &mut Vec<String>,
        nodes: &mut HashMap<String, Vec<String>>,
    ) {
        // Existing IDs (e.g. a close deadline) always require full evaluation.
        let existing = ids.len();
        for id in std::mem::take(&mut self.notify) {
            if ids[..existing].contains(&id) {
                self.stale.insert(id, DirtyScope::Full);
                continue;
            }
            match self.stale.get(&id) {
                Some(DirtyScope::Managed) => managed.push(id.clone()),
                Some(DirtyScope::Nodes(paths)) => {
                    nodes.insert(id.clone(), paths.iter().cloned().collect());
                }
                _ => {}
            }
            ids.push(id);
        }
        ids.sort();
        ids.dedup();
    }

    fn refreshed(&mut self, id: &str) {
        self.notify.remove(id);
        self.stale.remove(id);
    }

    fn fail_host(&mut self, error: String) {
        self.failure = Some(format!("{error}; ShojiWM restart required"));
    }
}

// InProcessDotNetHost owns RAII destruction on the managed host thread.
// CLR/bootstrap remain loaded for process lifetime.

impl DotNetDecorationEvaluator {
    pub fn new(component: PathBuf, config: PathBuf) -> Self {
        Self {
            component,
            config_dir: config
                .parent()
                .unwrap_or(std::path::Path::new("."))
                .to_owned(),
            config,
            state: Arc::new(Mutex::new(RuntimeState::default())),
            generation: None,
            pending: None,
            runtime_host: RuntimeHost::detached(),
        }
    }

    pub(crate) fn with_config_dir(mut self, dir: PathBuf) -> Self {
        self.config_dir = dir;
        self
    }

    pub fn with_host(mut self, host: RuntimeHost) -> Self {
        self.runtime_host = host;
        self
    }

    pub(crate) fn for_generation(
        component: PathBuf,
        config: PathBuf,
        directory: Arc<super::assembly::GenerationDirectory>,
    ) -> Self {
        let mut evaluator = Self::new(component, config);
        evaluator.generation = Some(directory);
        evaluator
    }

    pub(crate) fn has_active_host(&self) -> bool {
        self.state
            .lock()
            .is_ok_and(|state| state.failure.is_none() && state.host.is_some())
    }

    pub(crate) fn prepare_assembly(
        &self,
        config: PathBuf,
        directory: Arc<super::assembly::GenerationDirectory>,
    ) -> Result<Self, DecorationEvaluationError> {
        let mut next = self.clone();
        next.config = config;
        next.generation = Some(directory);
        next.pending = Some(Arc::new(PendingAssembly {
            state: self.state.clone(),
            completed: AtomicBool::new(false),
        }));
        {
            let mut state = self.lock()?;
            let path = next.config.to_str().ok_or_else(|| {
                DecorationEvaluationError::RuntimeProtocol("config path must be UTF-8".into())
            })?;
            self.use_host(&mut state, |host| host.prepare_assembly(path.to_owned()))?;
        }
        Ok(next)
    }

    /// Called exclusively within ConfigRuntime::reload, after all candidate
    /// previews validate. Retains the managed thread and permanent bootstrap.
    pub(crate) fn activate_prepared(&self) -> Result<(), DecorationEvaluationError> {
        if let Some(pending) = &self.pending {
            if pending.completed.load(Ordering::Acquire) {
                return Ok(());
            }
            let mut state = self.lock()?;
            let (mut updates, background) = self.read_configuration(&mut state)?;
            let committed = self.use_host(&mut state, |host| host.commit_assembly())?;
            state.background = background;
            updates.delta.debug_config = committed.debug_config;
            // Clear the outgoing generation's groups when its successor has no factory.
            let has_workspace_config = updates.delta.workspace_config.is_some();
            if state.has_workspace_config && !has_workspace_config {
                updates.delta.workspace_config = Some(Default::default());
            }
            state.has_workspace_config = has_workspace_config;
            let has_input_config = updates.delta.input_config.is_some();
            if state.has_input_config && !has_input_config {
                updates.delta.input_config = Some(Default::default());
            }
            state.has_input_config = has_input_config;
            state.scheduler = Default::default();
            state.notify.clear();
            state.runtime_dirty = false;
            state.dirty_layers.clear();
            state.stale.clear();
            self.publish(&mut state, *updates);
            state.windows.clear();
            pending.completed.store(true, Ordering::Release);
        }
        Ok(())
    }

    pub(crate) fn validate_candidate(
        &self,
        snapshot: &WaylandWindowSnapshot,
    ) -> Result<(), DecorationEvaluationError> {
        if self.pending.is_some() {
            self.render_candidate_preview(snapshot, 0).map(|_| ())
        } else {
            self.render_preview(snapshot, 0).map(|_| ())
        }
    }

    pub(crate) fn window_snapshots(
        &self,
    ) -> Result<Vec<WaylandWindowSnapshot>, DecorationEvaluationError> {
        Ok(self
            .lock()?
            .windows
            .values()
            .map(|entry| entry.snapshot.clone())
            .collect())
    }

    /// Dispose the managed host on its original thread. User cleanup can block;
    /// there is deliberately no unsafe thread termination or CLR restart.
    pub(crate) fn retire(&self, _reason: &str) {
        if let Ok(mut state) = self.state.lock() {
            state.host.take();
            state.windows.clear();
            state.failure = Some("runtime host retired; ShojiWM restart required".into());
        }
    }

    pub fn set_display_state(&self, displays: BTreeMap<String, WaylandOutputSnapshot>) {
        if let Ok(mut state) = self.state.lock() {
            state.displays = displays;
        }
    }

    pub fn set_keyboard_layout(
        &self,
        layout: Option<shojiwm_lib::keyboard_layout::KeyboardLayoutSnapshot>,
    ) {
        if let Ok(mut state) = self.state.lock() {
            state.layout = layout;
        }
    }

    pub(crate) fn begin_turn(
        &self,
        now_ms: f64,
        tick: bool,
    ) -> Result<Vec<shojiwm_lib::ssd::RuntimeWindowAction>, DecorationEvaluationError> {
        let mut state = self.lock()?;
        state.scheduler.advance(now_ms);
        if tick {
            return Ok(Vec::new());
        }
        self.advance_frame(&mut state)
    }

    fn advance_frame(
        &self,
        state: &mut RuntimeState,
    ) -> Result<Vec<shojiwm_lib::ssd::RuntimeWindowAction>, DecorationEvaluationError> {
        if !state.scheduler.animating {
            return Ok(Vec::new());
        }
        let tick = super::native::SchedulerTickSnapshot {
            now_ms: state.scheduler.now,
            due: vec![],
            frame_only: true,
        };
        let response = self.use_host(state, |host| host.scheduler_tick(tick))?;
        self.publish_callback(state, response.updates)?;
        Ok(response.actions)
    }

    pub(crate) fn finish_turn(
        &self,
        reply: &mut shojiwm_lib::runtime_api::RuntimeReply,
        next_close: Option<u64>,
    ) -> Result<(), DecorationEvaluationError> {
        use shojiwm_lib::runtime_api::RuntimeReply;
        let mut state = self.lock()?;
        // Only a scheduler tick can invalidate the popup cache or whole layers.
        if let RuntimeReply::SchedulerTick(tick) = reply {
            tick.runtime_dirty |= std::mem::take(&mut state.runtime_dirty);
            tick.dirty |= tick.runtime_dirty;
            if !state.dirty_layers.is_empty() {
                tick.dirty = true;
                tick.dirty_layer_ids
                    .extend(std::mem::take(&mut state.dirty_layers));
            }
        }
        // These public reply types have the same invalidation fields but
        // no common trait. Keep synchronous and asynchronous delivery aligned.
        macro_rules! deliver {
            ($reply:ident, $dirty:expr) => {
                deliver!($reply, $dirty, false, &[])
            };
            ($reply:ident, $dirty:expr, $global:expr, $layers:expr) => {{
                if !state.notify.is_empty() {
                    state.drain_windows(
                        &mut $reply.dirty_window_ids,
                        &mut $reply.dirty_managed_window_ids,
                        &mut $reply.dirty_window_node_ids,
                    );
                    if let Some(dirty) = $dirty {
                        *dirty = true;
                    }
                }
                $reply.next_poll_in_ms = state.next_delay(next_close);
                log_dirty(
                    $global,
                    $layers,
                    &$reply.dirty_window_ids,
                    &$reply.dirty_managed_window_ids,
                    &$reply.dirty_window_node_ids,
                    &$reply.actions,
                    $reply.next_poll_in_ms,
                );
            }};
        }
        match reply {
            RuntimeReply::LayerEffects(r) => r.next_poll_in_ms = state.next_delay(next_close),
            RuntimeReply::PopupEffects(r) => r.next_poll_in_ms = state.next_delay(next_close),
            RuntimeReply::Evaluation(r) => r.next_poll_in_ms = state.next_delay(next_close),
            RuntimeReply::CachedEvaluation(r) => r.next_poll_in_ms = state.next_delay(next_close),
            RuntimeReply::Handler(r) => deliver!(r, None::<&mut bool>),
            RuntimeReply::WindowMove(r) => deliver!(r, Some(&mut r.dirty)),
            RuntimeReply::WindowResize(r) => deliver!(r, Some(&mut r.dirty)),
            RuntimeReply::WindowStateRequest(r) => deliver!(r, Some(&mut r.dirty)),
            RuntimeReply::PointerHook(r) => deliver!(r, Some(&mut r.dirty)),
            RuntimeReply::KeyBinding(r) => deliver!(r, Some(&mut r.dirty)),
            RuntimeReply::SchedulerTick(r) => {
                deliver!(r, Some(&mut r.dirty), r.runtime_dirty, &r.dirty_layer_ids)
            }
            _ => {}
        }
        Ok(())
    }

    pub(crate) fn tick(
        &self,
    ) -> Result<shojiwm_lib::ssd::DecorationSchedulerTick, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let mut tick = shojiwm_lib::ssd::DecorationSchedulerTick::default();
        let woken = state
            .host
            .as_ref()
            .is_some_and(InProcessDotNetHost::take_wake);
        if let Some(due) = state.scheduler.due(woken) {
            let response = self.use_host(&mut state, |host| host.scheduler_tick(due))?;
            self.publish_callback(&mut state, response.updates)?;
            tick.runtime_dirty = response.invoked;
            tick.dirty = tick.runtime_dirty;
            tick.actions = response.actions;
        }
        Ok(tick)
    }

    pub fn sync_devices(
        &self,
        now: u64,
    ) -> Result<Vec<shojiwm_lib::ssd::RuntimeWindowAction>, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = DeviceStateRequest {
            context: Self::context(&state, now),
            layout: state.layout.clone(),
        };
        let response = self.use_host(&mut state, |host| host.device_state(request))?;
        if let Some(updates) = &response.updates {
            state.has_input_config |= updates.delta.input_config.is_some();
        }
        self.publish_callback(&mut state, response.updates)?;
        Ok(response.actions)
    }

    pub fn set_input_state(&self, inputs: BTreeMap<String, RuntimeInputDeviceSnapshot>) {
        if let Ok(mut state) = self.state.lock() {
            state.inputs = inputs;
        }
    }

    fn lock(&self) -> Result<std::sync::MutexGuard<'_, RuntimeState>, DecorationEvaluationError> {
        self.state.lock().map_err(|_| {
            DecorationEvaluationError::RuntimeProtocol(".NET runtime mutex poisoned".into())
        })
    }

    // Shared host lifetime/error mechanics, never an operation discriminator.
    fn use_host<T>(
        &self,
        state: &mut RuntimeState,
        call: impl FnOnce(&mut InProcessDotNetHost) -> Result<T, BridgeError>,
    ) -> Result<T, DecorationEvaluationError> {
        if let Some(error) = &state.failure {
            return Err(DecorationEvaluationError::RuntimeProtocol(error.clone()));
        }
        if state.host.is_none() {
            match InProcessDotNetHost::start_with_host(
                &self.component,
                &self.config,
                self.runtime_host.clone(),
            ) {
                Ok(host) => state.host = Some(host),
                Err(error) => {
                    state.fail_host(error.clone());
                    return Err(DecorationEvaluationError::RuntimeProtocol(error));
                }
            }
        }
        let host = state.host.as_mut().expect("host initialized above");
        host.frame_ms = state.scheduler.now;
        let result = call(host);
        match result {
            Ok(value) => Ok(value),
            Err(BridgeError::Semantic(error)) => {
                Err(DecorationEvaluationError::RuntimeProtocol(error))
            }
            Err(BridgeError::Host(error)) => {
                state.fail_host(error.clone());
                Err(DecorationEvaluationError::RuntimeProtocol(error))
            }
        }
    }
    fn context(state: &RuntimeState, now_ms: u64) -> EvaluationContext {
        EvaluationContext {
            now_ms,
            displays: state.displays.clone(),
            inputs: state.inputs.clone(),
        }
    }
    pub(crate) fn background_effect(
        &self,
    ) -> Result<Option<shojiwm_lib::ssd::BackgroundEffectConfig>, DecorationEvaluationError> {
        Ok(self.lock()?.background.clone())
    }
    fn read_configuration(
        &self,
        state: &mut RuntimeState,
    ) -> Result<
        (
            Box<ConfigUpdates>,
            Option<shojiwm_lib::ssd::BackgroundEffectConfig>,
        ),
        DecorationEvaluationError,
    > {
        let request = DeviceStateRequest {
            context: Self::context(state, 0),
            layout: state.layout.clone(),
        };
        let mut config = self.use_host(state, |host| host.read_configuration(request))?;
        if let Some(background) = &mut config.background {
            Assets(&self.config_dir).effect(background)?;
        }
        let background = config.background.map(TryInto::try_into).transpose()?;
        let mut updates = config.updates;
        let delta = &mut updates.delta;
        self.validate_updates(delta)?;
        Ok((updates, background))
    }

    fn validate_updates(
        &self,
        delta: &mut shojiwm_lib::runtime_api::RuntimeConfigDelta,
    ) -> Result<(), DecorationEvaluationError> {
        if let Some(bindings) = &delta.key_binding_config {
            for entry in &bindings.entries {
                entry.compile().map_err(|error| {
                    DecorationEvaluationError::RuntimeProtocol(format!(
                        "key binding '{}': {error}",
                        entry.id
                    ))
                })?;
            }
        }
        if let Some(pointer) = &delta.pointer_config {
            for modifier in [
                &pointer.window_move_modifier,
                &pointer.window_resize_modifier,
            ]
            .into_iter()
            .flatten()
            {
                shojiwm_lib::runtime_pointer::parse_runtime_pointer_modifier(modifier).map_err(
                    |error| DecorationEvaluationError::RuntimeProtocol(error.to_string()),
                )?;
            }
        }
        if let Some(config) = &mut delta.process_config {
            for entry in &mut config.entries {
                let (RuntimeProcessEntry::Once { cwd, .. }
                | RuntimeProcessEntry::Service { cwd, .. }) = entry;
                self.resolve_cwd(cwd)?;
            }
        }
        for action in &mut delta.process_actions {
            self.resolve_cwd(&mut action.cwd)?;
        }
        Ok(())
    }

    fn resolve_cwd(&self, cwd: &mut Option<String>) -> Result<(), DecorationEvaluationError> {
        if let Some(path) = cwd {
            Assets(&self.config_dir).resolve(path)?;
        }
        Ok(())
    }

    fn publish(&self, state: &mut RuntimeState, updates: ConfigUpdates) {
        let mut scopes: HashMap<_, _> = updates
            .window_scopes
            .into_iter()
            .map(|scope| {
                let change = if scope.node_ids.is_empty() {
                    DirtyScope::Managed
                } else {
                    DirtyScope::Nodes(scope.node_ids.into_iter().collect())
                };
                (scope.window_id, change)
            })
            .collect();
        for id in updates.dirty_window_ids {
            if state.windows.contains_key(&id) {
                let scope = scopes.remove(&id).unwrap_or(DirtyScope::Full);
                state.invalidate(id, scope);
            }
        }
        state.runtime_dirty |= updates.runtime_dirty;
        state.dirty_layers.extend(updates.dirty_layer_ids);
        state.scheduler.animating = updates.animating;
        state.scheduler.apply(updates.polls);
        // The environment must be applied before any services or spawn actions.
        if let Some(env) = updates.env {
            self.runtime_host.send(HostMessage::Env(env));
        }
        if let Some(cursor) = updates.cursor {
            self.runtime_host.send(HostMessage::Cursor(cursor));
        }
        updates.delta.publish(&self.runtime_host);
    }

    fn publish_callback(
        &self,
        state: &mut RuntimeState,
        updates: Option<Box<ConfigUpdates>>,
    ) -> Result<(), DecorationEvaluationError> {
        if let Some(mut updates) = updates {
            self.validate_updates(&mut updates.delta)?;
            self.publish(state, *updates);
        }
        Ok(())
    }

    pub(crate) fn window_request(
        &self,
        request: shojiwm_lib::runtime_api::WindowRequest<'_>,
    ) -> Result<shojiwm_lib::runtime_api::RuntimeReply, DecorationEvaluationError> {
        use super::native::WindowEventRequest;
        use shojiwm_lib::runtime_api::{RuntimeReply, WindowRequest};
        use shojiwm_lib::ssd::{
            DecorationWindowMoveInvocation, DecorationWindowResizeInvocation,
            DecorationWindowStateRequestInvocation,
        };
        let mut state = self.lock()?;
        let response = self.use_host(&mut state, |host| match request {
            WindowRequest::Move { window_id, event } => {
                host.window_move(WindowEventRequest(window_id.to_owned(), event.clone()))
            }
            WindowRequest::Resize { window_id, event } => {
                host.window_resize(WindowEventRequest(window_id.to_owned(), event.clone()))
            }
            WindowRequest::Maximize { window, event } => {
                host.window_maximize(WindowEventRequest(window.clone(), event.clone()))
            }
            WindowRequest::Minimize { window, event } => {
                host.window_minimize(WindowEventRequest(window.clone(), event.clone()))
            }
            WindowRequest::Fullscreen { window, event } => {
                host.window_fullscreen(WindowEventRequest(window.clone(), event.clone()))
            }
            WindowRequest::Activate { window, event } => {
                host.window_activate(WindowEventRequest(window.clone(), event.clone()))
            }
        })?;
        self.publish_callback(&mut state, response.updates)?;
        let invoked = response.invoked;
        let actions = response.actions;
        Ok(match request {
            WindowRequest::Move { .. } => {
                RuntimeReply::WindowMove(DecorationWindowMoveInvocation {
                    invoked,
                    actions,
                    ..Default::default()
                })
            }
            WindowRequest::Resize { .. } => {
                RuntimeReply::WindowResize(DecorationWindowResizeInvocation {
                    invoked,
                    actions,
                    ..Default::default()
                })
            }
            WindowRequest::Maximize { window, .. }
            | WindowRequest::Minimize { window, .. }
            | WindowRequest::Fullscreen { window, .. }
            | WindowRequest::Activate { window, .. } => {
                if let Some(entry) = state.windows.get_mut(&window.id) {
                    entry.snapshot.clone_from(window);
                }
                RuntimeReply::WindowStateRequest(DecorationWindowStateRequestInvocation {
                    invoked,
                    actions,
                    ..Default::default()
                })
            }
        })
    }

    pub(crate) fn pointer_hook(
        &self,
        event: Hook,
    ) -> Result<DecorationPointerMoveAsyncInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        self.dispatch_hook(&mut state, event, false)
    }

    pub(crate) fn post_pointer_hook(
        &self,
        now_ms: f64,
        event: Hook,
    ) -> Result<(), DecorationEvaluationError> {
        // Async motion is lossy when a synchronous request owns the host.
        let Ok(mut state) = self.state.try_lock() else {
            return Ok(());
        };
        if state.host.is_none() {
            return Ok(());
        }
        state.scheduler.advance(now_ms);
        let actions = self.advance_frame(&mut state)?;
        let mut result = self.dispatch_hook(&mut state, event, true)?;
        result.actions.splice(..0, actions);
        state.drain_windows(
            &mut result.dirty_window_ids,
            &mut result.dirty_managed_window_ids,
            &mut result.dirty_window_node_ids,
        );
        result.dirty = !result.dirty_window_ids.is_empty();
        if state.runtime_dirty || !state.dirty_layers.is_empty() {
            result.next_poll_in_ms = Some(0);
        }
        log_dirty(
            false,
            &[],
            &result.dirty_window_ids,
            &result.dirty_managed_window_ids,
            &result.dirty_window_node_ids,
            &result.actions,
            result.next_poll_in_ms,
        );
        self.runtime_host
            .send(HostMessage::PointerHookResult(result));
        Ok(())
    }

    fn dispatch_hook(
        &self,
        state: &mut RuntimeState,
        event: Hook,
        asynchronous: bool,
    ) -> Result<DecorationPointerMoveAsyncInvocation, DecorationEvaluationError> {
        use super::native::{GestureSwipeRequest, PointerMoveRequest};
        let response = self.use_host(state, |host| match event {
            Hook::Move(snapshot) => {
                host.pointer_move(PointerMoveRequest(snapshot.into(), asynchronous))
            }
            Hook::Swipe(snapshot) => {
                host.gesture_swipe(GestureSwipeRequest(snapshot, asynchronous))
            }
        })?;
        self.publish_callback(state, response.updates)?;
        Ok(DecorationPointerMoveAsyncInvocation {
            next_poll_in_ms: state.scheduler.delay(),
            invoked: response.invoked,
            actions: response.actions,
            ..Default::default()
        })
    }

    pub(crate) fn workspace_activate(
        &self,
        event: &shojiwm_lib::runtime_workspace::RuntimeWorkspaceActivateRequestSnapshot,
    ) -> Result<DecorationHandlerInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = WorkspaceActivateRequest(event.clone());
        let response = self.use_host(&mut state, |host| host.workspace_activate(request))?;
        self.publish_callback(&mut state, response.updates)?;
        Ok(DecorationHandlerInvocation {
            invoked: response.invoked,
            actions: response.actions,
            ..Default::default()
        })
    }

    pub(crate) fn invoke_key_binding(
        &self,
        id: &str,
    ) -> Result<shojiwm_lib::ssd::DecorationKeyBindingInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let response = self.use_host(&mut state, |host| host.invoke_key_binding(id.to_owned()))?;
        self.publish_callback(&mut state, response.updates)?;
        Ok(response.invocation)
    }
    pub fn preload(&self) -> Result<(), DecorationEvaluationError> {
        let mut state = self.lock()?;
        self.use_host(&mut state, |host| host.drain_preload())
    }
    pub fn lifecycle_enable(
        &self,
        reason: &str,
    ) -> Result<DecorationHandlerInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let response =
            self.use_host(&mut state, |host| host.lifecycle_enable(reason.to_owned()))?;
        let (mut updates, background) = self.read_configuration(&mut state)?;
        state.background = background;
        updates.delta.debug_config = updates.delta.debug_config.or(response.debug_config);
        state.has_workspace_config = updates.delta.workspace_config.is_some();
        state.has_input_config = updates.delta.input_config.is_some();
        self.publish(&mut state, *updates);
        Ok(DecorationHandlerInvocation {
            actions: response.actions,
            ..Default::default()
        })
    }
    fn evaluation_result(
        &self,
        state: &mut RuntimeState,
        live: bool,
        mut response: EvaluationResponse,
        cached_window: Option<&str>,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        let assets = Assets(&self.config_dir);
        for node in response.node.iter_mut().chain(&mut response.replacements) {
            assets.node(node)?;
        }
        assets.slots(&mut response.window_effects)?;
        let node = if response.base_tree_id != 0 {
            let entry = cached_window
                .and_then(|id| state.windows.get(id))
                .filter(|entry| entry.tree_id == response.base_tree_id)
                .ok_or_else(|| {
                    DecorationEvaluationError::RuntimeProtocol("unknown base tree".into())
                })?;
            super::composition::merge_subtrees(&entry.result.node, response.replacements)?
        } else {
            Self::decode_response_tree(response.node, true)?.ok_or_else(|| {
                DecorationEvaluationError::RuntimeProtocol("missing composition tree".into())
            })?
        };
        let window_effects = response.window_effects.map(TryInto::try_into).transpose()?;
        if live {
            self.publish_callback(state, response.updates)?;
        }
        let managed_window = response.managed_window.unwrap_or_default();
        Ok(DecorationEvaluationResult {
            node,
            transform: managed_window.transform,
            managed_window,
            window_effects,
            dirty_node_ids: Vec::new(),
            next_poll_in_ms: None,
            actions: response.actions,
        })
    }
    fn render(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = EvaluateRequest {
            snapshot: snapshot.clone(),
            window_id: Some(snapshot.id.clone()),
            context: Self::context(&state, now_ms),
        };
        let response = self.use_host(&mut state, |host| host.evaluate(request))?;
        let tree_id = response.tree_id;
        let result = self.evaluation_result(&mut state, true, response, None)?;
        state.refreshed(&snapshot.id);
        state.windows.insert(
            snapshot.id.clone(),
            CachedWindow {
                snapshot: snapshot.clone(),
                result: result.clone(),
                tree_id,
            },
        );
        Ok(result)
    }
    fn render_preview(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = EvaluatePreviewRequest {
            snapshot: snapshot.clone(),
            window_id: Some(snapshot.id.clone()),
            context: Self::context(&state, now_ms),
        };
        let response = self.use_host(&mut state, |host| host.evaluate_preview(request))?;
        let result = self.evaluation_result(&mut state, true, response, None)?;
        Ok(result)
    }
    fn render_candidate_preview(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = EvaluateCandidatePreviewRequest {
            snapshot: snapshot.clone(),
            window_id: Some(snapshot.id.clone()),
            context: Self::context(&state, now_ms),
        };
        let response =
            self.use_host(&mut state, |host| host.evaluate_candidate_preview(request))?;
        let result = self.evaluation_result(&mut state, false, response, None)?;
        Ok(result)
    }
    fn render_cached(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
        force_full: bool,
    ) -> Result<DecorationCachedEvaluationResult, DecorationEvaluationError> {
        if force_full {
            return self.render(snapshot, now_ms).map(Into::into);
        }
        let mut state = self.lock()?;
        let previous_id = state.windows.get(&snapshot.id).map_or(0, |w| w.tree_id);
        let request = EvaluateCachedRequest {
            tree_id: previous_id,
            snapshot: Some(snapshot.clone()),
            window_id: snapshot.id.clone(),
            context: Self::context(&state, now_ms),
        };
        let mut response = self.use_host(&mut state, |host| host.evaluate_cached(request))?;
        let tree_id = response.tree_id;
        if response.node.is_none() && response.replacements.is_empty() {
            let base = if response.base_tree_id == 0 {
                tree_id
            } else {
                response.base_tree_id
            };
            if base == 0 || base != previous_id {
                return Err(DecorationEvaluationError::RuntimeProtocol(
                    "cached evaluation omitted an unknown tree".into(),
                ));
            }
            Assets(&self.config_dir).slots(&mut response.window_effects)?;
            let effects = response.window_effects.map(TryInto::try_into).transpose()?;
            self.publish_callback(&mut state, response.updates)?;
            state.refreshed(&snapshot.id);
            let entry = state
                .windows
                .get_mut(&snapshot.id)
                .expect("matched cached tree");
            entry.snapshot.clone_from(snapshot);
            entry.tree_id = tree_id;
            let managed = response.managed_window.unwrap_or_default();
            entry.result.transform = managed.transform;
            entry.result.managed_window = managed;
            let uniform_only = super::composition::window_uniform_only(
                entry.result.window_effects.as_ref(),
                effects.as_ref(),
            );
            entry.result.window_effects = effects;
            let mut cached = entry.unchanged();
            cached.window_effect_uniform_only = uniform_only;
            cached.actions = response.actions;
            return Ok(cached);
        }
        let result = self.evaluation_result(&mut state, true, response, Some(&snapshot.id))?;
        state.refreshed(&snapshot.id);
        let mut next = CachedWindow {
            snapshot: snapshot.clone(),
            result,
            tree_id,
        };
        let reply = next.update(state.windows.get(&snapshot.id));
        state.windows.insert(snapshot.id.clone(), next);
        Ok(reply)
    }
    fn decode_response_tree(
        wire: Option<shojiwm_lib::ssd::WireDecorationNode>,
        required: bool,
    ) -> Result<Option<shojiwm_lib::ssd::DecorationNode>, DecorationEvaluationError> {
        let Some(wire) = wire else {
            return if required {
                Err(DecorationEvaluationError::RuntimeProtocol(
                    "missing serialized composition tree".into(),
                ))
            } else {
                Ok(None)
            };
        };
        // Same conversion/structural validation as the TS wire path.
        let tree = DecorationTree::new(wire.try_into()?);
        tree.validate().map_err(|error| {
            DecorationEvaluationError::RuntimeProtocol(format!(
                "invalid composition tree: {error:?}"
            ))
        })?;
        Ok(Some(tree.root))
    }
}

impl DecorationEvaluator for DotNetDecorationEvaluator {
    fn evaluate_window(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        self.render(snapshot, now_ms)
    }

    fn evaluate_layer_effects(
        &self,
        output_name: &str,
        layers: &[shojiwm_lib::ssd::WaylandLayerSnapshot],
        _now_ms: u64,
    ) -> Result<shojiwm_lib::ssd::LayerEffectEvaluationResult, DecorationEvaluationError> {
        use shojiwm_lib::ssd::*;
        let mut state = self.lock()?;
        let response = self.use_host(&mut state, |host| {
            host.layer_effects(output_name.to_owned(), layers.to_vec())
        })?;
        let mut effects = Vec::with_capacity(response.assignments.len());
        for mut entry in response.assignments {
            Assets(&self.config_dir).slots(&mut entry.effects)?;
            let effect = entry
                .effects
                .map(WindowEffectConfig::try_from)
                .transpose()?
                .map(validate_layer_effect_config)
                .transpose()?;
            effects.push(RuntimeLayerEffectAssignment {
                layer_id: entry.id,
                effects: effect,
            });
        }
        // Snapshots cover all outputs. Drop stale IDs and already refreshed
        // layers before adding invalidations raised by this callback batch.
        if !state.dirty_layers.is_empty() {
            let remaining: BTreeSet<_> = layers
                .iter()
                .filter(|layer| layer.output_name != output_name)
                .map(|layer| layer.id.as_str())
                .collect();
            state
                .dirty_layers
                .retain(|id| remaining.contains(id.as_str()));
        }
        self.publish_callback(&mut state, response.updates)?;
        Ok(LayerEffectEvaluationResult {
            effects,
            ..Default::default()
        })
    }
    fn evaluate_popup_effects(
        &self,
        output_name: &str,
        popups: &[shojiwm_lib::ssd::WaylandPopupSnapshot],
        _now_ms: u64,
    ) -> Result<shojiwm_lib::ssd::PopupEffectEvaluationResult, DecorationEvaluationError> {
        use shojiwm_lib::ssd::*;
        let mut state = self.lock()?;
        let response = self.use_host(&mut state, |host| {
            host.popup_effects(output_name.to_owned(), popups.to_vec())
        })?;
        let mut effects = Vec::with_capacity(response.assignments.len());
        for mut entry in response.assignments {
            Assets(&self.config_dir).slots(&mut entry.effects)?;
            let effect = entry
                .effects
                .map(WindowEffectConfig::try_from)
                .transpose()?
                .map(validate_popup_effect_config)
                .transpose()?;
            effects.push(RuntimePopupEffectAssignment {
                popup_id: entry.id,
                effects: effect,
                surface_policy: entry
                    .opaque_region
                    .map(|opaque_region| SurfacePolicy { opaque_region }),
            });
        }
        self.publish_callback(&mut state, response.updates)?;
        Ok(PopupEffectEvaluationResult {
            effects,
            ..Default::default()
        })
    }

    fn window_decoration_policy(
        &self,
        window: &WaylandWindowSnapshot,
        context: &shojiwm_lib::ssd::WindowDecorationPolicyContextSnapshot,
    ) -> Result<shojiwm_lib::ssd::WindowDecorationDecisionSnapshot, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = super::native::WindowEventRequest(window.clone(), *context);
        self.use_host(&mut state, |host| host.decoration_policy(request))
    }

    fn evaluate_window_preview(
        &self,
        snapshot: &WaylandWindowSnapshot,
        now_ms: u64,
    ) -> Result<DecorationEvaluationResult, DecorationEvaluationError> {
        self.render_preview(snapshot, now_ms)
    }

    fn evaluate_cached_window(
        &self,
        window_id: &str,
        snapshot: Option<&WaylandWindowSnapshot>,
        now_ms: u64,
        force_full: bool,
    ) -> Result<DecorationCachedEvaluationResult, DecorationEvaluationError> {
        if let Some(snapshot) = snapshot {
            if snapshot.id != window_id {
                return Err(DecorationEvaluationError::RuntimeProtocol(
                    "cached snapshot windowId mismatch".into(),
                ));
            }
            return self.render_cached(snapshot, now_ms, force_full);
        }
        let state = self.lock()?;
        if let Some(error) = &state.failure {
            return Err(DecorationEvaluationError::RuntimeProtocol(error.clone()));
        }
        let entry = state.windows.get(window_id).ok_or_else(|| {
            DecorationEvaluationError::RuntimeProtocol(format!(
                "unknown cached window: {window_id}"
            ))
        })?;
        if force_full || state.stale.contains_key(window_id) {
            let snapshot = entry.snapshot.clone();
            drop(state);
            return self.render_cached(&snapshot, now_ms, force_full);
        }
        Ok(entry.unchanged())
    }

    fn invoke_handler(
        &self,
        window_id: &str,
        handler_id: &str,
        now_ms: u64,
    ) -> Result<DecorationHandlerInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let request = InvokeHandlerRequest {
            window_id: window_id.to_owned(),
            handler_id: handler_id.to_owned(),
            context: Self::context(&state, now_ms),
        };
        let mut response = self.use_host(&mut state, |host| host.invoke_handler(request))?;
        let assets = Assets(&self.config_dir);
        if let Some(node) = &mut response.node {
            assets.node(node)?;
        }
        assets.slots(&mut response.window_effects)?;
        let node = Self::decode_response_tree(response.node, false)?;
        let window_effects: Option<shojiwm_lib::ssd::WindowEffectConfig> =
            response.window_effects.map(TryInto::try_into).transpose()?;
        self.publish_callback(&mut state, response.updates)?;
        let placement_only =
            response.invoked && node.is_none() && response.managed_window.is_some();
        let managed_window = response
            .invoked
            .then(|| response.managed_window.unwrap_or_default());
        if let Some(managed) = &managed_window {
            state.refreshed(window_id);
            if let Some(entry) = state.windows.get_mut(window_id) {
                if let Some(node) = &node {
                    // Only full handler replies replace the tree without a cache ID.
                    entry.tree_id = 0;
                    entry.result.node = node.clone();
                }
                let cached = &mut entry.result;
                cached.window_effects = window_effects.clone();
                cached.transform = managed.transform;
                cached.managed_window = managed.clone();
            }
        }
        let mut invocation = DecorationHandlerInvocation {
            invoked: response.invoked,
            transform: managed_window.as_ref().map(|m| m.transform),
            managed_window,
            window_effects,
            node,
            actions: response.actions,
            ..Default::default()
        };
        if placement_only {
            invocation.dirty_window_ids.push(window_id.to_owned());
            invocation
                .dirty_managed_window_ids
                .push(window_id.to_owned());
        }
        Ok(invocation)
    }

    fn start_close(
        &self,
        window_id: &str,
        _now_ms: u64,
    ) -> Result<DecorationHandlerInvocation, DecorationEvaluationError> {
        let mut state = self.lock()?;
        let response = self.use_host(&mut state, |host| host.start_close(window_id.to_owned()))?;
        self.publish_callback(&mut state, response.updates)?;
        Ok(DecorationHandlerInvocation {
            invoked: response.invoked,
            close_animation_duration_ms: Some(response.close_duration_ms),
            dirty_window_ids: if response.invoked {
                vec![window_id.to_owned()]
            } else {
                Vec::new()
            },
            actions: response.actions,
            ..Default::default()
        })
    }

    fn window_closed(&self, window_id: &str) -> Result<(), DecorationEvaluationError> {
        let mut state = self.lock()?;
        state.refreshed(window_id);
        state.windows.remove(window_id);
        let response =
            self.use_host(&mut state, |host| host.window_closed(window_id.to_owned()))?;
        self.publish_callback(&mut state, response.updates)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use shojiwm_lib::ssd::{
        DecorationNodeKind, WindowAction, window_model::WindowPositionSnapshot,
    };

    #[test]
    fn notifications_accumulate_until_refresh_and_never_narrow_full_changes() {
        let mut state = RuntimeState::default();
        let nodes = |path: &str| DirtyScope::Nodes(BTreeSet::from([path.to_owned()]));
        let drain = |state: &mut RuntimeState| {
            let mut reply = DecorationPointerMoveAsyncInvocation::default();
            state.drain_windows(
                &mut reply.dirty_window_ids,
                &mut reply.dirty_managed_window_ids,
                &mut reply.dirty_window_node_ids,
            );
            reply
        };
        state.invalidate("1".into(), nodes("b"));
        assert_eq!(drain(&mut state).dirty_window_node_ids["1"], ["b"]);
        assert!(drain(&mut state).dirty_window_ids.is_empty());
        state.invalidate("1".into(), nodes("a"));
        assert_eq!(drain(&mut state).dirty_window_node_ids["1"], ["a", "b"]);
        state.invalidate("1".into(), DirtyScope::Managed);
        state.invalidate("1".into(), nodes("c"));
        let full = drain(&mut state);
        assert_eq!(full.dirty_window_ids, ["1"]);
        assert!(full.dirty_managed_window_ids.is_empty() && full.dirty_window_node_ids.is_empty());
        state.refreshed("1");
        state.invalidate("1".into(), DirtyScope::Managed);
        assert_eq!(drain(&mut state).dirty_managed_window_ids, ["1"]);
        state.invalidate("1".into(), DirtyScope::Managed);
        state.refreshed("1");
        assert!(drain(&mut state).dirty_window_ids.is_empty());
    }

    fn snapshot() -> WaylandWindowSnapshot {
        let rect = WindowPositionSnapshot {
            x: 0.5,
            y: 0.0,
            width: 800.0,
            height: 600.0,
        };
        WaylandWindowSnapshot {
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
        }
    }

    #[test]
    fn shared_snapshot_fixture_matches_actual_rust_wire() {
        let fixture: serde_json::Value = serde_json::from_str(include_str!(
            "../../dotnet/ShojiWM.Tests/Fixtures/window.json"
        ))
        .unwrap();
        assert_eq!(serde_json::to_value(snapshot()).unwrap(), fixture);
    }

    #[test]
    fn invalid_tree_is_rejected() {
        for json in [
            r#"{"kind":"Box"}"#,
            r#"{"kind":"WindowBorder","children":[]}"#,
        ] {
            let wire = serde_json::from_str(json).unwrap();
            assert!(DotNetDecorationEvaluator::decode_response_tree(Some(wire), true).is_err());
        }
    }

    fn handler_id(node: &shojiwm_lib::ssd::DecorationNode) -> Option<&str> {
        if let DecorationNodeKind::Button(button) = &node.kind
            && let WindowAction::RuntimeHandler(id) = &button.action
        {
            return Some(id);
        }
        node.children.iter().find_map(handler_id)
    }

    #[test]
    #[ignore = "build .NET projects and set SHOJI_TEST_DOTNET_RUNTIME / SHOJI_TEST_DOTNET_CONFIG"]
    fn real_dotnet_host_decodes_example_and_dispatches_delegate() {
        let evaluator = DotNetDecorationEvaluator::new(
            std::env::var_os("SHOJI_TEST_DOTNET_RUNTIME")
                .expect("runtime bootstrap DLL path")
                .into(),
            std::env::var_os("SHOJI_TEST_DOTNET_CONFIG")
                .expect("example assembly path")
                .into(),
        );
        evaluator.preload().unwrap();
        evaluator.lifecycle_enable("initial").unwrap();
        let result = evaluator.evaluate_window(&snapshot(), 1234).unwrap();
        let tree = DecorationTree::new(result.node.clone());
        tree.validate().unwrap();
        let layout = tree
            .layout(shojiwm_lib::ssd::LogicalRect::new(0, 0, 802, 630))
            .unwrap();
        assert!(layout.window_slot_rect().is_some());
        assert!(!layout.render_primitives().is_empty());
        let handler = handler_id(&result.node).expect("close handler").to_string();
        let invoked = evaluator.invoke_handler("1", &handler, 1235).unwrap();
        assert!(invoked.invoked && invoked.node.is_some());
        assert_eq!(invoked.actions.len(), 1);
        assert_eq!(invoked.actions[0].window_id, "1");
        assert_eq!(
            invoked.actions[0].action,
            shojiwm_lib::ssd::WaylandWindowAction::Close
        );
        evaluator.window_closed("1").unwrap();
        assert!(
            !evaluator
                .invoke_handler("1", &handler, 1236)
                .unwrap()
                .invoked
        );
    }
}
