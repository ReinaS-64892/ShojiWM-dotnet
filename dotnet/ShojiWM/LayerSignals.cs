using ShojiWM.Wire;
using static ShojiWM.SnapshotFields;

namespace ShojiWM;

/// Read-only properties of a layer surface, updated while it is alive.
public sealed class LayerSignals
{
    public IReadOnlySignal<string> Id { get; }
    public IReadOnlySignal<string?> Namespace { get; }
    public IReadOnlySignal<LayerKindSnapshot> Layer { get; }
    public IReadOnlySignal<string> OutputName { get; }
    public IReadOnlySignal<int> PositionX { get; }
    public IReadOnlySignal<int> PositionY { get; }
    public IReadOnlySignal<int> PositionWidth { get; }
    public IReadOnlySignal<int> PositionHeight { get; }
    public LivePosition<int> LivePosition { get; }
    public IReadOnlySignal<LayerAnchorSnapshot> Anchor { get; }
    public IReadOnlySignal<LayerExclusiveZone> ExclusiveZone { get; }
    public IReadOnlySignal<LayerEdgeSnapshot?> ExclusiveEdge { get; }
    public IReadOnlySignal<LayerMarginSnapshot> Margin { get; }
    public IReadOnlySignal<KeyboardInteractivitySnapshot> KeyboardInteractivity { get; }
    public IReadOnlySignal<LayerDesiredSizeSnapshot> DesiredSize { get; }

    internal SnapshotFields Sources { get; } = new();

    internal LayerSignals(WaylandLayerSnapshot snapshot, ISignals signals)
    {
        IReadOnlySignal<T> Bind<T>(T value) => Sources.Bind(signals, value);
        Id = Bind(snapshot.Id);
        Namespace = Bind(snapshot.Namespace);
        Layer = Bind(snapshot.Layer);
        OutputName = Bind(snapshot.OutputName);
        PositionX = Bind(snapshot.Position.X);
        PositionY = Bind(snapshot.Position.Y);
        PositionWidth = Bind(snapshot.Position.Width);
        PositionHeight = Bind(snapshot.Position.Height);
        LivePosition = new(PositionX, PositionY, PositionWidth, PositionHeight);
        Anchor = Bind(snapshot.Anchor);
        ExclusiveZone = Bind(snapshot.ExclusiveZone);
        ExclusiveEdge = Bind(snapshot.ExclusiveEdge);
        Margin = Bind(snapshot.Margin);
        KeyboardInteractivity = Bind(snapshot.KeyboardInteractivity);
        DesiredSize = Bind(snapshot.DesiredSize);
    }

    internal void Update(WaylandLayerSnapshot snapshot)
    {
        Set(Namespace, snapshot.Namespace);
        Set(Layer, snapshot.Layer);
        Set(OutputName, snapshot.OutputName);
        Set(PositionX, snapshot.Position.X);
        Set(PositionY, snapshot.Position.Y);
        Set(PositionWidth, snapshot.Position.Width);
        Set(PositionHeight, snapshot.Position.Height);
        Set(Anchor, snapshot.Anchor);
        Set(ExclusiveZone, snapshot.ExclusiveZone);
        Set(ExclusiveEdge, snapshot.ExclusiveEdge);
        Set(Margin, snapshot.Margin);
        Set(KeyboardInteractivity, snapshot.KeyboardInteractivity);
        Set(DesiredSize, snapshot.DesiredSize);
    }
}
