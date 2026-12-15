using ShojiWM.Wire;

namespace ShojiWM.Runtime;

// These are operation inputs, not transport envelopes. Context is shared data,
// without an operation discriminator or unrelated optional payloads.
public sealed record EvaluationContext(ulong NowMs,
    IReadOnlyDictionary<string, WaylandOutputSnapshot> Displays,
    IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot> Inputs)
{
    public static EvaluationContext Empty { get; } = new(0,
        new Dictionary<string, WaylandOutputSnapshot>(), new Dictionary<string, RuntimeInputDeviceSnapshot>());
}
public sealed record EvaluateRequest(WaylandWindowSnapshot Snapshot, string? WindowId, EvaluationContext Context);
public sealed record EvaluatePreviewRequest(WaylandWindowSnapshot Snapshot, string? WindowId, EvaluationContext Context);
public sealed record EvaluateCandidatePreviewRequest(WaylandWindowSnapshot Snapshot, string? WindowId, EvaluationContext Context);
public sealed record EvaluateCachedRequest(WaylandWindowSnapshot? Snapshot, string WindowId, EvaluationContext Context, ulong TreeId = 0);
public sealed record InvokeHandlerRequest(string WindowId, string HandlerId, EvaluationContext Context);
internal sealed record DeviceStateRequest(EvaluationContext Context, KeyboardLayoutSnapshot? Layout);
internal sealed record PointerMoveRequest(PointerMoveEventSnapshot Event, bool Async);
internal sealed record GestureSwipeRequest(GestureSwipeEventSnapshot Event, bool Async);
public sealed record WorkspaceActivateRequest(RuntimeWorkspaceActivateRequestSnapshot Event);
public sealed record InvokeKeyBindingRequest(string BindingId);
public sealed record KeyBindingResult(bool Invoked, IReadOnlyList<RuntimeWindowAction> Actions)
{
    internal WireUpdates? Updates { get; init; }
}
internal sealed record ConfigurationSnapshot(RuntimeKeyBindingConfigUpdate KeyBindings,
    IReadOnlyList<WireProcessEntry> Entries, WireUpdates? Updates, CompiledEffect? BackgroundEffect);
internal sealed record DecorationPolicyRequest(WaylandWindowSnapshot Snapshot, WindowDecorationPolicyContextSnapshot Context);
internal sealed record WindowMoveRequest(string WindowId, WindowMoveEventSnapshot Event);
internal sealed record WindowResizeRequest(string WindowId, WindowResizeEventSnapshot Event);
internal sealed record WindowMaximizeRequest(WaylandWindowSnapshot Snapshot, WindowMaximizeRequestEventSnapshot Event);
internal sealed record WindowMinimizeRequest(WaylandWindowSnapshot Snapshot, WindowMinimizeRequestEventSnapshot Event);
internal sealed record WindowFullscreenRequest(WaylandWindowSnapshot Snapshot, WindowFullscreenRequestEventSnapshot Event);
internal sealed record WindowActivateRequest(WaylandWindowSnapshot Snapshot, WindowActivateRequestEventSnapshot Event);
internal sealed record StartCloseRequest(string WindowId);
public sealed record WindowClosedRequest(string WindowId);
public sealed record PrepareAssemblyRequest(string ConfigPath);
public sealed record LifecycleEnableRequest(string Reason);
public sealed record LifecycleDisableRequest(string Reason);

public sealed record EvaluationResult(WireDecorationNode Node, IReadOnlyList<RuntimeWindowAction> Actions)
{
    internal ulong TreeId { get; init; }
    internal bool ReuseTree { get; init; }
    public WindowEffects? WindowEffects { get; init; }
    internal WireManagedWindow? ManagedWindow { get; init; }
    internal WireUpdates? Updates { get; init; }
}
public sealed record HandlerInvocationResult(bool Invoked, WireDecorationNode? Node, IReadOnlyList<RuntimeWindowAction> Actions)
{
    internal WireUpdates? Updates { get; init; }
    public WindowEffects? WindowEffects { get; init; }
    internal WireManagedWindow? ManagedWindow { get; init; }
    internal ulong CloseDurationMs { get; init; }
}
public sealed record LifecycleEnableResult(IReadOnlyList<RuntimeWindowAction> Actions, RuntimeDebugConfigUpdate? DebugConfig);
public sealed record AssemblyCommitResult(RuntimeDebugConfigUpdate? DebugConfig);

internal sealed class WireManagedWindow
{
    public WireManagedWindow() { }
    public WireManagedWindow(ManagedWindow root)
    {
        Rect = root.Rect;
        WorkspaceName = root.Workspace?.Name;
        WorkspaceNumber = root.Workspace?.Number;
        VisibleOutputs = root.VisibleOutputs?.Distinct(StringComparer.Ordinal).ToList();
        Visible = root.Visible;
        Idle = root.Idle;
        Interactive = root.Interactive;
        ForceRectSize = root.ForceRectSize;
        Tiled = root.Tiled;
        AllowTearing = root.AllowTearing;
        ZIndex = root.ZIndex;
        Transform = new() {
            Origin = root.Transform.Origin,
            TranslateX = root.Transform.TranslateX, TranslateY = root.Transform.TranslateY,
            ScaleX = root.Transform.ScaleX ?? root.Transform.Scale,
            ScaleY = root.Transform.ScaleY ?? root.Transform.Scale,
            Opacity = root.Visible && !root.Idle ? root.Opacity : 0,
        };
        OpaqueRegion = root.OpaqueRegion;
    }
    public ManagedWindowRectSnapshot? Rect { get; init; }
    public string? WorkspaceName { get; init; }
    public double? WorkspaceNumber { get; init; }
    public List<string>? VisibleOutputs { get; init; }
    public bool Visible { get; init; }
    public bool Idle { get; init; }
    public bool Interactive { get; init; }
    public bool ForceRectSize { get; init; }
    public bool Tiled { get; init; }
    public bool? AllowTearing { get; init; }
    public int? ZIndex { get; init; }
    public WindowTransform Transform { get; init; } = null!;
    public OpaqueRegionPolicy? OpaqueRegion { get; init; }
}
