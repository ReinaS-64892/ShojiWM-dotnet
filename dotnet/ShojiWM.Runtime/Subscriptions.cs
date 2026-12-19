using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed class Subscription(RuntimeUpdates owner, object signal, Action listener) : IDisposable
    {
        internal readonly Action Listener = listener;
        internal readonly EffectSlot? Effect = owner.subscribingEffect;

        public void Dispose()
        {
            owner.CheckActive();
            var graph = owner.Graph;
            if (!graph.Subscriptions.TryGetValue(signal, out var current)) return;
            var remaining = current.Remove(this);
            owner.Graph = remaining.IsEmpty ? graph.Unsubscribe(signal)
                : graph with { Subscriptions = graph.Subscriptions.SetItem(signal, remaining) };
        }
    }

    internal sealed record Observation(object? Value, ImmutableHashSet<object> Inputs, Action Invalidate, bool Dirty = false);

    internal sealed partial record SignalGraph
    {
        internal ImmutableDictionary<object, ImmutableList<Subscription>> Subscriptions { get; init; } =
            ImmutableDictionary<object, ImmutableList<Subscription>>.Empty;
        internal ImmutableDictionary<object, Observation> Observations { get; init; } =
            ImmutableDictionary<object, Observation>.Empty;

        internal SignalGraph WithListener(object source, Action callback, bool add)
        {
            Listeners.TryGetValue(source, out var current);
            var next = add ? current + callback : current - callback;
            return this with { Listeners = next is null ? Listeners.Remove(source) : Listeners.SetItem(source, next) };
        }

        internal SignalGraph Unsubscribe(object signal)
        {
            var graph = this;
            if (Observations.TryGetValue(signal, out var observation))
                foreach (var input in observation.Inputs)
                    graph = graph.WithListener(input, observation.Invalidate, false);
            return graph with { Subscriptions = Subscriptions.Remove(signal), Observations = Observations.Remove(signal) };
        }

        // A failed publication restores the original handles even if re-running
        // the effect produced a different cleanup closure. Retire by slot too.
        internal SignalGraph WithoutEffectSubscriptions(EffectSlot effect)
        {
            var graph = this;
            foreach (var (signal, current) in Subscriptions) {
                var remaining = current.RemoveAll(s => ReferenceEquals(s.Effect, effect));
                if (remaining.Count == current.Count) continue;
                graph = remaining.IsEmpty ? graph.Unsubscribe(signal)
                    : graph with { Subscriptions = graph.Subscriptions.SetItem(signal, remaining) };
            }
            return graph;
        }

        internal SignalGraph WithoutSubscriptions(object[] sources)
        {
            if (sources.Length == 0 || Subscriptions.IsEmpty) return this;
            var graph = this;
            foreach (var source in sources)
                if (Subscriptions.ContainsKey(source)) graph = graph.Unsubscribe(source);
            foreach (var (signal, observation) in graph.Observations) {
                if (!observation.Inputs.Overlaps(sources)) continue;
                var remaining = observation.Inputs.Except(sources);
                graph = remaining.IsEmpty ? graph.Unsubscribe(signal) : graph with {
                    Observations = graph.Observations.SetItem(signal, observation with { Inputs = remaining })
                };
            }
            return graph;
        }
    }

    private EffectSlot? subscribingEffect;

    private IDisposable Subscribe(object signal, Action listener)
    {
        CheckActive();
        ArgumentNullException.ThrowIfNull(listener);
        var current = Graph.Subscriptions.GetValueOrDefault(signal, []);
        foreach (var subscription in current)
            if (subscription.Listener == listener) return subscription;
        var next = new Subscription(this, signal, listener);
        Graph = Graph with { Subscriptions = Graph.Subscriptions.SetItem(signal, current.Add(next)) };
        return next;
    }

    private void Notify(object signal)
    {
        // The immutable list is the snapshot for this write, even for reentrant changes.
        if (Graph.Subscriptions.TryGetValue(signal, out var current))
            foreach (var subscription in current) subscription.Listener();
    }

    private void InvalidateComputed(object signal)
    {
        if (Graph.Observations.GetValueOrDefault(signal) is not { Dirty: false } observation) return;
        Graph = Graph with { Observations = Graph.Observations.SetItem(signal, observation with { Dirty = true }) };
        Notify(signal);
    }

    // Computed subscriptions attach lazily. A dirty notification coalesces writes
    // until the next read, which can also notify if the computed value changed.
    private void ObserveComputed<T>(object signal, Tracked<T> result, bool notify, bool reused = false)
    {
        if (!active || !Graph.Subscriptions.ContainsKey(signal)) return;
        var previous = Graph.Observations.GetValueOrDefault(signal);
        if (reused && previous is { Dirty: false }) return;
        var invalidate = previous?.Invalidate ?? (() => InvalidateComputed(signal));
        var inputs = result.Inputs.ToImmutableHashSet();
        CheckSubscriptions(inputs);
        var old = previous?.Inputs ?? ImmutableHashSet<object>.Empty;
        foreach (var source in old.Except(inputs)) Listen(source, invalidate, false);
        foreach (var source in inputs.Except(old)) Listen(source, invalidate, true);
        // Attaching to a cached computation must preserve an invalidation that
        // happened before subscription. Further writes coalesce until a read.
        var dirty = !notify && !result.TryReuse(this, subscribe: false);
        Graph = Graph with { Observations = Graph.Observations.SetItem(signal, new(result.Value, inputs, invalidate, dirty)) };
        if (notify && (previous is null || !SignalValuesEqual((T)previous.Value!, result.Value)))
            Notify(signal);
    }
}
