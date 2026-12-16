using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed partial record Listeners
    {
        internal Action<WaylandLayerSnapshot>? CreateLayer { get; init; }
        internal Action<WaylandLayerSnapshot>? UpdateLayer { get; init; }
        internal Action<WaylandLayerSnapshot>? DestroyLayer { get; init; }
    }

    public event Action<WaylandLayerSnapshot> CreateLayer
    {
        add => Events = Events with { CreateLayer = Events.CreateLayer + value };
        remove => Events = Events with { CreateLayer = Events.CreateLayer - value };
    }
    public event Action<WaylandLayerSnapshot> UpdateLayer
    {
        add => Events = Events with { UpdateLayer = Events.UpdateLayer + value };
        remove => Events = Events with { UpdateLayer = Events.UpdateLayer - value };
    }
    public event Action<WaylandLayerSnapshot> DestroyLayer
    {
        add => Events = Events with { DestroyLayer = Events.DestroyLayer + value };
        remove => Events = Events with { DestroyLayer = Events.DestroyLayer - value };
    }

    private IReadOnlyDictionary<string, WaylandLayerSnapshot>? layers;
    internal IReadOnlyDictionary<string, WaylandLayerSnapshot> Layers => layers ?? Committed.Layers;

    private WaylandLayerSnapshot? destroyingLayer;

    private WaylandLayerSnapshot RequireLayer(string id)
    {
        CheckActive();
        if (destroyingLayer?.Id == id) return destroyingLayer;
        return Layers.TryGetValue(id, out var current) ? current
            : throw new ObjectDisposedException(nameof(WaylandLayerSnapshot), $"Layer {id} is no longer active");
    }

    internal IAnimationController LayerAnimation(string id) =>
        Animation(new(RequireLayer(id).Id, IsLayer: true));

    internal LayerSignals ObserveLayer(string id)
    {
        var snapshot = RequireLayer(id);
        if (Graph.LayerSources.TryGetValue(id, out var existing)) return existing;
        var signals = new LayerSignals(snapshot, this);
        ScopeSources(signals.Sources, () => Graph.LayerSources.GetValueOrDefault(id) == signals, snapshot: true);
        Graph = Graph with { LayerSources = Graph.LayerSources.Add(id, signals) };
        return signals;
    }

    internal void SyncLayers(List<WaylandLayerSnapshot> snapshots)
    {
        var previous = Layers;
        // Callbacks see the new complete table, including other outputs.
        layers = snapshots.ToDictionary(s => s.Id, StringComparer.Ordinal).AsReadOnly();
        foreach (var next in snapshots) {
            // Position-only changes must reach readers even when the
            // reserved work area (and thus UpdateLayer) is unchanged.
            if (Graph.LayerSources.TryGetValue(next.Id, out var signals)) signals.Update(next);
            if (!previous.TryGetValue(next.Id, out var old))
                Events.CreateLayer?.Invoke(next);
            else if (old.OutputName != next.OutputName || old.ExclusiveEdge != next.ExclusiveEdge ||
                     old.ExclusiveZone != next.ExclusiveZone || old.Anchor != next.Anchor)
                Events.UpdateLayer?.Invoke(next);
        }
        foreach (var old in previous.Values) {
            if (layers.ContainsKey(old.Id)) continue;
            destroyingLayer = old;
            try { Events.DestroyLayer?.Invoke(old); }
            finally { destroyingLayer = null; }
            ForgetLayer(old.Id);
        }
    }
}

internal sealed class LayerRegistry(RuntimeUpdates updates, IOutputs outputs) : ILayers
{
    public LayerSignals Signals(WaylandLayerSnapshot layer) => updates.ObserveLayer(layer.Id);
    public IAnimationController Animation(WaylandLayerSnapshot layer) =>
        updates.LayerAnimation(layer.Id);

    public IReadOnlyList<string> List => Current.Keys.ToArray();
    public IReadOnlyDictionary<string, WaylandLayerSnapshot> Current => updates.Layers;
    public IReadOnlyList<WaylandLayerSnapshot> ForOutput(string outputName) =>
        Current.Values.Where(layer => layer.OutputName == outputName).ToArray();

    private static LayerEdgeSnapshot? Edge(LayerAnchorSnapshot anchor)
    {
        // One anchored edge reserves that edge. With three anchors, the
        // parallel pair stretches the surface along the remaining edge.
        if (anchor.Top != anchor.Bottom && anchor.Left == anchor.Right)
            return anchor.Top ? LayerEdgeSnapshot.Top : LayerEdgeSnapshot.Bottom;
        if (anchor.Left != anchor.Right && anchor.Top == anchor.Bottom)
            return anchor.Left ? LayerEdgeSnapshot.Left : LayerEdgeSnapshot.Right;
        return null;
    }

    public LayerInsets ReservedInsets(string outputName, Func<WaylandLayerSnapshot, bool>? filter = null)
    {
        double top = 0, right = 0, bottom = 0, left = 0;
        foreach (var layer in Current.Values) {
            if (layer.OutputName != outputName || layer.ExclusiveZone.Mode != LayerZoneMode.Exclusive ||
                filter?.Invoke(layer) == false) continue;
            var size = layer.ExclusiveZone.Size;
            switch (layer.ExclusiveEdge ?? Edge(layer.Anchor)) {
                case LayerEdgeSnapshot.Top: top += size; break;
                case LayerEdgeSnapshot.Right: right += size; break;
                case LayerEdgeSnapshot.Bottom: bottom += size; break;
                case LayerEdgeSnapshot.Left: left += size; break;
            }
        }
        return new(top, right, bottom, left);
    }

    public ManagedWindowRectSnapshot? UsableArea(string outputName, Func<WaylandLayerSnapshot, bool>? filter = null)
    {
        if (!outputs.State.Current.TryGetValue(outputName, out var output) || output.Resolution is not {} mode)
            return null;
        var insets = ReservedInsets(outputName, filter);
        return new() {
            X = output.Position.X + insets.Left, Y = output.Position.Y + insets.Top,
            Width = Math.Max(0, mode.Width / output.Scale - insets.Left - insets.Right),
            Height = Math.Max(0, mode.Height / output.Scale - insets.Top - insets.Bottom),
        };
    }
}
