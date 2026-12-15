using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : ISignals
{
    // Layer and window IDs are independent, even when their text is identical.
    internal readonly record struct SignalTarget(string Id, bool IsLayer = false);

    // Replacing one graph on commit also rolls back subscriptions and dynamic
    // dependencies when a callback or native encoding fails.
    internal sealed record SignalGraph
    {
        internal ImmutableDictionary<object, object?> Values { get; init; } = ImmutableDictionary<object, object?>.Empty;
        internal ImmutableDictionary<object, Action> Listeners { get; init; } = ImmutableDictionary<object, Action>.Empty;
        internal ImmutableDictionary<SignalTarget, ImmutableHashSet<object>> Reads { get; init; } = ImmutableDictionary<SignalTarget, ImmutableHashSet<object>>.Empty;
        internal ImmutableDictionary<object, ImmutableHashSet<SignalTarget>> Readers { get; init; } = ImmutableDictionary<object, ImmutableHashSet<SignalTarget>>.Empty;
        internal ImmutableDictionary<(string Window, string Key), object> Local { get; init; } = ImmutableDictionary<(string, string), object>.Empty;

        internal SignalGraph WithReads(SignalTarget id, ImmutableHashSet<object> next)
        {
            var previous = Reads.GetValueOrDefault(id, ImmutableHashSet<object>.Empty);
            if (previous.SetEquals(next)) return this;
            var readers = Readers;
            foreach (var source in previous.Except(next)) {
                var remaining = readers[source].Remove(id);
                readers = remaining.IsEmpty ? readers.Remove(source) : readers.SetItem(source, remaining);
            }
            foreach (var source in next.Except(previous)) {
                var ids = readers.GetValueOrDefault(source, ImmutableHashSet<SignalTarget>.Empty);
                readers = readers.SetItem(source, ids.Add(id));
            }
            return this with {
                Reads = next.IsEmpty ? Reads.Remove(id) : Reads.SetItem(id, next),
                Readers = readers
            };
        }

        internal SignalGraph WithoutWindow(string id)
        {
            var keys = Local.Keys.Where(k => k.Window == id).ToArray();
            var sources = keys.Select(k => Local[k]).ToArray();
            return WithReads(new(id), ImmutableHashSet<object>.Empty) with {
                Local = Local.RemoveRange(keys),
                Values = Values.RemoveRange(sources),
                Listeners = Listeners.RemoveRange(sources)
            };
        }
    }

    private SignalGraph? graph;
    private SignalGraph Graph { get => graph ?? Committed.Signals; set => graph = value; }
    private HashSet<object>? reads;
    private HashSet<SignalTarget>? invalidated;

    private sealed class Source<T>(RuntimeUpdates owner, T initial) : ISignal<T>
    {
        public T Value
        {
            get {
                owner.reads?.Add(this);
                return Peek();
            }
            set {
                owner.CheckActive();
                if (EqualityComparer<T>.Default.Equals(Peek(), value)) return;
                var graph = owner.Graph;
                owner.Graph = graph with { Values = graph.Values.SetItem(this, value) };
                if (graph.Readers.TryGetValue(this, out var targets))
                    (owner.invalidated ??= []).UnionWith(targets);
                if (graph.Listeners.TryGetValue(this, out var listener)) listener();
            }
        }

        public T Peek() => owner.Graph.Values.TryGetValue(this, out var value) ? (T)value! : initial;
        public void Update(Func<T, T> update) => Value = update(Peek());
        public event Action Changed
        {
            add => owner.Listen(this, value, true);
            remove => owner.Listen(this, value, false);
        }
    }

    private void Listen(object source, Action callback, bool add)
    {
        CheckActive();
        var listeners = Graph.Listeners;
        listeners.TryGetValue(source, out var current);
        var next = add ? current + callback : current - callback;
        Graph = Graph with { Listeners = next is null ? listeners.Remove(source) : listeners.SetItem(source, next) };
    }

    private sealed class Derived<T>(RuntimeUpdates owner, Func<T> compute) : IReadOnlySignal<T>
    {
        public T Value => compute();
        public T Peek()
        {
            var saved = owner.reads;
            owner.reads = null;
            try { return compute(); }
            finally { owner.reads = saved; }
        }
    }

    public ISignal<T> Create<T>(T initial)
    {
        CheckActive();
        return new Source<T>(this, initial);
    }

    public IReadOnlySignal<T> Computed<T>(Func<T> compute)
    {
        CheckActive();
        ArgumentNullException.ThrowIfNull(compute);
        return new Derived<T>(this, compute);
    }

    public ISignal<T> WindowState<T>(WaylandWindow window, string key, Func<T> initialize)
    {
        CheckActive();
        ArgumentException.ThrowIfNullOrEmpty(key);
        var id = (window.Id, key);
        if (Graph.Local.TryGetValue(id, out var signal))
            return signal as ISignal<T> ?? throw new InvalidOperationException($"Window state '{key}' has a different type");
        var result = Create(initialize());
        Graph = Graph with { Local = Graph.Local.Add(id, result) };
        return result;
    }

    internal void ClearSignals() => Committed = Committed with { Signals = new() };

    internal void BeginRender() => reads = [];

    internal void EndRender(string id) => EndRender(new SignalTarget(id));
    internal void EndLayerRender(string id) => EndRender(new SignalTarget(id, IsLayer: true));

    private void EndRender(SignalTarget id)
    {
        // Recompute the read set on every successful render, including branches
        // which no longer read any signals.
        Graph = Graph.WithReads(id, reads!.ToImmutableHashSet());
        invalidated?.Remove(id);
        reads = null;
    }

    internal void ForgetWindow(string id)
    {
        Graph = Graph.WithoutWindow(id);
        invalidated?.Remove(new(id));
    }

    internal void ForgetLayer(string id)
    {
        var target = new SignalTarget(id, IsLayer: true);
        Graph = Graph.WithReads(target, ImmutableHashSet<object>.Empty);
        invalidated?.Remove(target);
    }

    internal void ReleaseClosedWindow(string id) =>
        Committed = Committed with { Signals = Committed.Signals.WithoutWindow(id) };
}
