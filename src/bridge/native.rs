#[path = "outputs.rs"]
pub mod outputs;
#[path = "processes.rs"]
pub mod processes;
use super::{arena::*, native_generated::*};
use shojiwm_lib::{
    activation_environment::RuntimeEnvUpdates, runtime_process::RuntimeProcessConfigUpdate,
};
use shojiwm_lib::{
    runtime_api::RuntimeConfigDelta,
    runtime_debug::RuntimeDebugConfigUpdate,
    runtime_input::RuntimeInputDeviceSnapshot,
    ssd::{RuntimeWindowAction, WaylandOutputSnapshot, WaylandWindowSnapshot, bridge::*},
};
use std::collections::BTreeMap;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct AbiWaylandOutputEntry {
    pub key: ArenaString,
    pub value: AbiWaylandOutputSnapshot,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct AbiRuntimeInputEntry {
    pub key: ArenaString,
    pub value: AbiRuntimeInputDeviceSnapshot,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmEvaluationContext {
    pub now_ms: u64,
    pub displays: Slice<AbiWaylandOutputEntry>,
    pub inputs: Slice<AbiRuntimeInputEntry>,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmEvaluateInput {
    pub snapshot: *const AbiWaylandWindowSnapshot,
    pub window_id: *const ArenaString,
    pub context: SwmEvaluationContext,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmEvaluatePreviewInput {
    pub snapshot: *const AbiWaylandWindowSnapshot,
    pub window_id: *const ArenaString,
    pub context: SwmEvaluationContext,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmEvaluateCandidatePreviewInput {
    pub snapshot: *const AbiWaylandWindowSnapshot,
    pub window_id: *const ArenaString,
    pub context: SwmEvaluationContext,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmEvaluateCachedInput {
    pub snapshot: *const AbiWaylandWindowSnapshot,
    pub window_id: ArenaString,
    pub context: SwmEvaluationContext,
    pub tree_id: u64,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmDeviceStateInput {
    pub context: SwmEvaluationContext,
    pub layout: *const AbiKeyboardLayoutSnapshot,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmPointerMoveInput {
    pub event: AbiPointerMoveEventSnapshot,
    pub asynchronous: u8,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmGestureSwipeInput {
    pub event: AbiGestureSwipeEventSnapshot,
    pub asynchronous: u8,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmWorkspaceActivateInput {
    pub event: AbiRuntimeWorkspaceActivateRequestSnapshot,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SwmInvokeHandlerInput {
    pub window_id: ArenaString,
    pub handler_id: ArenaString,
    pub context: SwmEvaluationContext,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EvaluateResult {
    pub node: *const AbiWireDecorationNode,
    pub actions: Slice<AbiRuntimeWindowAction>,
    pub updates: *const AbiWireUpdates,
    pub managed_window: *const AbiWireManagedWindow,
    pub window_effects: *const AbiWindowEffects,
    pub tree_id: u64,
    pub base_tree_id: u64,
    pub replacements: Slice<AbiWireDecorationNode>,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct InvokeHandlerResult {
    pub node: *const AbiWireDecorationNode,
    pub actions: Slice<AbiRuntimeWindowAction>,
    pub invoked: u8,
    pub updates: *const AbiWireUpdates,
    pub close_duration_ms: u64,
    pub managed_window: *const AbiWireManagedWindow,
    pub window_effects: *const AbiWindowEffects,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct ConfigurationResult {
    pub entries: Slice<AbiWireProcessEntry>,
    pub updates: *const AbiWireUpdates,
    pub background_effect: *const AbiCompiledEffect,
    pub key_bindings: AbiRuntimeKeyBindingConfigUpdate,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct KeyInvocationResult {
    pub actions: Slice<AbiRuntimeWindowAction>,
    pub invoked: u8,
    pub updates: *const AbiWireUpdates,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EnableResult {
    pub actions: Slice<AbiRuntimeWindowAction>,
    pub debug_config: *const AbiRuntimeDebugConfigUpdate,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct CommitResult {
    pub debug_config: *const AbiRuntimeDebugConfigUpdate,
}

// A shared ownership/status header parametrized by the actual payload type.
// It is never an operation union, and its payload type is fixed by each export.
#[repr(C)]
pub struct NativeResult<T> {
    pub status: i32,
    pub arena: ResultArena,
    pub value: *const T,
    pub error: *const ArenaString,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct DecorationPolicyResult {
    pub decision: AbiWindowDecorationDecisionSnapshot,
}
pub type SwmDecorationPolicyResult = NativeResult<DecorationPolicyResult>;
pub type SwmEvaluateResult = NativeResult<EvaluateResult>;
pub type SwmInvokeHandlerResult = NativeResult<InvokeHandlerResult>;
pub type SwmReadConfigurationResult = NativeResult<ConfigurationResult>;
pub type SwmInvokeKeyBindingResult = NativeResult<KeyInvocationResult>;
pub type SwmLifecycleEnableResult = NativeResult<EnableResult>;
pub type SwmCommitAssemblyResult = NativeResult<CommitResult>;
#[repr(C)]
pub struct SwmStatusResult {
    pub status: i32,
    pub arena: ResultArena,
    pub error: *const ArenaString,
}
pub type ArenaFree = extern "system" fn(ResultArena);
pub struct OwnedManagedArena {
    arena: ResultArena,
    free: ArenaFree,
}
impl Drop for OwnedManagedArena {
    fn drop(&mut self) {
        (self.free)(self.arena);
    }
}

#[derive(Debug)]
pub enum BridgeError {
    Semantic(String),
    Host(String),
}
impl From<String> for BridgeError {
    fn from(value: String) -> Self {
        Self::Host(value)
    }
}
impl std::fmt::Display for BridgeError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Semantic(s) | Self::Host(s) => s.fmt(f),
        }
    }
}
#[derive(Debug)]
pub struct EvaluationResponse {
    pub node: Option<WireDecorationNode>,
    pub actions: Vec<RuntimeWindowAction>,
    pub managed_window: Option<shojiwm_lib::ssd::ManagedWindowState>,
    pub window_effects: Option<WireWindowEffectConfig>,
    pub updates: Option<Box<ConfigUpdates>>,
    pub tree_id: u64,
    pub base_tree_id: u64,
    pub replacements: Vec<WireDecorationNode>,
}
#[derive(Debug)]
pub struct HandlerResponse {
    pub close_duration_ms: u64,
    pub node: Option<WireDecorationNode>,
    pub actions: Vec<RuntimeWindowAction>,
    pub invoked: bool,
    pub managed_window: Option<shojiwm_lib::ssd::ManagedWindowState>,
    pub window_effects: Option<WireWindowEffectConfig>,
    pub updates: Option<Box<ConfigUpdates>>,
}
#[derive(Debug)]
pub struct EnableResponse {
    pub actions: Vec<RuntimeWindowAction>,
    pub debug_config: Option<RuntimeDebugConfigUpdate>,
}
#[derive(Debug)]
pub struct CommitResponse {
    pub debug_config: Option<RuntimeDebugConfigUpdate>,
}

fn status(
    status: i32,
    arena: ResultArena,
    error: *const ArenaString,
) -> Result<Reader, BridgeError> {
    // Diagnostics may be unavailable when even the failure arena cannot be built.
    // Preserve the call's failure category; never infer an exception type here.
    if status != 0 && arena.ptr.is_null() && arena.length == 0 && error.is_null() {
        return failure(status, "managed exception (diagnostic unavailable)".into());
    }
    let mut r = unsafe { Reader::new(arena)? };
    if status == 0 {
        if !error.is_null() {
            return Err(BridgeError::Host("success contains an error".into()));
        }
        return Ok(r);
    }
    let message = r.read(error).and_then(|s| r.string(s))?;
    failure(status, message)
}
fn failure(status: i32, message: String) -> Result<Reader, BridgeError> {
    match status {
        1 => Err(BridgeError::Semantic(message)),
        2 | 4 => Err(BridgeError::Host(format!(
            "managed host/ABI failure ({status}): {message}"
        ))),
        _ => Err(BridgeError::Host(format!(
            "unknown native result status {status}"
        ))),
    }
}
pub struct WireDeviceSetting {
    pub key: String,
    pub value: Option<shojiwm_lib::runtime_input::RuntimeInputDeviceConfig>,
}
pub struct WireInputSettings {
    pub global: Option<shojiwm_lib::runtime_input::RuntimeInputDeviceConfig>,
    pub devices: Vec<WireDeviceSetting>,
}
#[derive(Debug)]
pub struct WirePoll {
    pub id: u64,
    pub interval_ms: f64,
}
pub struct SchedulerTickSnapshot {
    pub frame_only: bool,
    pub now_ms: f64,
    pub due: Vec<u64>,
}
#[repr(C)]
pub struct SwmSchedulerTickInput {
    tick: AbiSchedulerTickSnapshot,
}
impl SchedulerTickSnapshot {
    pub fn borrowed(&self) -> Result<(Writer, SwmSchedulerTickInput), String> {
        borrowed(|w| {
            Ok(SwmSchedulerTickInput {
                tick: encode_SchedulerTickSnapshot(self, w)?,
            })
        })
    }
}

#[derive(Debug)]
pub struct WireWindowScope {
    pub window_id: String,
    pub node_ids: Vec<String>,
}

pub struct WireUpdates {
    pub animating: bool,
    pub debug: Option<RuntimeDebugConfigUpdate>,
    pub key_bindings: Option<shojiwm_lib::runtime_key_binding::RuntimeKeyBindingConfigUpdate>,
    pub runtime_dirty: bool,
    pub dirty_window_ids: Vec<String>,
    pub window_scopes: Vec<WireWindowScope>,
    pub dirty_layer_ids: Vec<String>,
    pub polls: Vec<WirePoll>,
    pub events: Option<shojiwm_lib::ssd::RuntimeEventConfigUpdate>,
    pub pointer: Option<shojiwm_lib::runtime_pointer::RuntimePointerConfigUpdate>,
    pub cursor: Option<shojiwm_lib::cursor::RuntimeCursorConfigUpdate>,
    pub displays: Option<Vec<outputs::WireOutputSetting>>,
    pub input: Option<WireInputSettings>,
    pub workspace: Option<shojiwm_lib::runtime_workspace::RuntimeWorkspaceConfigUpdate>,
    pub process_entries: Option<Vec<processes::WireProcessEntry>>,
    pub processes: Vec<processes::WireProcessLaunch>,
    pub env: Option<RuntimeEnvUpdates>,
}

#[derive(Debug, Default)]
pub struct ConfigUpdates {
    pub animating: bool,
    pub runtime_dirty: bool,
    pub dirty_window_ids: Vec<String>,
    pub window_scopes: Vec<WireWindowScope>,
    pub dirty_layer_ids: Vec<String>,
    pub polls: Vec<WirePoll>,
    pub cursor: Option<shojiwm_lib::cursor::RuntimeCursorConfigUpdate>,
    pub delta: RuntimeConfigDelta,
    pub env: Option<RuntimeEnvUpdates>,
}

impl ConfigUpdates {
    fn read(r: &mut Reader, ptr: *const AbiWireUpdates) -> Result<Option<Box<Self>>, String> {
        let Some(updates) = r.optional(ptr, decode_WireUpdates, 0)? else {
            return Ok(None);
        };
        Ok(Some(Box::new(Self {
            animating: updates.animating,
            runtime_dirty: updates.runtime_dirty,
            dirty_window_ids: updates.dirty_window_ids,
            window_scopes: updates.window_scopes,
            dirty_layer_ids: updates.dirty_layer_ids,
            polls: updates.polls,
            env: updates.env,
            cursor: updates.cursor,
            delta: RuntimeConfigDelta {
                debug_config: updates.debug,
                key_binding_config: updates.key_bindings,
                event_config: updates.events,
                pointer_config: updates.pointer,
                display_config: updates.displays.map(outputs::display_config).transpose()?,
                workspace_config: updates.workspace,
                input_config: updates.input.map(|input| {
                    shojiwm_lib::runtime_input::RuntimeInputConfigUpdate {
                        config: shojiwm_lib::runtime_input::RuntimeInputConfig {
                            global: input.global,
                            device: input
                                .devices
                                .into_iter()
                                .map(|entry| (entry.key, entry.value))
                                .collect(),
                        },
                    }
                }),
                process_config: updates
                    .process_entries
                    .map(|entries| {
                        entries
                            .into_iter()
                            .map(processes::WireProcessEntry::entry)
                            .collect::<Result<Vec<_>, _>>()
                            .map(|entries| RuntimeProcessConfigUpdate { entries })
                    })
                    .transpose()?,
                process_actions: updates
                    .processes
                    .into_iter()
                    .map(|p| p.action())
                    .collect::<Result<_, _>>()?,
                ..Default::default()
            },
        })))
    }
}

pub trait DecodePayload: Copy {
    type Owned;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String>;
}
// WireStyle uses a JSON scalar upstream. Keep the ABI typed and only
// construct that scalar after validating the two possible representations.
pub struct FontWeight {
    pub number: Option<i32>,
    pub keyword: Option<String>,
}

impl TryFrom<FontWeight> for serde_json::Value {
    type Error = String;

    fn try_from(value: FontWeight) -> Result<Self, String> {
        match (value.number, value.keyword) {
            (Some(number), None) if u16::try_from(number).is_ok() => Ok(number.into()),
            (None, Some(name))
                if matches!(name.as_str(), "normal" | "medium" | "semibold" | "bold") =>
            {
                Ok(name.into())
            }
            _ => Err("invalid FontWeight".into()),
        }
    }
}

pub struct AnimationEasing {
    pub is_bezier: bool,
    pub x1: f64,
    pub y1: f64,
    pub x2: f64,
    pub y2: f64,
}

impl From<AnimationEasing> for shojiwm_lib::ssd::ManagedWindowAnimationEasingSnapshot {
    fn from(v: AnimationEasing) -> Self {
        if v.is_bezier {
            Self::CubicBezier {
                x1: v.x1,
                y1: v.y1,
                x2: v.x2,
                y2: v.y2,
            }
        } else {
            Self::Linear
        }
    }
}

pub struct WireManagedWindow {
    pub managed: bool,
    pub rect: Option<shojiwm_lib::ssd::ManagedWindowRectSnapshot>,
    pub workspace_name: Option<String>,
    pub workspace_number: Option<f64>,
    pub visible_outputs: Option<Vec<String>>,
    pub visible: bool,
    pub idle: bool,
    pub interactive: bool,
    pub force_rect_size: bool,
    pub tiled: bool,
    pub allow_tearing: Option<bool>,
    pub z_index: Option<i32>,
    pub transform: shojiwm_lib::ssd::WindowTransform,
    pub opaque_region: Option<shojiwm_lib::ssd::OpaqueRegionPolicy>,
}

impl From<WireManagedWindow> for shojiwm_lib::ssd::ManagedWindowState {
    fn from(v: WireManagedWindow) -> Self {
        Self {
            managed: v.managed,
            rect: v.rect,
            workspace: v.workspace_name.map(Into::into).or_else(|| {
                v.workspace_number.map(|n| {
                    if n.fract() == 0.0 && n.abs() < (1u64 << 53) as f64 {
                        (n as i64).into()
                    } else {
                        n.into()
                    }
                })
            }),
            visible_outputs: v.visible_outputs,
            visible: v.visible,
            idle: v.idle,
            interactive: v.interactive,
            force_rect_size: v.force_rect_size,
            tiled: v.tiled,
            allow_tearing: v.allow_tearing,
            z_index: v.z_index,
            transform: v.transform,
            surface_policy: v
                .opaque_region
                .map(|opaque_region| shojiwm_lib::ssd::SurfacePolicy { opaque_region }),
        }
    }
}

impl DecodePayload for EvaluateResult {
    type Owned = EvaluationResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        if self.node.is_null() && self.tree_id == 0 {
            return Err("missing composition tree without a cache ID".into());
        }
        if self.base_tree_id != 0 {
            if !self.node.is_null() || self.tree_id <= self.base_tree_id {
                return Err("invalid composition delta header".into());
            }
        } else if self.replacements.length != 0 {
            return Err("composition replacements without a base tree".into());
        }
        Ok(EvaluationResponse {
            tree_id: self.tree_id,
            base_tree_id: self.base_tree_id,
            replacements: r.array(self.replacements, decode_WireDecorationNode, 0)?,
            node: r.optional(self.node, decode_WireDecorationNode, 0)?,
            actions: r.array(self.actions, decode_RuntimeWindowAction, 0)?,
            window_effects: r.optional(self.window_effects, decode_WindowEffects, 0)?,
            managed_window: r
                .optional(self.managed_window, decode_WireManagedWindow, 0)?
                .map(Into::into),
            updates: ConfigUpdates::read(r, self.updates)?,
        })
    }
}
impl DecodePayload for InvokeHandlerResult {
    type Owned = HandlerResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        Ok(HandlerResponse {
            close_duration_ms: self.close_duration_ms,
            node: r.optional(self.node, decode_WireDecorationNode, 0)?,
            actions: r.array(self.actions, decode_RuntimeWindowAction, 0)?,
            window_effects: r.optional(self.window_effects, decode_WindowEffects, 0)?,
            managed_window: r
                .optional(self.managed_window, decode_WireManagedWindow, 0)?
                .map(Into::into),
            updates: ConfigUpdates::read(r, self.updates)?,
            invoked: decode_bool(self.invoked)?,
        })
    }
}
pub struct ConfigurationResponse {
    pub updates: Box<ConfigUpdates>,
    pub background: Option<WireCompiledEffect>,
}
impl DecodePayload for ConfigurationResult {
    type Owned = ConfigurationResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        let entries = r.array(
            self.entries,
            |item, r, depth| decode_WireProcessEntry(item, r, depth)?.entry(),
            0,
        )?;
        let mut updates = ConfigUpdates::read(r, self.updates)?.unwrap_or_default();
        updates.delta.process_config = Some(RuntimeProcessConfigUpdate { entries });
        updates.delta.key_binding_config = Some(decode_RuntimeKeyBindingConfigUpdate(
            self.key_bindings,
            r,
            0,
        )?);
        Ok(ConfigurationResponse {
            updates,
            background: r.optional(self.background_effect, decode_CompiledEffect, 0)?,
        })
    }
}
pub struct KeyResponse {
    pub invocation: shojiwm_lib::ssd::DecorationKeyBindingInvocation,
    pub updates: Option<Box<ConfigUpdates>>,
}
impl DecodePayload for KeyInvocationResult {
    type Owned = KeyResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        Ok(KeyResponse {
            updates: ConfigUpdates::read(r, self.updates)?,
            invocation: shojiwm_lib::ssd::DecorationKeyBindingInvocation {
                actions: r.array(self.actions, decode_RuntimeWindowAction, 0)?,
                invoked: decode_bool(self.invoked)?,
                ..Default::default()
            },
        })
    }
}
impl DecodePayload for EnableResult {
    type Owned = EnableResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        Ok(EnableResponse {
            actions: r.array(self.actions, decode_RuntimeWindowAction, 0)?,
            debug_config: r.optional(self.debug_config, decode_RuntimeDebugConfigUpdate, 0)?,
        })
    }
}
macro_rules! surface_input {
    ($name:ident, $snapshot:ident, $abi:ident, $encode:ident) => {
        #[repr(C)]
        #[derive(Clone, Copy)]
        pub struct $name {
            pub output_name: ArenaString,
            pub snapshots: Slice<$abi>,
        }
        impl $name {
            pub fn borrowed(
                output: &str,
                snapshots: &[shojiwm_lib::ssd::$snapshot],
            ) -> Result<(Writer, Self), String> {
                borrowed(|w| {
                    Ok(Self {
                        output_name: w.string(output)?,
                        snapshots: w.array(snapshots, $encode)?,
                    })
                })
            }
        }
    };
}
surface_input!(
    SwmLayerEffectsInput,
    WaylandLayerSnapshot,
    AbiWaylandLayerSnapshot,
    encode_WaylandLayerSnapshot
);
surface_input!(
    SwmPopupEffectsInput,
    WaylandPopupSnapshot,
    AbiWaylandPopupSnapshot,
    encode_WaylandPopupSnapshot
);

#[repr(C)]
#[derive(Clone, Copy)]
pub struct SurfaceEffectsResult {
    pub assignments: Slice<AbiWireSurfaceEffect>,
    pub updates: *const AbiWireUpdates,
}
pub type SwmSurfaceEffectsResult = NativeResult<SurfaceEffectsResult>;

pub struct WireSurfaceEffect {
    pub id: String,
    pub effects: Option<WireWindowEffectConfig>,
    pub opaque_region: Option<shojiwm_lib::ssd::OpaqueRegionPolicy>,
}
pub struct SurfaceEffectsResponse {
    pub assignments: Vec<WireSurfaceEffect>,
    pub updates: Option<Box<ConfigUpdates>>,
}
impl DecodePayload for SurfaceEffectsResult {
    type Owned = SurfaceEffectsResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        Ok(SurfaceEffectsResponse {
            assignments: r.array(self.assignments, decode_WireSurfaceEffect, 0)?,
            updates: ConfigUpdates::read(r, self.updates)?,
        })
    }
}

impl DecodePayload for DecorationPolicyResult {
    type Owned = shojiwm_lib::ssd::WindowDecorationDecisionSnapshot;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        decode_WindowDecorationDecisionSnapshot(self.decision, r, 0)
    }
}
impl DecodePayload for CommitResult {
    type Owned = CommitResponse;
    fn decode(self, r: &mut Reader) -> Result<Self::Owned, String> {
        Ok(CommitResponse {
            debug_config: r.optional(self.debug_config, decode_RuntimeDebugConfigUpdate, 0)?,
        })
    }
}
impl<T: DecodePayload> NativeResult<T> {
    pub fn decode(self, free: ArenaFree) -> Result<T::Owned, BridgeError> {
        let _owner = OwnedManagedArena {
            arena: self.arena,
            free,
        };
        if self.status != 0 && !self.value.is_null() {
            return Err(BridgeError::Host("failure contains a value".into()));
        }
        let mut r = status(self.status, self.arena, self.error)?;
        let value = r.read(self.value)?;
        value.decode(&mut r).map_err(BridgeError::Host)
    }
}
impl SwmStatusResult {
    pub fn decode(self, free: ArenaFree) -> Result<(), BridgeError> {
        // Only a payload-free success may omit its arena. It owns no allocation,
        // so it must not call the managed free export, even with a NULL argument.
        if self.status == 0 && self.arena.ptr.is_null() && self.arena.length == 0 {
            if !self.error.is_null() {
                return Err(BridgeError::Host("success contains an error".into()));
            }
            return Ok(());
        }
        let _owner = OwnedManagedArena {
            arena: self.arena,
            free,
        };
        status(self.status, self.arena, self.error)?;
        Ok(())
    }
}

#[derive(Debug, Default)]
pub struct EvaluationContext {
    pub now_ms: u64,
    pub displays: BTreeMap<String, WaylandOutputSnapshot>,
    pub inputs: BTreeMap<String, RuntimeInputDeviceSnapshot>,
}
impl EvaluationContext {
    fn encode(&self, w: &mut Writer) -> Result<SwmEvaluationContext, String> {
        let displays: Vec<_> = self.displays.iter().collect();
        let displays = w.array(&displays, |(key, value), w| {
            Ok(AbiWaylandOutputEntry {
                key: w.string(key)?,
                value: encode_WaylandOutputSnapshot(value, w)?,
            })
        })?;
        let inputs: Vec<_> = self.inputs.iter().collect();
        let inputs = w.array(&inputs, |(key, value), w| {
            Ok(AbiRuntimeInputEntry {
                key: w.string(key)?,
                value: encode_RuntimeInputDeviceSnapshot(value, w)?,
            })
        })?;
        Ok(SwmEvaluationContext {
            now_ms: self.now_ms,
            displays,
            inputs,
        })
    }
}
// Two-pass input allocation mechanics. No host calls or operation discriminator.
fn borrowed<T>(
    mut encode: impl FnMut(&mut Writer) -> Result<T, String>,
) -> Result<(Writer, T), String> {
    let mut measure = Writer::measure();
    encode(&mut measure)?;
    let mut writer = Writer::allocate(measure.length().max(8))?;
    let input = encode(&mut writer)?;
    Ok((writer, input))
}
#[derive(Debug)]
pub struct EvaluateRequest {
    pub snapshot: WaylandWindowSnapshot,
    pub window_id: Option<String>,
    pub context: EvaluationContext,
}
impl EvaluateRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmEvaluateInput), String> {
        borrowed(|w| {
            let encoded = encode_WaylandWindowSnapshot(&self.snapshot, w)?;
            Ok(SwmEvaluateInput {
                snapshot: w.put(encoded)?,
                window_id: w.optional(self.window_id.as_ref(), |s, w| w.string(s))?,
                context: self.context.encode(w)?,
            })
        })
    }
}
#[derive(Debug)]
pub struct EvaluatePreviewRequest {
    pub snapshot: WaylandWindowSnapshot,
    pub window_id: Option<String>,
    pub context: EvaluationContext,
}
impl EvaluatePreviewRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmEvaluatePreviewInput), String> {
        borrowed(|w| {
            let encoded = encode_WaylandWindowSnapshot(&self.snapshot, w)?;
            Ok(SwmEvaluatePreviewInput {
                snapshot: w.put(encoded)?,
                window_id: w.optional(self.window_id.as_ref(), |s, w| w.string(s))?,
                context: self.context.encode(w)?,
            })
        })
    }
}
#[derive(Debug)]
pub struct EvaluateCandidatePreviewRequest {
    pub snapshot: WaylandWindowSnapshot,
    pub window_id: Option<String>,
    pub context: EvaluationContext,
}
impl EvaluateCandidatePreviewRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmEvaluateCandidatePreviewInput), String> {
        borrowed(|w| {
            let encoded = encode_WaylandWindowSnapshot(&self.snapshot, w)?;
            Ok(SwmEvaluateCandidatePreviewInput {
                snapshot: w.put(encoded)?,
                window_id: w.optional(self.window_id.as_ref(), |s, w| w.string(s))?,
                context: self.context.encode(w)?,
            })
        })
    }
}
#[derive(Debug)]
pub struct EvaluateCachedRequest {
    pub snapshot: Option<WaylandWindowSnapshot>,
    pub window_id: String,
    pub context: EvaluationContext,
    pub tree_id: u64,
}
impl EvaluateCachedRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmEvaluateCachedInput), String> {
        borrowed(|w| {
            Ok(SwmEvaluateCachedInput {
                tree_id: self.tree_id,
                snapshot: w.optional(self.snapshot.as_ref(), encode_WaylandWindowSnapshot)?,
                window_id: w.string(&self.window_id)?,
                context: self.context.encode(w)?,
            })
        })
    }
}
#[repr(C)]
pub struct SwmLifecycleEnableInput {
    pub reason: ArenaString,
    pub wayland_display: *const ArenaString,
    pub display: *const ArenaString,
}

impl SwmLifecycleEnableInput {
    pub fn borrowed(reason: &str) -> Result<(Writer, Self), String> {
        // The backend assigns these after hostfxr preload. Read them once
        // before measuring and encoding so both passes use the same snapshot.
        let wayland = std::env::var("WAYLAND_DISPLAY").ok();
        let display = std::env::var("DISPLAY").ok();
        borrowed(|w| {
            Ok(Self {
                reason: w.string(reason)?,
                wayland_display: w.optional(wayland.as_ref(), |s, w| w.string(s))?,
                display: w.optional(display.as_ref(), |s, w| w.string(s))?,
            })
        })
    }
}

pub struct DeviceStateRequest {
    pub context: EvaluationContext,
    pub layout: Option<shojiwm_lib::keyboard_layout::KeyboardLayoutSnapshot>,
}
impl DeviceStateRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmDeviceStateInput), String> {
        borrowed(|w| {
            Ok(SwmDeviceStateInput {
                context: self.context.encode(w)?,
                layout: w.optional(self.layout.as_ref(), encode_KeyboardLayoutSnapshot)?,
            })
        })
    }
}

#[repr(C)]
pub struct SwmWindowEventInput<W, E> {
    pub window: W,
    pub event: E,
}

pub struct WindowEventRequest<W, E>(pub W, pub E);

macro_rules! window_event {
    ($name:ident, $window:ty, $wire:ty, $event:ident, $abi:ident, $encode:ident, $convert:expr) => {
        pub type $name = SwmWindowEventInput<$wire, $abi>;
        impl WindowEventRequest<$window, shojiwm_lib::ssd::$event> {
            pub fn borrowed(&self) -> Result<(Writer, $name), String> {
                borrowed(|w| {
                    Ok(SwmWindowEventInput {
                        window: $convert(&self.0, w)?,
                        event: $encode(&self.1, w)?,
                    })
                })
            }
        }
    };
}

fn event_window(
    snapshot: &WaylandWindowSnapshot,
    w: &mut Writer,
) -> Result<*const AbiWaylandWindowSnapshot, String> {
    let value = encode_WaylandWindowSnapshot(snapshot, w)?;
    w.put(value)
}

window_event!(
    SwmDecorationPolicyInput,
    WaylandWindowSnapshot,
    *const AbiWaylandWindowSnapshot,
    WindowDecorationPolicyContextSnapshot,
    AbiWindowDecorationPolicyContextSnapshot,
    encode_WindowDecorationPolicyContextSnapshot,
    event_window
);
window_event!(
    SwmWindowMoveInput,
    String,
    ArenaString,
    WindowMoveEventSnapshot,
    AbiWindowMoveEventSnapshot,
    encode_WindowMoveEventSnapshot,
    |id: &String, w: &mut Writer| w.string(id)
);
window_event!(
    SwmWindowResizeInput,
    String,
    ArenaString,
    WindowResizeEventSnapshot,
    AbiWindowResizeEventSnapshot,
    encode_WindowResizeEventSnapshot,
    |id: &String, w: &mut Writer| w.string(id)
);
window_event!(
    SwmWindowMaximizeInput,
    WaylandWindowSnapshot,
    *const AbiWaylandWindowSnapshot,
    WindowMaximizeRequestEventSnapshot,
    AbiWindowMaximizeRequestEventSnapshot,
    encode_WindowMaximizeRequestEventSnapshot,
    event_window
);
window_event!(
    SwmWindowMinimizeInput,
    WaylandWindowSnapshot,
    *const AbiWaylandWindowSnapshot,
    WindowMinimizeRequestEventSnapshot,
    AbiWindowMinimizeRequestEventSnapshot,
    encode_WindowMinimizeRequestEventSnapshot,
    event_window
);
window_event!(
    SwmWindowFullscreenInput,
    WaylandWindowSnapshot,
    *const AbiWaylandWindowSnapshot,
    WindowFullscreenRequestEventSnapshot,
    AbiWindowFullscreenRequestEventSnapshot,
    encode_WindowFullscreenRequestEventSnapshot,
    event_window
);
window_event!(
    SwmWindowActivateInput,
    WaylandWindowSnapshot,
    *const AbiWaylandWindowSnapshot,
    WindowActivateRequestEventSnapshot,
    AbiWindowActivateRequestEventSnapshot,
    encode_WindowActivateRequestEventSnapshot,
    event_window
);

pub struct PointerTarget {
    pub window_id: Option<String>,
    pub layer_id: Option<String>,
}
pub struct PointerMoveEventSnapshot {
    pub position: shojiwm_lib::ssd::PointerMovePointSnapshot,
    pub delta: shojiwm_lib::ssd::PointerMovePointSnapshot,
    pub target: PointerTarget,
    pub output_name: Option<String>,
    pub modifiers: shojiwm_lib::ssd::PointerModifierStateSnapshot,
    pub timestamp: u64,
}
impl From<shojiwm_lib::ssd::PointerMoveEventSnapshot> for PointerMoveEventSnapshot {
    fn from(event: shojiwm_lib::ssd::PointerMoveEventSnapshot) -> Self {
        use shojiwm_lib::ssd::PointerHitTargetSnapshot::*;
        let (window_id, layer_id) = match event.target {
            Window { window_id } => (Some(window_id), Option::None),
            Layer { layer_id } => (Option::None, Some(layer_id)),
            None => (Option::None, Option::None),
        };
        Self {
            position: event.position,
            delta: event.delta,
            target: PointerTarget {
                window_id,
                layer_id,
            },
            output_name: event.output_name,
            modifiers: event.modifiers,
            timestamp: event.timestamp,
        }
    }
}

pub struct PointerMoveRequest(pub PointerMoveEventSnapshot, pub bool);
impl PointerMoveRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmPointerMoveInput), String> {
        borrowed(|w| {
            Ok(SwmPointerMoveInput {
                event: encode_PointerMoveEventSnapshot(&self.0, w)?,
                asynchronous: self.1.into(),
            })
        })
    }
}

pub struct GestureSwipeRequest(pub shojiwm_lib::ssd::GestureSwipeEventSnapshot, pub bool);
impl GestureSwipeRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmGestureSwipeInput), String> {
        borrowed(|w| {
            Ok(SwmGestureSwipeInput {
                event: encode_GestureSwipeEventSnapshot(&self.0, w)?,
                asynchronous: self.1.into(),
            })
        })
    }
}

pub struct WorkspaceActivateRequest(
    pub shojiwm_lib::runtime_workspace::RuntimeWorkspaceActivateRequestSnapshot,
);
impl WorkspaceActivateRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmWorkspaceActivateInput), String> {
        borrowed(|w| {
            Ok(SwmWorkspaceActivateInput {
                event: encode_RuntimeWorkspaceActivateRequestSnapshot(&self.0, w)?,
            })
        })
    }
}

#[derive(Debug)]
pub struct InvokeHandlerRequest {
    pub window_id: String,
    pub handler_id: String,
    pub context: EvaluationContext,
}
impl InvokeHandlerRequest {
    pub fn borrowed(&self) -> Result<(Writer, SwmInvokeHandlerInput), String> {
        borrowed(|w| {
            Ok(SwmInvokeHandlerInput {
                window_id: w.string(&self.window_id)?,
                handler_id: w.string(&self.handler_id)?,
                context: self.context.encode(w)?,
            })
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        mem::{align_of, offset_of, size_of},
        sync::atomic::{AtomicUsize, Ordering},
    };

    #[test]
    fn empty_ack_needs_no_free_and_does_not_relax_payload_validation() {
        static FREES: AtomicUsize = AtomicUsize::new(0);
        extern "system" fn free(_: ResultArena) {
            FREES.fetch_add(1, Ordering::SeqCst);
        }
        let empty = ResultArena {
            ptr: std::ptr::null(),
            length: 0,
        };
        for _ in 0..1000 {
            SwmStatusResult {
                status: 0,
                arena: empty,
                error: std::ptr::null(),
            }
            .decode(free)
            .unwrap();
        }
        assert_eq!(FREES.load(Ordering::SeqCst), 0);
        assert!(
            SwmStatusResult {
                status: 0,
                arena: empty,
                error: std::ptr::dangling(),
            }
            .decode(free)
            .is_err()
        );
        assert_eq!(FREES.load(Ordering::SeqCst), 0);
        assert!(
            SwmStatusResult {
                status: 0,
                arena: ResultArena { length: 1, ..empty },
                error: std::ptr::null(),
            }
            .decode(free)
            .is_err()
        );
        // Payload-bearing successes still require a valid arena and root.
        assert!(
            SwmEvaluateResult {
                status: 0,
                arena: empty,
                value: std::ptr::null(),
                error: std::ptr::null(),
            }
            .decode(free)
            .is_err()
        );
        // The existing error cleanup path, including NULL failure arenas, remains.
        assert!(matches!(
            SwmStatusResult {
                status: 1,
                arena: empty,
                error: std::ptr::null(),
            }
            .decode(free),
            Err(BridgeError::Semantic(_))
        ));
        assert_eq!(FREES.load(Ordering::SeqCst), 3);
    }

    #[test]
    fn operation_layouts() {
        assert_eq!(size_of::<usize>(), 8);
        assert_eq!(size_of::<ResultArena>(), 16);
        assert_eq!(align_of::<ResultArena>(), 8);
        assert_eq!(offset_of!(ResultArena, length), 8);
        assert_eq!(size_of::<ArenaString>(), 16);
        assert_eq!(offset_of!(ArenaString, length), 8);
        assert_eq!(size_of::<SwmEvaluationContext>(), 40);
        assert_eq!(offset_of!(SwmEvaluationContext, displays), 8);
        assert_eq!(offset_of!(SwmEvaluationContext, inputs), 24);
        assert_eq!(size_of::<SwmEvaluateInput>(), 56);
        assert_eq!(align_of::<SwmEvaluateInput>(), 8);
        assert_eq!(offset_of!(SwmEvaluateInput, context), 16);
        assert_eq!(size_of::<SwmEvaluatePreviewInput>(), 56);
        assert_eq!(size_of::<SwmEvaluateCandidatePreviewInput>(), 56);
        assert_eq!(size_of::<SwmEvaluateCachedInput>(), 72);
        assert_eq!(offset_of!(SwmEvaluateCachedInput, context), 24);
        assert_eq!(size_of::<SwmLifecycleEnableInput>(), 32);
        assert_eq!(offset_of!(SwmLifecycleEnableInput, wayland_display), 16);
        assert_eq!(offset_of!(SwmLifecycleEnableInput, display), 24);
        assert_eq!(size_of::<SwmDeviceStateInput>(), 48);
        assert_eq!(offset_of!(SwmDeviceStateInput, layout), 40);
        assert_eq!(size_of::<SwmWorkspaceActivateInput>(), 24);
        assert_eq!(align_of::<SwmWorkspaceActivateInput>(), 8);
        assert_eq!(size_of::<SwmInvokeHandlerInput>(), 72);
        assert_eq!(offset_of!(SwmInvokeHandlerInput, handler_id), 16);
        assert_eq!(offset_of!(SwmInvokeHandlerInput, context), 32);
        assert_eq!(size_of::<SwmEvaluateResult>(), 40);
        assert_eq!(align_of::<SwmEvaluateResult>(), 8);
        assert_eq!(offset_of!(SwmEvaluateResult, arena), 8);
        assert_eq!(offset_of!(SwmEvaluateResult, value), 24);
        assert_eq!(offset_of!(SwmEvaluateResult, error), 32);
        assert_eq!(size_of::<SwmInvokeHandlerResult>(), 40);
        assert_eq!(size_of::<SwmLifecycleEnableResult>(), 40);
        assert_eq!(size_of::<SwmCommitAssemblyResult>(), 40);
        assert_eq!(size_of::<SwmStatusResult>(), 32);
        assert_eq!(offset_of!(SwmStatusResult, error), 24);
        assert_eq!(size_of::<EvaluateResult>(), 80);
        assert_eq!(offset_of!(EvaluateResult, base_tree_id), 56);
        assert_eq!(offset_of!(EvaluateResult, replacements), 64);
        assert_eq!(offset_of!(SwmEvaluateCachedInput, tree_id), 64);
        assert_eq!(offset_of!(EvaluateResult, tree_id), 48);
        assert_eq!(offset_of!(EvaluateResult, window_effects), 40);
        assert_eq!(offset_of!(EvaluateResult, managed_window), 32);
        assert_eq!(offset_of!(EvaluateResult, updates), 24);
        assert_eq!(offset_of!(EvaluateResult, actions), 8);
        assert_eq!(size_of::<InvokeHandlerResult>(), 64);
        assert_eq!(offset_of!(InvokeHandlerResult, window_effects), 56);
        assert_eq!(offset_of!(InvokeHandlerResult, managed_window), 48);
        assert_eq!(offset_of!(InvokeHandlerResult, updates), 32);
        assert_eq!(offset_of!(InvokeHandlerResult, invoked), 24);
        assert_eq!(size_of::<SwmReadConfigurationResult>(), 40);
        assert_eq!(size_of::<SwmInvokeKeyBindingResult>(), 40);
        assert_eq!(size_of::<SwmLayerEffectsInput>(), 32);
        assert_eq!(size_of::<SwmPopupEffectsInput>(), 32);
        assert_eq!(offset_of!(SwmLayerEffectsInput, snapshots), 16);
        assert_eq!(offset_of!(SwmPopupEffectsInput, snapshots), 16);
        assert_eq!(size_of::<SurfaceEffectsResult>(), 24);
        assert_eq!(offset_of!(SurfaceEffectsResult, updates), 16);
        assert_eq!(size_of::<SwmSurfaceEffectsResult>(), 40);
        assert_eq!(size_of::<ConfigurationResult>(), 48);
        assert_eq!(offset_of!(ConfigurationResult, background_effect), 24);
        assert_eq!(offset_of!(ConfigurationResult, updates), 16);
        assert_eq!(size_of::<KeyInvocationResult>(), 32);
        assert_eq!(offset_of!(KeyInvocationResult, updates), 24);
        assert_eq!(offset_of!(KeyInvocationResult, invoked), 16);
        assert_eq!(size_of::<EnableResult>(), 24);
        assert_eq!(offset_of!(EnableResult, debug_config), 16);
        assert_eq!(size_of::<CommitResult>(), 8);
        assert_eq!(size_of::<Slice<AbiWireDecorationNode>>(), 16);
        assert_eq!(align_of::<Slice<AbiWireDecorationNode>>(), 8);
        assert_eq!(offset_of!(Slice<AbiWireDecorationNode>, length), 8);
        assert_eq!(size_of::<Slice<AbiRuntimeWindowAction>>(), 16);
        assert_eq!(size_of::<AbiDimension>(), 24);
        assert_eq!(size_of::<AbiClickDescriptor>(), 24);
        assert_eq!(size_of::<AbiFontFamily>(), 16);
        assert_eq!(size_of::<AbiResizeHitArea>(), 16);
    }
    #[test]
    fn decoder_rejects_cyclic_children_and_invalid_action_tags() {
        let mut words = [0u64; 256];
        let base = words.as_mut_ptr().cast::<u8>();
        let arena = ResultArena {
            ptr: base,
            length: 2048,
        };
        let node = base.cast::<AbiWireDecorationNode>();
        unsafe {
            node.write(std::mem::zeroed());
            (*node).children = Slice {
                ptr: node,
                length: 1,
            };
        }
        let mut reader = unsafe { Reader::new(arena).unwrap() };
        let raw = reader.read(node).unwrap();
        assert!(
            decode_WireDecorationNode(raw, &mut reader, 0)
                .unwrap_err()
                .contains("depth")
        );
        let raw = AbiRuntimeWindowAction {
            window_id: ArenaString {
                ptr: std::ptr::null(),
                length: 0,
            },
            action: u32::MAX,
            animation: std::ptr::null(),
            channel: std::ptr::null(),
        };
        let mut reader = unsafe { Reader::new(arena).unwrap() };
        assert!(
            decode_RuntimeWindowAction(raw, &mut reader, 0)
                .unwrap_err()
                .contains("tag")
        );
    }
    #[test]
    fn typed_payloads_copy_before_free_and_free_once_on_every_failure() {
        static FREES: AtomicUsize = AtomicUsize::new(0);
        extern "system" fn free(arena: ResultArena) {
            FREES.fetch_add(1, Ordering::SeqCst);
            if !arena.ptr.is_null() {
                unsafe {
                    drop(Box::from_raw(arena.ptr.cast_mut().cast::<[u64; 256]>()));
                }
            }
        }
        fn allocation() -> (*mut u8, ResultArena) {
            let ptr = Box::into_raw(Box::new([0u64; 256])).cast::<u8>();
            (ptr, ResultArena { ptr, length: 2048 })
        }
        let (ptr, arena) = allocation();
        let root = ptr.cast::<EvaluateResult>();
        let node = unsafe { ptr.add(80).cast::<AbiWireDecorationNode>() };
        unsafe {
            node.write(std::mem::zeroed());
            std::ptr::copy_nonoverlapping(b"Window".as_ptr(), ptr.add(640), 6);
            (*node).kind = ArenaString {
                ptr: ptr.add(640),
                length: 6,
            };
            root.write(EvaluateResult {
                tree_id: 0,
                base_tree_id: 0,
                replacements: Slice {
                    ptr: std::ptr::null(),
                    length: 0,
                },
                managed_window: std::ptr::null(),
                window_effects: std::ptr::null(),
                updates: std::ptr::null(),
                node,
                actions: Slice {
                    ptr: std::ptr::null(),
                    length: 0,
                },
            });
        }
        let owned = SwmEvaluateResult {
            status: 0,
            arena,
            value: root,
            error: std::ptr::null(),
        }
        .decode(free)
        .unwrap();
        assert_eq!(owned.node.unwrap().kind, "Window"); // Actual allocation has already been freed.
        let (ptr, arena) = allocation();
        let root = ptr.cast::<InvokeHandlerResult>();
        unsafe {
            root.write(InvokeHandlerResult {
                close_duration_ms: 0,
                managed_window: std::ptr::null(),
                window_effects: std::ptr::null(),
                updates: std::ptr::null(),
                node: std::ptr::null(),
                actions: Slice {
                    ptr: std::ptr::null(),
                    length: 0,
                },
                invoked: 1,
            });
        }
        let owned = SwmInvokeHandlerResult {
            status: 0,
            arena,
            value: root,
            error: std::ptr::null(),
        }
        .decode(free)
        .unwrap();
        assert!(owned.invoked && owned.node.is_none());
        let (ptr, arena) = allocation();
        let root = ptr.cast::<EnableResult>();
        unsafe {
            root.write(EnableResult {
                actions: Slice {
                    ptr: std::ptr::null(),
                    length: 0,
                },
                debug_config: std::ptr::null(),
            });
        }
        assert!(
            SwmLifecycleEnableResult {
                status: 0,
                arena,
                value: root,
                error: std::ptr::null()
            }
            .decode(free)
            .unwrap()
            .debug_config
            .is_none()
        );
        let (ptr, arena) = allocation();
        let root = ptr.cast::<CommitResult>();
        unsafe {
            root.write(CommitResult {
                debug_config: std::ptr::null(),
            });
        }
        assert!(
            SwmCommitAssemblyResult {
                status: 0,
                arena,
                value: root,
                error: std::ptr::null()
            }
            .decode(free)
            .unwrap()
            .debug_config
            .is_none()
        );
        let (_, arena) = allocation();
        SwmStatusResult {
            status: 0,
            arena,
            error: std::ptr::null(),
        }
        .decode(free)
        .unwrap();
        let (ptr, arena) = allocation();
        let error = unsafe { ptr.add(64).cast::<ArenaString>() };
        unsafe {
            error.write(ArenaString {
                ptr: ptr.add(96),
                length: 1,
            });
            ptr.add(96).write(b'x');
        }
        assert!(matches!(
            SwmEvaluateResult {
                status: 1,
                arena,
                value: std::ptr::null(),
                error
            }
            .decode(free),
            Err(BridgeError::Semantic(_))
        ));
        let (ptr, arena) = allocation();
        assert!(
            SwmEvaluateResult {
                status: 0,
                arena,
                value: ptr.wrapping_add(2047).cast(),
                error: std::ptr::null()
            }
            .decode(free)
            .is_err()
        );
        let (_, arena) = allocation();
        {
            let _guard = OwnedManagedArena { arena, free };
        }
        assert!(matches!(
            SwmStatusResult {
                status: 1,
                arena: ResultArena {
                    ptr: std::ptr::null(),
                    length: 0
                },
                error: std::ptr::null()
            }
            .decode(free),
            Err(BridgeError::Semantic(message)) if message.contains("diagnostic unavailable")
        ));
        let (_, arena) = allocation();
        assert!(
            SwmEvaluateResult {
                status: 1,
                arena,
                value: std::ptr::null(),
                error: arena.ptr.wrapping_sub(8).cast()
            }
            .decode(free)
            .is_err()
        );
        assert_eq!(FREES.load(Ordering::SeqCst), 10);
    }
}
