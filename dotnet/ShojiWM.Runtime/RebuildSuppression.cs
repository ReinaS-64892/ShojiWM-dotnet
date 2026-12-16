using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : IRuntimeController
{
    // Store releases, warning history and delayed work in the same transaction as
    // the signal writes. A failed callback can retry disposal of the same handle.
    internal sealed record Suppression(IDisposable Handle, bool Enabled, SsdRebuildPolicy Policy,
        ImmutableHashSet<string>? Windows, ImmutableHashSet<string>? Layers)
    {
        internal ImmutableHashSet<(string Scope, string Id)> Warned { get; init; } = [];
        internal ImmutableHashSet<SignalTarget> Delayed { get; init; } = [];
        internal bool All { get; init; }
    }

    internal sealed partial record SignalGraph
    {
        internal ImmutableList<Suppression> Suppressions { get; init; } = [];
        internal ImmutableDictionary<string, WireSurfaceEffect> LayerAssignments { get; init; } =
            ImmutableDictionary<string, WireSurfaceEffect>.Empty;
        internal ImmutableDictionary<SignalTarget, IDisposable> Held { get; init; } =
            ImmutableDictionary<SignalTarget, IDisposable>.Empty;
        internal Suppression? CurrentSuppression => !Suppressions.IsEmpty && Suppressions[^1].Enabled
            ? Suppressions[^1] : null;

        internal SignalGraph ForgetSuppressionTarget(SignalTarget target)
        {
            var stack = Suppressions;
            for (var i = 0; i < stack.Count; i++) {
                var entry = stack[i];
                if (entry.Delayed.Contains(target))
                    stack = stack.SetItem(i, entry with { Delayed = entry.Delayed.Remove(target) });
            }
            return this with {
                Held = Held.Remove(target), Suppressions = stack,
                LayerAssignments = target.IsLayer ? LayerAssignments.Remove(target.Id) : LayerAssignments,
            };
        }
    }

    private sealed class Handle(RuntimeUpdates owner) : IDisposable
    {
        public void Dispose() => owner.Release(this);
    }

    public IDisposable SuppressSsdRebuild(SsdRebuildOptions? options = null)
    {
        CheckActive();
        options ??= new();
        if (!Enum.IsDefined(options.OnViolation)) throw new ArgumentOutOfRangeException(nameof(options));
        var handle = new Handle(this);
        var entry = new Suppression(handle, options.AllowManagedWindowOnly, options.OnViolation,
            options.WindowIds?.ToImmutableHashSet(StringComparer.Ordinal),
            options.LayerIds?.ToImmutableHashSet(StringComparer.Ordinal));
        Graph = Graph with { Suppressions = Graph.Suppressions.Add(entry) };
        return handle;
    }

    private void Release(Handle handle)
    {
        CheckActive();
        var stack = Graph.Suppressions;
        var index = stack.FindIndex(entry => entry.Handle == handle);
        if (index < 0) return;
        var entry = stack[index];
        var held = Graph.Held;
        foreach (var (target, owner) in held) {
            // A queued placement refresh must still use the old tree after a
            // short-lived using scope exits. Consume that hold on the next pass.
            if (owner == handle && (target.IsLayer || invalidated?.ContainsKey(target) != true))
                held = held.Remove(target);
        }
        Graph = Graph with { Suppressions = stack.RemoveAt(index), Held = held };
        if (entry.All) RefreshAll();
        else foreach (var target in entry.Delayed) Refresh(target);
    }

    private void RefreshAll()
    {
        (pending ??= new()).RuntimeDirty = true;
        foreach (var id in Graph.Windows.Keys) Refresh(new(id));
        foreach (var id in Layers.Keys) Refresh(new(id, IsLayer: true));
        foreach (var target in Graph.Reads.Keys) Refresh(target);
    }

    private void Refresh(SignalTarget target, string[]? paths = null)
    {
        if (Graph.Held.ContainsKey(target)) Graph = Graph with { Held = Graph.Held.Remove(target) };
        Invalidate(target, paths, decoration: true);
    }

    private bool Suppress(Suppression entry, string scope, SignalTarget? target)
    {
        if (target is { } value) {
            var ids = value.IsLayer ? entry.Layers : entry.Windows;
            if (ids is not null && !ids.Contains(value.Id)) return false;
        } else if (entry.Windows is not null || entry.Layers is not null) return false;

        if (entry.Policy == SsdRebuildPolicy.SuppressUnsafe) return true;
        var id = target?.Id ?? "unknown-signal";
        var key = (scope, id);
        if (!entry.Warned.Contains(key) || entry.Policy == SsdRebuildPolicy.Throw) {
            var message = $"SSD rebuild was suppressed, but {scope} changed for {id}. policy={entry.Policy}";
            if (!entry.Warned.Contains(key)) {
                Console.Error.WriteLine(message);
                entry = entry with { Warned = entry.Warned.Add(key) };
                ReplaceTop(entry);
            }
            if (entry.Policy == SsdRebuildPolicy.Throw) throw new InvalidOperationException(message);
        }
        if (entry.Policy == SsdRebuildPolicy.FallbackLast)
            ReplaceTop(target is { } delayed ? entry with { Delayed = entry.Delayed.Add(delayed) }
                : entry with { All = true });
        return entry.Policy != SsdRebuildPolicy.Fallback;
    }

    private void ReplaceTop(Suppression entry) =>
        Graph = Graph with { Suppressions = Graph.Suppressions.SetItem(Graph.Suppressions.Count - 1, entry) };

    internal WireSurfaceEffect LayerAssignment(Wire.WaylandLayerSnapshot layer, IWindowConfig config)
    {
        var target = new SignalTarget(layer.Id, IsLayer: true);
        if (Graph.Held.ContainsKey(target) && Graph.LayerAssignments.TryGetValue(layer.Id, out var previous))
            return previous;
        BeginRender();
        var result = new WireSurfaceEffect { Id = layer.Id, Effects = EffectSnapshot.Resolve(config.EvaluateLayerEffects(layer)) };
        EndLayerRender(layer.Id);
        Graph = Graph with { LayerAssignments = Graph.LayerAssignments.SetItem(layer.Id, result) };
        return result;
    }

    internal bool HoldingTree(string id)
    {
        var target = new SignalTarget(id);
        if (!Graph.Held.TryGetValue(target, out var handle)) return false;
        if (!Graph.Suppressions.Any(entry => entry.Handle == handle))
            Graph = Graph with { Held = Graph.Held.Remove(target) };
        return true;
    }

    // A managed-only refresh still reads placement and effects. Retain the
    // published tree's subscriptions without re-running any of its delegates.
    internal ReadSet RestoreTreeReads(string id)
    {
        var target = new SignalTarget(id);
        var tree = new ReadSet();
        if (!Graph.Reads.TryGetValue(target, out var previous)) return tree;
        foreach (var source in previous) {
            var scope = Graph.ScopeFor(target, source);
            if (!scope.Decoration) continue;
            if (scope.Nodes is null) reads!.Add(source);
            else foreach (var path in scope.Nodes) {
                tree.Visit(path);
                tree.Add(source);
            }
        }
        return tree;
    }

    private void Hold(SignalTarget target, Suppression entry)
    {
        // An earlier unsuppressed decoration change still has priority.
        if (invalidated?.GetValueOrDefault(target).Decoration == true) return;
        if (Graph.Held.GetValueOrDefault(target) != entry.Handle)
            Graph = Graph with { Held = Graph.Held.SetItem(target, entry.Handle) };
    }

    private void SignalChanged(ISource source)
    {
        if (!Graph.Readers.TryGetValue(source, out var targets)) {
            // Snapshot synchronization and resolved placement are internal writes.
            if (source.IsSnapshot) return;
            if (Graph.CurrentSuppression is { } entry && Suppress(entry, "runtime", null)) return;
            unknownSignalDiagnostics?.Report(source);
            RefreshAll();
            return;
        }
        foreach (var target in targets) {
            var scope = Graph.ScopeFor(target, source);
            if (!scope.Decoration) {
                // No violation: keep the placement fast path even for a config
                // without WindowRenderInputs. Nothing needs flushing on release.
                if ((scope.Placement || scope.Uniforms is not null) && Graph.CurrentSuppression is { } placement &&
                    placement.Windows?.Contains(target.Id) != false && !Graph.Held.ContainsKey(target))
                    Hold(target, placement);
                Invalidate(target, scope.Paths);
                continue;
            }
            if (Graph.CurrentSuppression is not { } active ||
                !Suppress(active, target.IsLayer ? "layer-structure" : scope.Nodes is null ? "window-structure" : "window-node", target)) {
                Refresh(target, scope.Paths);
                continue;
            }
            Hold(target, active);
            if (scope.Effect || scope.Placement || scope.Uniforms is not null)
                Invalidate(target, (scope with { Decoration = false, Nodes = null }).Paths);
        }
    }
}
