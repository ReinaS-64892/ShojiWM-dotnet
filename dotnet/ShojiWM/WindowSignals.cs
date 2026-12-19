using ShojiWM.Wire;
using static ShojiWM.SnapshotFields;

namespace ShojiWM;

/// Read-only window properties. Preview windows expose fixed values.
public sealed class WindowSignals
{
    public IReadOnlySignal<string> Id { get; }
    public IReadOnlySignal<string> Title { get; }
    public IReadOnlySignal<string?> AppId { get; }
    public IReadOnlySignal<WindowPositionSnapshot> Position { get; }
    public IReadOnlySignal<double> PositionX { get; }
    public IReadOnlySignal<double> PositionY { get; }
    public IReadOnlySignal<double> PositionWidth { get; }
    public IReadOnlySignal<double> PositionHeight { get; }
    public LivePosition<double> LivePosition { get; }
    public IReadOnlySignal<WindowPositionSnapshot> Rect { get; }
    public IReadOnlySignal<bool> IsFocused { get; }
    public IReadOnlySignal<bool> IsFloating { get; }
    public IReadOnlySignal<bool> IsMaximized { get; }
    public IReadOnlySignal<bool> IsFullscreen { get; }
    public IReadOnlySignal<bool> IsXwayland { get; }
    public IReadOnlySignal<bool> IsResizable { get; }
    public IReadOnlySignal<bool> IsTransient { get; }
    public IReadOnlySignal<string?> ParentId { get; }
    public IReadOnlySignal<WindowDecorationStateSnapshot> Decoration { get; }
    public IReadOnlySignal<WindowSizeConstraintsSnapshot> SizeConstraints { get; }
    public IReadOnlySignal<WindowIconSnapshot?> Icon { get; }
    public IReadOnlySignal<DecorationInteractionSnapshot> Interaction { get; }

    internal SnapshotFields Sources { get; } = new();

    internal static WindowTransformSettings Identity { get; } = new();
    private readonly ISignal<WindowTransformSettings?>? transform;
    // Store the last placement in the transactional graph. Reading it must not
    // create a dependency on the output of this same composition.
    private readonly ISignal<WindowPositionSnapshot?>? placement;
    internal WindowPositionSnapshot EffectiveRect => placement?.Peek() ?? Rect.Peek();

    internal void UpdatePlacement(ManagedWindowRectSnapshot? rect)
    {
        if (placement is null) return;
        if (rect is null) {
            placement.Value = null;
            return;
        }
        if (placement.Peek() is { } old && old.X == rect.X && old.Y == rect.Y &&
            old.Width == rect.Width && old.Height == rect.Height) return;
        placement.Value = new() { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height };
    }

    private readonly Func<WindowSignals, bool>? isCurrent;
    internal void EnsureCurrent()
    {
        if (isCurrent?.Invoke(this) == false) throw new ObjectDisposedException(nameof(WaylandWindow));
    }

    internal WindowTransformSettings? Transform
    {
        get => transform is null ? field : transform.Value;
        set {
            if (transform is null) field = value;
            else {
                EnsureCurrent();
                transform.Value = value;
            }
        }
    }

    internal WindowSignals(WaylandWindowSnapshot snapshot, ISignals? signals = null, Func<WindowSignals, bool>? isCurrent = null)
    {
        this.isCurrent = isCurrent;
        placement = signals?.Create<WindowPositionSnapshot?>(null);
        if (placement is not null) Sources.Add(placement);
        transform = signals?.Create<WindowTransformSettings?>(null);
        if (transform is not null) Sources.Add(transform);
        IReadOnlySignal<T> Bind<T>(T value) => Sources.Bind(signals, value);

        Id = Bind(snapshot.Id);
        Title = Bind(snapshot.Title);
        AppId = Bind(snapshot.AppId);
        Position = Bind(snapshot.Position);
        PositionX = Bind(snapshot.Position.X);
        PositionY = Bind(snapshot.Position.Y);
        PositionWidth = Bind(snapshot.Position.Width);
        PositionHeight = Bind(snapshot.Position.Height);
        LivePosition = new(PositionX, PositionY, PositionWidth, PositionHeight);
        Rect = Bind(snapshot.Rect);
        IsFocused = Bind(snapshot.IsFocused);
        IsFloating = Bind(snapshot.IsFloating);
        IsMaximized = Bind(snapshot.IsMaximized);
        IsFullscreen = Bind(snapshot.IsFullscreen);
        IsXwayland = Bind(snapshot.IsXwayland);
        IsResizable = Bind(snapshot.IsResizable);
        IsTransient = Bind(snapshot.IsTransient);
        ParentId = Bind(snapshot.ParentId);
        Decoration = Bind(snapshot.Decoration);
        SizeConstraints = Bind(snapshot.SizeConstraints);
        Icon = Bind(snapshot.Icon);
        Interaction = Bind(snapshot.Interaction);
    }

    internal void Update(WaylandWindowSnapshot snapshot)
    {
        Set(Title, snapshot.Title);
        Set(AppId, snapshot.AppId);
        Set(Position, snapshot.Position);
        Set(PositionX, snapshot.Position.X);
        Set(PositionY, snapshot.Position.Y);
        Set(PositionWidth, snapshot.Position.Width);
        Set(PositionHeight, snapshot.Position.Height);
        Set(Rect, snapshot.Rect);
        Set(IsFocused, snapshot.IsFocused);
        Set(IsFloating, snapshot.IsFloating);
        Set(IsMaximized, snapshot.IsMaximized);
        Set(IsFullscreen, snapshot.IsFullscreen);
        Set(IsXwayland, snapshot.IsXwayland);
        Set(IsResizable, snapshot.IsResizable);
        Set(IsTransient, snapshot.IsTransient);
        Set(ParentId, snapshot.ParentId);
        Set(Decoration, snapshot.Decoration);
        Set(SizeConstraints, snapshot.SizeConstraints);

        var icon = Icon.Peek();
        if ((icon is null) != (snapshot.Icon is null) || icon?.Name != snapshot.Icon?.Name ||
            !SameBytes(icon?.Bytes, snapshot.Icon?.Bytes))
            Set(Icon, snapshot.Icon);
        var interaction = Interaction.Peek();
        if (!interaction.HoveredIds.SequenceEqual(snapshot.Interaction.HoveredIds) ||
            !interaction.ActiveIds.SequenceEqual(snapshot.Interaction.ActiveIds))
            Set(Interaction, snapshot.Interaction);
    }

    private static bool SameBytes(List<byte>? a, List<byte>? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.SequenceEqual(b));
}
