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
public sealed record LifecycleEnableRequest(string Reason, string? WaylandDisplay = null, string? Display = null);
public sealed record LifecycleDisableRequest(string Reason);

public sealed record EvaluationResult(WireDecorationNode Node, IReadOnlyList<RuntimeWindowAction> Actions)
{
    internal ulong TreeId { get; init; }
    internal bool ReuseTree { get; init; }
    internal ulong BaseTreeId { get; init; }
    internal IReadOnlyList<WireDecorationNode> Replacements { get; init; } = [];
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
    private static readonly ManagedWindow Defaults = new();
    public bool Managed { get; init; }
    public WireManagedWindow(ManagedWindow? root, WindowTransformSettings? fallback = null,
        OpaqueRegionPolicy? policy = null)
    {
        Managed = root is not null;
        root ??= Defaults;
        fallback ??= WindowSignals.Identity;
        var boundTransform = fallback.Signals;
        var signals = root.Signals;
        Rect = ResolveRect(root);
        var workspace = signals?.Workspace?.Value ?? root.Workspace;
        WorkspaceName = workspace?.Name;
        WorkspaceNumber = workspace?.Number;
        // A bound null explicitly selects all outputs, even with a static list.
        var outputs = signals?.VisibleOutputs is { } bound ? bound.Value : root.VisibleOutputs;
        VisibleOutputs = outputs?.Distinct(StringComparer.Ordinal).ToList();
        Visible = signals?.Visible?.Value ?? root.Visible;
        Idle = signals?.Idle?.Value ?? root.Idle;
        Interactive = signals?.Interactive?.Value ?? root.Interactive;
        ForceRectSize = signals?.ForceRectSize?.Value ?? root.ForceRectSize;
        Tiled = signals?.Tiled?.Value ?? root.Tiled;
        AllowTearing = signals?.AllowTearing?.Value ?? root.AllowTearing;
        ZIndex = signals?.ZIndex?.Value ?? root.ZIndex;
        var transform = signals?.Transform?.Value ?? root.Transform;
        var fields = transform.Signals;
        var scale = fields?.Scale?.Value ?? transform.ExplicitScale;
        Transform = new() {
            Origin = ResolveOrigin(transform, fallback),
            TranslateX = fields?.TranslateX?.Value ?? transform.ExplicitX ?? boundTransform?.TranslateX?.Value ?? fallback.TranslateX,
            TranslateY = fields?.TranslateY?.Value ?? transform.ExplicitY ?? boundTransform?.TranslateY?.Value ?? fallback.TranslateY,
            ScaleX = fields?.ScaleX?.Value ?? transform.ScaleX ?? scale ?? boundTransform?.ScaleX?.Value ?? fallback.ScaleX,
            ScaleY = fields?.ScaleY?.Value ?? transform.ScaleY ?? scale ?? boundTransform?.ScaleY?.Value ?? fallback.ScaleY,
            Opacity = Visible && !Idle ? signals?.Opacity?.Value ?? root.ExplicitOpacity
                ?? (float)(boundTransform?.Opacity?.Value ?? fallback.Opacity) : 0,
        };
        OpaqueRegion = root.OpaqueRegion ?? policy;
    }

    private static ManagedWindowRectSnapshot? ResolveRect(ManagedWindow root)
    {
        var signals = root.Signals;
        if (signals is null) return root.Rect;
        var (x, y, width, height) = (signals.RectX, signals.RectY, signals.RectWidth, signals.RectHeight);
        // A fully bound rectangle has no dependency on the fallback signal.
        if (x is not null && y is not null && width is not null && height is not null)
            return new() { X = x.Value, Y = y.Value, Width = width.Value, Height = height.Value };
        var rect = signals.Rect?.Value ?? root.Rect;
        if (x is null && y is null && width is null && height is null) return rect;
        if (rect is null)
            throw new InvalidOperationException("Partial rectangle signals require ManagedWindow.Rect or Signals.Rect");
        return new() {
            X = x?.Value ?? rect.X, Y = y?.Value ?? rect.Y,
            Width = width?.Value ?? rect.Width, Height = height?.Value ?? rect.Height,
        };
    }

    private static TransformOrigin ResolveOrigin(ManagedWindowTransform transform, WindowTransformSettings fallback)
    {
        var fields = transform.Signals;
        var origin = fields?.Origin?.Value ?? transform.ExplicitOrigin;
        var inherited = origin is null ? fallback.Signals : null;
        origin ??= inherited?.Origin?.Value ?? fallback.Origin;
        var x = fields?.OriginX ?? inherited?.OriginX;
        var y = fields?.OriginY ?? inherited?.OriginY;
        return x is null && y is null ? origin : new() { X = x?.Value ?? origin.X, Y = y?.Value ?? origin.Y };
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
