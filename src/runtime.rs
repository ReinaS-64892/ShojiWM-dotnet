use std::{
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
};

use shojiwm_lib::{
    runtime_api::{
        ConfigRuntime, DecorationRequest, HostMessage, InputRequest, LaunchContext,
        ReloadPreparation, RuntimeError, RuntimeEvent, RuntimeHost, RuntimeLauncher, RuntimeReply,
        RuntimeRequest, WorkspaceRequest, cli::ArgSpec,
    },
    ssd::DecorationEvaluator,
};

use crate::bridge::{assembly::GenerationDirectory, evaluator::DotNetDecorationEvaluator, source};
use crate::pointer::{Hook, PointerWorker};
use crate::watch::Watch;

#[derive(Debug, Clone, Copy, Default)]
pub struct DotNetLauncher;

const EXTRA_ARGS: &[ArgSpec] = &[
    ArgSpec {
        name: "decoration-runtime",
        env: Some("SHOJI_DECORATION_RUNTIME"),
        value_name: "DLL",
        help: "Permanent .NET bootstrap assembly",
    },
    ArgSpec {
        name: "dotnet-project",
        env: Some("SHOJI_DOTNET_PROJECT"),
        value_name: "CSPROJ",
        help: "Build this configuration project on preload and reload",
    },
];

// Keep the DLL deployment directory separate from the TypeScript config:
// staging copies all of its dependencies recursively.
fn installed_config(xdg: Option<PathBuf>, home: Option<PathBuf>) -> Option<PathBuf> {
    let base = xdg.filter(|path| path.is_absolute()).or_else(|| {
        home.filter(|path| path.is_absolute())
            .map(|path| path.join(".config"))
    })?;
    let dir = base.join("shojiwm/dotnet");
    let project = dir.join("Config.csproj");
    Some(if project.is_file() {
        project
    } else {
        dir.join("Config.dll")
    })
}

impl RuntimeLauncher for DotNetLauncher {
    fn name(&self) -> &'static str {
        "dotnet"
    }

    fn default_config_path(&self, dev: bool) -> Option<PathBuf> {
        if dev {
            return Some(
                PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                    .join("dotnet/ShojiWM.Example/ShojiWM.Example.csproj"),
            );
        }
        installed_config(
            std::env::var_os("XDG_CONFIG_HOME").map(PathBuf::from),
            std::env::var_os("HOME").map(PathBuf::from),
        )
    }

    fn extra_args(&self) -> &'static [ArgSpec] {
        EXTRA_ARGS
    }

    fn launch(&self, context: LaunchContext) -> Box<dyn ConfigRuntime> {
        // Construction is inert: no filesystem reads, CLR startup or config code.
        Box::new(DotNetRuntime::new(context))
    }
}

/// Owns the managed runtime and its reload worker through the public lifecycle.
pub struct DotNetRuntime {
    context: LaunchContext,
    evaluator: Option<DotNetDecorationEvaluator>,
    pointer: PointerWorker,
    preparation: Option<ReloadJob>,
    enabled: bool,
    stopped: bool,
    close_deadlines: std::collections::BTreeMap<String, Option<u64>>,
    devices_dirty: bool,
    device_actions: Vec<shojiwm_lib::ssd::RuntimeWindowAction>,
    layout: Option<shojiwm_lib::keyboard_layout::KeyboardLayoutSnapshot>,
    displays: std::collections::BTreeMap<String, shojiwm_lib::ssd::WaylandOutputSnapshot>,
    inputs:
        std::collections::BTreeMap<String, shojiwm_lib::runtime_input::RuntimeInputDeviceSnapshot>,
}

fn error(message: impl Into<String>) -> RuntimeError {
    RuntimeError::RuntimeProtocol(message.into())
}

impl DotNetRuntime {
    pub fn new(context: LaunchContext) -> Self {
        Self {
            context,
            evaluator: None,
            pointer: PointerWorker::default(),
            preparation: None,
            enabled: false,
            stopped: false,
            close_deadlines: Default::default(),
            devices_dirty: false,
            device_actions: Vec::new(),
            layout: None,
            displays: Default::default(),
            inputs: Default::default(),
        }
    }

    fn ensure_running(&self) -> Result<(), RuntimeError> {
        if self.stopped {
            Err(error(".NET runtime has been shut down"))
        } else {
            Ok(())
        }
    }

    fn next_close_poll(&self, now: u64) -> Option<u64> {
        self.close_deadlines
            .values()
            .flatten()
            .min()
            .map(|at| at.saturating_sub(now))
    }

    fn evaluator(&self) -> Result<&DotNetDecorationEvaluator, RuntimeError> {
        self.ensure_running()?;
        self.evaluator
            .as_ref()
            .ok_or_else(|| error(".NET config has not been preloaded"))
    }

    fn component(&self) -> PathBuf {
        if let Some(path) = self.context.extra.get("decoration-runtime") {
            return PathBuf::from(path);
        }
        if let Some(dir) = &self.context.runtime_dir {
            return dir.join("ShojiWM.Runtime.dll");
        }
        if self.context.dev {
            return PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("dotnet/ShojiWM.Runtime/bin/Release/net10.0/ShojiWM.Runtime.dll");
        }
        PathBuf::from("ShojiWM.Runtime.dll")
    }

    fn stage(&self) -> Result<StagedConfig, RuntimeError> {
        stage_config(
            self.config_path()?,
            self.project().as_deref(),
            &AtomicBool::new(false),
        )
        .map_err(error)
    }

    fn config_path(&self) -> Result<&Path, RuntimeError> {
        self.context
            .config_path
            .as_deref()
            .ok_or_else(|| error("dotnet requires --config <DLL or CSPROJ> or SHOJI_CONFIG"))
    }

    fn project(&self) -> Option<PathBuf> {
        self.context
            .extra
            .get("dotnet-project")
            .map(PathBuf::from)
            .or_else(|| {
                self.context
                    .config_path
                    .as_ref()
                    .filter(|p| is_project(p))
                    .cloned()
            })
    }

    fn load_initial(&mut self, (directory, assembly): StagedConfig) -> Result<(), RuntimeError> {
        let source = self.project().unwrap_or(self.config_path()?.to_owned());
        let mut config_dir = std::path::absolute(source).map_err(|e| error(e.to_string()))?;
        config_dir.pop();
        let evaluator =
            DotNetDecorationEvaluator::for_generation(self.component(), assembly, directory)
                .with_config_dir(config_dir)
                .with_host(self.context.host.clone());
        evaluator.preload()?;
        evaluator.set_display_state(self.displays.clone());
        evaluator.set_keyboard_layout(self.layout.clone());
        evaluator.set_input_state(self.inputs.clone());
        self.evaluator = Some(evaluator);
        Ok(())
    }
}

type StagedConfig = (Arc<GenerationDirectory>, PathBuf);

fn is_project(path: &Path) -> bool {
    path.extension()
        .is_some_and(|ext| ext.eq_ignore_ascii_case("csproj"))
}

fn stage_config(
    config: &Path,
    project: Option<&Path>,
    stop: &AtomicBool,
) -> Result<StagedConfig, String> {
    if let Some(project) = project {
        let directory = GenerationDirectory::create()?;
        source::build_project(project, directory.path(), stop)?;
        let output = if is_project(config) {
            project.with_extension("dll")
        } else {
            config.to_owned()
        };
        let assembly = directory
            .path()
            .join(output.file_name().ok_or("config has no filename")?);
        if !assembly.is_file() {
            return Err(format!(
                "build did not produce {} (match --config filename to AssemblyName)",
                assembly.display()
            ));
        }
        Ok((directory, assembly))
    } else {
        GenerationDirectory::copy_config(config)
    }
}

/// Only owned paths/output cross this worker boundary. It never holds the
/// evaluator lock or calls managed code, so active requests remain usable.
enum Preparation {
    Idle,
    Requested,
    Building,
    Ready(Result<StagedConfig, String>),
}

struct ReloadJob {
    watching: bool,
    stop: Arc<AtomicBool>,
    state: Arc<Mutex<Preparation>>,
    worker: Option<JoinHandle<()>>,
}

impl ReloadJob {
    fn spawn(
        host: RuntimeHost,
        mut watch: Option<Watch>,
        mut prepare: impl FnMut(&AtomicBool) -> Result<StagedConfig, String> + Send + 'static,
    ) -> Result<Self, String> {
        let stop = Arc::new(AtomicBool::new(false));
        let watching = watch.is_some();
        let initial = if watching {
            Preparation::Idle
        } else {
            Preparation::Requested
        };
        let state = Arc::new(Mutex::new(initial));
        let worker_stop = stop.clone();
        let worker_state = state.clone();
        let worker = thread::Builder::new()
            .name("dotnet-reload".into())
            .spawn(move || {
                let mut scan_failed = false;
                while !worker_stop.load(Ordering::Acquire) {
                    let manual = match *worker_state.lock().unwrap() {
                        Preparation::Requested => Some(true),
                        Preparation::Idle | Preparation::Ready(Err(_)) => Some(false),
                        // Never overwrite an assembly awaiting compositor commit.
                        _ => None,
                    };
                    let Some(manual) = manual else {
                        thread::park();
                        continue;
                    };
                    if let Some(watch) = &mut watch {
                        let ready = match watch.poll(manual) {
                            Ok(ready) => {
                                scan_failed = false;
                                ready
                            }
                            Err(error) => {
                                if !scan_failed {
                                    tracing::warn!(%error, "could not scan .NET configuration");
                                }
                                scan_failed = true;
                                manual
                            }
                        };
                        if !ready {
                            thread::park_timeout(std::time::Duration::from_millis(250));
                            continue;
                        }
                    }
                    if worker_stop.load(Ordering::Acquire) {
                        break;
                    }
                    *worker_state.lock().unwrap() = Preparation::Building;
                    let prepared = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                        prepare(&worker_stop)
                    }))
                    .unwrap_or_else(|_| Err(".NET reload worker panicked".into()));
                    let notification = prepared.as_ref().map(|_| ()).map_err(Clone::clone);
                    let mut state = worker_state.lock().unwrap();
                    if !worker_stop.load(Ordering::Acquire) {
                        *state = Preparation::Ready(prepared);
                        host.send(HostMessage::ReloadReady(notification));
                    }
                    if watch.is_none() {
                        break;
                    }
                }
            })
            .map_err(|e| format!("could not start reload worker: {e}"))?;
        Ok(Self {
            watching,
            stop,
            state,
            worker: Some(worker),
        })
    }

    fn wake(&self) {
        if let Some(worker) = &self.worker {
            worker.thread().unpark();
        }
    }
}

impl Drop for ReloadJob {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        self.wake();
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
        // Result drops here, releasing unpublished staging directories.
    }
}

impl ConfigRuntime for DotNetRuntime {
    fn preload(&mut self) -> Result<(), RuntimeError> {
        self.ensure_running()?;
        if self.evaluator.is_some() {
            return Ok(());
        }
        // RuntimeBoot normally supplies the default. Direct launcher users
        // also get it, without probing the filesystem at construction time.
        if self.context.config_path.is_none() {
            self.context.config_path = self
                .project()
                .or_else(|| DotNetLauncher.default_config_path(self.context.dev));
        }
        let config = self.config_path()?.to_owned();
        let project = self.project();
        let watch = if self.context.dev && self.preparation.is_none() {
            match Watch::new(&config, project.as_deref()) {
                Ok(watch) => Some(watch),
                Err(error) => {
                    tracing::warn!(%error, "could not start .NET config watch");
                    None
                }
            }
        } else {
            None
        };
        let initial = self.stage().and_then(|staged| self.load_initial(staged));
        // Watch even after an initial compiler error, so saving a fix recovers.
        if let Some(watch) = watch {
            match ReloadJob::spawn(self.context.host.clone(), Some(watch), move |stop| {
                stage_config(&config, project.as_deref(), stop)
            }) {
                Ok(job) => self.preparation = Some(job),
                Err(error) => tracing::warn!(%error, "could not start .NET config watch"),
            }
        }
        initial
    }

    fn enable(&mut self) -> Result<(), RuntimeError> {
        if !self.enabled {
            self.evaluator()?.lifecycle_enable("initial")?;
            self.enabled = true;
            self.devices_dirty = false;
        }
        self.ensure_running()
    }

    fn prepare_reload(&mut self) -> Result<ReloadPreparation, RuntimeError> {
        self.ensure_running()?;
        if let Some(job) = &self.preparation {
            let mut state = job.state.lock().unwrap();
            if !matches!(*state, Preparation::Idle | Preparation::Ready(Err(_))) {
                return Ok(ReloadPreparation::Pending);
            }
            if self.context.dev && job.watching {
                *state = Preparation::Requested;
                job.wake();
                return Ok(ReloadPreparation::Pending);
            }
        }
        self.preparation.take();
        let config = self.config_path()?.to_owned();
        let project = self.project();
        self.preparation = Some(
            ReloadJob::spawn(self.context.host.clone(), None, move |stop| {
                stage_config(&config, project.as_deref(), stop)
            })
            .map_err(error)?,
        );
        Ok(ReloadPreparation::Pending)
    }

    fn reload(&mut self) -> Result<(), RuntimeError> {
        self.ensure_running()?;
        let job = self
            .preparation
            .as_ref()
            .ok_or_else(|| error("reload requires prepare_reload first"))?;
        let prepared = {
            let mut state = job.state.lock().unwrap();
            if !matches!(*state, Preparation::Ready(_)) {
                return Err(error(".NET reload preparation is still running"));
            }
            let Preparation::Ready(prepared) = std::mem::replace(&mut *state, Preparation::Idle)
            else {
                unreachable!()
            };
            prepared
        };
        if job.watching {
            job.wake();
        } else {
            self.preparation.take();
        }
        let (directory, assembly) = prepared.map_err(error)?;
        // Recovery uses the prepared output too; never compile again at commit.
        if self.evaluator.is_none() {
            self.load_initial((directory, assembly))?;
            return self.enable();
        }
        // Drain the in-flight callback before switching managed generations.
        // On abort, the next event lazily starts a worker for the old session.
        self.pointer = PointerWorker::default();
        let current = self.evaluator()?;
        if !current.has_active_host() {
            return Err(error(".NET host is unavailable; restart required"));
        }
        let next = current.prepare_assembly(assembly, directory)?;
        for snapshot in current.window_snapshots()? {
            // Same public wire conversion and structural validation as startup.
            // Dropping next on error aborts candidate and retains active handlers.
            next.validate_candidate(&snapshot)?;
        }
        next.activate_prepared()?;
        self.evaluator = Some(next);
        self.devices_dirty = false;
        self.device_actions.clear();
        self.close_deadlines.clear();
        self.enabled = true;
        // The compositor invalidates its caches after this returns success.
        Ok(())
    }

    fn request(
        &mut self,
        now_ms: f64,
        request: RuntimeRequest<'_>,
    ) -> Result<RuntimeReply, RuntimeError> {
        self.ensure_running()?;
        let now = now_ms as u64;
        if self.enabled {
            let actions = self
                .evaluator()?
                .begin_turn(now_ms, matches!(request, RuntimeRequest::SchedulerTick))?;
            self.device_actions.extend(actions);
        }
        // As with the TS runtime, post() only records the latest snapshots.
        // Flush them before dispatch, including on an otherwise idle scheduler tick.
        if self.enabled && self.devices_dirty {
            self.devices_dirty = false;
            let actions = self.evaluator()?.sync_devices(now)?;
            self.device_actions.extend(actions);
        }
        let preview = matches!(
            request,
            RuntimeRequest::Decoration(DecorationRequest::Evaluate { preview: true, .. })
        );
        let mut reply = match request {
            RuntimeRequest::Decoration(DecorationRequest::Evaluate { window, preview }) => {
                let evaluator = self.evaluator()?;
                let result = if preview {
                    evaluator.evaluate_window_preview(window, now)?
                } else {
                    evaluator.evaluate_window(window, now)?
                };
                RuntimeReply::Evaluation(Box::new(result))
            }
            RuntimeRequest::Decoration(DecorationRequest::EvaluateCached {
                window_id,
                window,
                force_full,
            }) => RuntimeReply::CachedEvaluation(Box::new(
                self.evaluator()?
                    .evaluate_cached_window(window_id, window, now, force_full)?,
            )),
            RuntimeRequest::Decoration(DecorationRequest::Policy { window, context }) => {
                RuntimeReply::DecorationPolicy(
                    self.evaluator()?
                        .window_decoration_policy(window, context)?,
                )
            }
            RuntimeRequest::Decoration(DecorationRequest::InvokeHandler {
                window_id,
                handler_id,
            }) => RuntimeReply::Handler(Box::new(
                self.evaluator()?
                    .invoke_handler(window_id, handler_id, now)?,
            )),
            RuntimeRequest::Decoration(DecorationRequest::StartClose { window_id }) => {
                let result = self.evaluator()?.start_close(window_id, now)?;
                if let Some(duration) = result.close_animation_duration_ms.filter(|ms| *ms > 0) {
                    self.close_deadlines
                        .entry(window_id.into())
                        .or_insert(Some(now.saturating_add(duration)));
                }
                RuntimeReply::Handler(Box::new(result))
            }
            RuntimeRequest::Decoration(DecorationRequest::Closed { window_id }) => {
                self.close_deadlines.remove(window_id);
                self.evaluator()?.window_closed(window_id)?;
                RuntimeReply::Done
            }
            // Keep dispatch exhaustive so new upstream requests require an explicit decision.
            RuntimeRequest::Effect(_) | RuntimeRequest::SchedulerTick if !self.enabled => {
                RuntimeReply::Unhandled
            }
            RuntimeRequest::Effect(shojiwm_lib::runtime_api::EffectRequest::Background) => {
                RuntimeReply::BackgroundEffect(self.evaluator()?.background_effect()?)
            }
            RuntimeRequest::Effect(shojiwm_lib::runtime_api::EffectRequest::Layers {
                output_name,
                layers,
            }) => RuntimeReply::LayerEffects(self.evaluator()?.evaluate_layer_effects(
                output_name,
                layers,
                now,
            )?),
            RuntimeRequest::Effect(shojiwm_lib::runtime_api::EffectRequest::Popups {
                output_name,
                popups,
            }) => RuntimeReply::PopupEffects(self.evaluator()?.evaluate_popup_effects(
                output_name,
                popups,
                now,
            )?),
            RuntimeRequest::Window(event) => self.evaluator()?.window_request(event)?,
            RuntimeRequest::Workspace(WorkspaceRequest::Activate(event)) => {
                RuntimeReply::Handler(Box::new(self.evaluator()?.workspace_activate(event)?))
            }
            RuntimeRequest::Input(InputRequest::PointerMove(event)) => RuntimeReply::PointerHook(
                self.evaluator()?.pointer_hook(Hook::Move(event.clone()))?,
            ),
            RuntimeRequest::Input(InputRequest::GestureSwipe(event)) => RuntimeReply::PointerHook(
                self.evaluator()?.pointer_hook(Hook::Swipe(event.clone()))?,
            ),
            RuntimeRequest::Input(InputRequest::KeyBinding { binding_id }) => {
                RuntimeReply::KeyBinding(self.evaluator()?.invoke_key_binding(binding_id)?)
            }
            RuntimeRequest::SchedulerTick => {
                let mut tick = self.evaluator()?.tick()?;
                for (id, deadline) in &mut self.close_deadlines {
                    if deadline.is_some_and(|at| at <= now) {
                        // Keep a tombstone until Closed so a duplicate StartClose
                        // cannot restart a completed timer.
                        *deadline = None;
                        tick.dirty = true;
                        tick.dirty_window_ids.push(id.clone());
                        tick.actions.push(shojiwm_lib::ssd::RuntimeWindowAction {
                            window_id: id.clone(),
                            action: shojiwm_lib::ssd::WaylandWindowAction::FinalizeClose,
                            animation: None,
                            channel: None,
                        });
                    }
                }
                RuntimeReply::SchedulerTick(tick)
            }
        };
        if !self.device_actions.is_empty() && !preview {
            let target = match &mut reply {
                RuntimeReply::Evaluation(result) => Some(&mut result.actions),
                RuntimeReply::CachedEvaluation(result) => Some(&mut result.actions),
                RuntimeReply::Handler(result) => Some(&mut result.actions),
                RuntimeReply::WindowMove(result) => Some(&mut result.actions),
                RuntimeReply::WindowResize(result) => Some(&mut result.actions),
                RuntimeReply::WindowStateRequest(result) => Some(&mut result.actions),
                RuntimeReply::PointerHook(result) => Some(&mut result.actions),
                RuntimeReply::KeyBinding(result) => Some(&mut result.actions),
                RuntimeReply::SchedulerTick(result) => Some(&mut result.actions),
                _ => None,
            };
            if let Some(actions) = target {
                actions.splice(..0, self.device_actions.drain(..));
            }
        }
        if self.enabled {
            self.evaluator()?
                .finish_turn(&mut reply, self.next_close_poll(now))?;
        }
        Ok(reply)
    }

    fn post(&mut self, now_ms: f64, event: RuntimeEvent) {
        if self.stopped {
            return;
        }
        // Owned notifications are fire-and-forget; no managed reply is awaited.
        // Environment snapshots are copied into the next semantic request.
        match event {
            RuntimeEvent::PointerMove(event) if self.enabled => {
                if let Some(evaluator) = &self.evaluator {
                    self.pointer.post(evaluator, now_ms, Hook::Move(event));
                }
            }
            RuntimeEvent::GestureSwipe(event) if self.enabled => {
                if let Some(evaluator) = &self.evaluator {
                    self.pointer.post(evaluator, now_ms, Hook::Swipe(event));
                }
            }
            RuntimeEvent::DisplayState(state) if state != self.displays => {
                self.devices_dirty = true;
                self.displays = state;
                if let Some(evaluator) = &self.evaluator {
                    evaluator.set_display_state(self.displays.clone());
                }
            }
            RuntimeEvent::InputState(state) if state != self.inputs => {
                self.devices_dirty = true;
                self.inputs = state;
                if let Some(evaluator) = &self.evaluator {
                    evaluator.set_input_state(self.inputs.clone());
                }
            }
            RuntimeEvent::KeyboardLayout(layout) if self.layout.as_ref() != Some(&layout) => {
                self.devices_dirty = true;
                self.layout = Some(layout);
                if let Some(evaluator) = &self.evaluator {
                    evaluator.set_keyboard_layout(self.layout.clone());
                }
            }
            // Disabled hooks and unchanged snapshots.
            RuntimeEvent::PointerMove(_)
            | RuntimeEvent::GestureSwipe(_)
            | RuntimeEvent::DisplayState(_)
            | RuntimeEvent::InputState(_)
            | RuntimeEvent::KeyboardLayout(_) => {}
        }
    }

    fn shutdown(&mut self) {
        if self.stopped {
            return;
        }
        self.stopped = true;
        self.pointer = PointerWorker::default();
        self.preparation.take();
        if let Some(evaluator) = self.evaluator.take() {
            evaluator.retire("shutdown");
        }
        self.enabled = false;
        self.displays.clear();
        self.inputs.clear();
        self.layout = None;
        self.device_actions.clear();
        self.close_deadlines.clear();
    }
}

impl Drop for DotNetRuntime {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use shojiwm_lib::runtime_api::{EffectRequest, RuntimeHost, cli::CommonArgs};

    fn context() -> LaunchContext {
        LaunchContext {
            config_path: None,
            runtime_dir: None,
            dev: false,
            extra: Default::default(),
            host: RuntimeHost::detached(),
        }
    }

    #[test]
    fn preparation_is_nonblocking_coalesced_and_commits_only_when_ready() {
        let host = RuntimeHost::detached();
        let mut ctx = context();
        ctx.host = host.clone();
        let mut runtime = DotNetRuntime::new(ctx);
        let (release, wait) = std::sync::mpsc::channel();
        runtime.preparation = Some(
            ReloadJob::spawn(host.clone(), None, move |_| {
                wait.recv().unwrap();
                Err("test failure".into())
            })
            .unwrap(),
        );
        assert!(matches!(
            runtime.prepare_reload().unwrap(),
            ReloadPreparation::Pending
        ));
        assert!(
            runtime
                .reload()
                .unwrap_err()
                .to_string()
                .contains("still running")
        );
        assert!(matches!(
            runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap(),
            RuntimeReply::Unhandled
        ));
        assert!(host.pop().is_none());
        release.send(()).unwrap();
        runtime
            .preparation
            .as_mut()
            .unwrap()
            .worker
            .take()
            .unwrap()
            .join()
            .unwrap();
        assert!(
            matches!(host.pop(), Some(HostMessage::ReloadReady(Err(message))) if message == "test failure")
        );
        assert!(
            runtime
                .reload()
                .unwrap_err()
                .to_string()
                .contains("test failure")
        );
        assert!(runtime.preparation.is_none());
        assert!(host.pop().is_none());
    }

    #[test]
    fn shutdown_cancels_and_joins_preparation_without_publishing() {
        let host = RuntimeHost::detached();
        let mut runtime = DotNetRuntime::new(context());
        let (started, wait) = std::sync::mpsc::channel();
        runtime.preparation = Some(
            ReloadJob::spawn(host.clone(), None, move |stop| {
                let directory = GenerationDirectory::create()?;
                started.send(directory.path().to_owned()).unwrap();
                while !stop.load(Ordering::Acquire) {
                    thread::sleep(std::time::Duration::from_millis(1));
                }
                Ok((directory, "unused.dll".into()))
            })
            .unwrap(),
        );
        let path = wait.recv().unwrap();
        runtime.shutdown();
        assert!(!path.exists());
        assert!(host.pop().is_none());
        assert!(runtime.prepare_reload().is_err());
    }

    #[test]
    fn launcher_is_inert_and_uses_public_cli() {
        let launcher = DotNetLauncher;
        assert_eq!(launcher.name(), "dotnet");
        let example = launcher.default_config_path(true).unwrap();
        assert!(example.ends_with("dotnet/ShojiWM.Example/ShojiWM.Example.csproj"));
        assert!(example.is_file());
        let args = CommonArgs::parse(
            &[
                "--dotnet-project=Config.csproj".into(),
                "--decoration-runtime=Host.dll".into(),
                "--config=Config.dll".into(),
            ],
            launcher.extra_args(),
        );
        let mut ctx = context();
        ctx.extra = args.extra;
        ctx.config_path = args.config_path;
        ctx.runtime_dir = Some("/runtime".into());
        ctx.dev = true;
        let runtime = DotNetRuntime::new(ctx);
        assert_eq!(runtime.component(), PathBuf::from("Host.dll"));
        assert_eq!(runtime.context.config_path, Some("Config.dll".into()));
        assert_eq!(runtime.context.extra["dotnet-project"], "Config.csproj");
        assert!(runtime.context.dev);
        assert!(runtime.evaluator.is_none());
    }

    #[test]
    fn installed_defaults_use_xdg_then_home_and_prefer_project_sources() {
        let dir = GenerationDirectory::create().unwrap();
        let home = dir.path().join("home");
        let xdg = dir.path().join("xdg");
        let config = xdg.join("shojiwm/dotnet");
        std::fs::create_dir_all(&config).unwrap();
        let dll = config.join("Config.dll");
        std::fs::write(&dll, []).unwrap();
        assert_eq!(
            installed_config(Some(xdg.clone()), Some(home.clone())),
            Some(dll)
        );
        let project = config.join("Config.csproj");
        std::fs::write(&project, []).unwrap();
        assert_eq!(
            installed_config(Some(xdg), Some(home.clone())),
            Some(project.clone())
        );
        assert_eq!(
            installed_config(Some("relative".into()), Some(home.clone())),
            Some(home.join(".config/shojiwm/dotnet/Config.dll"))
        );
        assert_eq!(installed_config(None, None), None);
        let mut ctx = context();
        ctx.config_path = Some(project.clone());
        assert_eq!(DotNetRuntime::new(ctx).project(), Some(project));
    }

    #[test]
    fn missing_config_errors_fallback_and_shutdown_are_safe() {
        let dir = GenerationDirectory::create().unwrap();
        let mut ctx = context();
        ctx.config_path = Some(dir.path().join("missing.dll"));
        let mut runtime = DotNetRuntime::new(ctx);
        assert!(runtime.enable().is_err());
        assert!(runtime.preload().is_err());
        assert!(matches!(
            runtime
                .request(0.0, RuntimeRequest::Effect(EffectRequest::Background))
                .unwrap(),
            RuntimeReply::Unhandled
        ));
        assert!(matches!(
            runtime.request(0.0, RuntimeRequest::SchedulerTick).unwrap(),
            RuntimeReply::Unhandled
        ));
        runtime.shutdown();
        runtime.shutdown();
        assert!(runtime.preload().is_err());
        assert!(runtime.reload().is_err());
        assert!(runtime.request(0.0, RuntimeRequest::SchedulerTick).is_err());
    }

    #[test]
    fn runtime_dir_and_dev_paths_are_resolved_from_context() {
        let mut ctx = context();
        ctx.runtime_dir = Some("/runtime".into());
        let runtime = DotNetRuntime::new(ctx);
        assert_eq!(
            runtime.component(),
            PathBuf::from("/runtime/ShojiWM.Runtime.dll")
        );
        let mut ctx = context();
        ctx.dev = true;
        assert!(
            DotNetRuntime::new(ctx)
                .component()
                .ends_with("dotnet/ShojiWM.Runtime/bin/Release/net10.0/ShojiWM.Runtime.dll")
        );
    }
}
