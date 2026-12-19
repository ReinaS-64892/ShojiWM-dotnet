using ShojiWM.Wire;

namespace ShojiWM;

/// Negotiation has separate per-window state. Window actions are unavailable.
public delegate WindowDecorationModeSnapshot WindowDecorationResolver(
    WaylandWindow window, WindowDecorationPolicyContextSnapshot context);

public interface IWindowConfig
{
    /// Return an immutable key covering non-signal inputs to RenderWindow and
    /// its callbacks. Null keeps RenderWindow running on every evaluation.
    object? WindowRenderInputs(WaylandWindow window, RenderContext context) => null;
    CompositionNode RenderWindow(WaylandWindow window, RenderContext context);
    WindowEffects? EvaluateWindowEffects(WaylandWindow window) => null;
    CompiledEffect? BackgroundEffect => null;
    WindowEffects? EvaluateLayerEffects(WaylandLayerSnapshot layer) => null;
    WindowEffects? EvaluatePopupEffects(WaylandPopupSnapshot popup) => null;
    /// Evaluated in the placement scope, including windows without a ManagedWindow root.
    /// An explicit ManagedWindow.OpaqueRegion takes precedence.
    OpaqueRegionPolicy? WindowOpaqueRegion(WaylandWindow window) => null;
    OpaqueRegionPolicy? PopupOpaqueRegion(WaylandPopupSnapshot popup) => null;
    /// Decoration negotiation runs independently of the live window lifecycle.
    WindowDecorationModeSnapshot DecorationPolicy(WaylandWindowSnapshot window, WindowDecorationPolicyContextSnapshot context)
        => WindowDecorationModeSnapshot.Server;
    void Configure(IConfigBuilder config) { }
    void OnEnable(string reason) { }
    void OnEnable(RuntimeEnableEvent state) => OnEnable(state.Reason);
    /// Capture state without stopping this generation. A reload can still be rejected.
    void OnPersist(RuntimePersistEvent state) { }
    void OnDisable(string reason) { }
    void OnWindowClosed(string windowId) { }
    /// Published through RuntimeHost after enable or successful reload commit.
    RuntimeDebugConfigUpdate? DebugConfig => null;
}

public sealed record RenderContext(
    ulong NowMs,
    bool IsPreview,
    IReadOnlyDictionary<string, WaylandOutputSnapshot> Displays,
    IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot> Inputs);

/// A snapshot and commands for this turn, with live properties under Signals.
public sealed class WaylandWindow(WaylandWindowSnapshot snapshot, Action<RuntimeWindowAction> emit, Action<ulong>? setCloseDuration = null)
{
    public WaylandWindowSnapshot Snapshot { get; } = snapshot;
    public IAnimationController Animation
    {
        get => field ?? throw new InvalidOperationException("No active window animation controller");
        internal init;
    }
    internal IWindowStateStore? StateStore { get; init; }
    public ISignal<T> State<T>(WindowStateKey<T> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return (StateStore ?? throw new InvalidOperationException("No active window state store")).Get(this, key);
    }

    public WindowSignals Signals { get => field ??= new(Snapshot); internal init; }
    public WindowTransformSettings Transform
    {
        get => Signals.Transform ?? WindowSignals.Identity;
        set => Signals.Transform = value ?? throw new ArgumentNullException(nameof(value));
    }
    public string Id => Snapshot.Id;
    public string Title => Snapshot.Title;
    public string? AppId => Snapshot.AppId;
    public WindowIconSnapshot? Icon => Snapshot.Icon;
    public DecorationInteractionSnapshot Interaction => Snapshot.Interaction;
    public bool IsFocused => Snapshot.IsFocused;
    public bool IsFloating => Snapshot.IsFloating;
    public bool IsMaximized => Snapshot.IsMaximized;
    public bool IsFullscreen => Snapshot.IsFullscreen;
    public WindowPositionSnapshot Position => Signals.Position.Value;
    /// The most recent managed placement, falling back to the live compositor rect.
    public WindowPositionSnapshot Rect => Signals.EffectiveRect;
    public void SetCloseAnimationDuration(ulong milliseconds)
    {
        if (setCloseDuration is null) throw new InvalidOperationException("No active window");
        Signals.EnsureCurrent();
        setCloseDuration(milliseconds);
    }
    public void ScheduleAnimation(WindowAnimation animation)
    {
        Signals.EnsureCurrent();
        emit(new() { WindowId = Id, Action = WaylandWindowAction.ScheduleAnimation, Animation = animation.Snapshot() });
    }
    public void CancelAnimation(string? channel = null) => Send(WaylandWindowAction.CancelAnimation, channel);
    public void Close() => Send(WaylandWindowAction.Close);
    public void Maximize() => Send(WaylandWindowAction.Maximize);
    public void Unmaximize() => Send(WaylandWindowAction.Unmaximize);
    public void Minimize() => Send(WaylandWindowAction.Minimize);
    public void Fullscreen() => Send(WaylandWindowAction.Fullscreen);
    public void Unfullscreen() => Send(WaylandWindowAction.Unfullscreen);
    public void Focus() => Send(WaylandWindowAction.Focus);
    private void Send(WaylandWindowAction action, string? channel = null)
    {
        Signals.EnsureCurrent();
        emit(new() { WindowId = Id, Action = action, Channel = channel });
    }
}
