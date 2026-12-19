using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : ISignals, IWindowStateStore
{
    // Layer and window IDs are independent, even when their text is identical.
    internal readonly record struct SignalTarget(string Id, bool IsLayer = false);

    // Keep overlapping reads separate until we decide which updates to deliver.
    internal readonly record struct SourceScope(bool Decoration, bool Placement, bool Effect, string[]? Nodes, string[]? Uniforms = null)
    {
        internal static readonly SourceScope Structure = new(true, false, false, null);
        internal string[]? Paths {
            get {
                if (Effect || (Decoration && Nodes is null)) return null;
                if (Placement) return Decoration || Uniforms is not null ? null : [];
                if (Nodes is null) return Uniforms;
                return Uniforms is null ? Nodes : Nodes.Union(Uniforms).ToArray();
            }
        }
    }

    internal readonly record struct SignalValue(ulong Version, object? Value);
    // Never reuse a version from an aborted transaction.
    private ulong nextVersion;

    // Replacing one graph on commit also rolls back subscriptions and dynamic
    // dependencies when a callback or native encoding fails.
    internal sealed partial record SignalGraph
    {
        internal ImmutableDictionary<object, SignalValue> Values { get; init; } = ImmutableDictionary<object, SignalValue>.Empty;
        internal ImmutableDictionary<Action, ImmutableHashSet<object>> Effects { get; init; } = ImmutableDictionary<Action, ImmutableHashSet<object>>.Empty;
        internal ImmutableDictionary<object, Action> Listeners { get; init; } = ImmutableDictionary<object, Action>.Empty;
        internal ImmutableDictionary<SignalTarget, ImmutableHashSet<object>> Reads { get; init; } = ImmutableDictionary<SignalTarget, ImmutableHashSet<object>>.Empty;
        internal ImmutableDictionary<object, ImmutableHashSet<SignalTarget>> Readers { get; init; } = ImmutableDictionary<object, ImmutableHashSet<SignalTarget>>.Empty;
        internal ImmutableDictionary<string, LayerSignals> LayerSources { get; init; } = ImmutableDictionary<string, LayerSignals>.Empty;
        internal ImmutableDictionary<string, WindowSignals> Windows { get; init; } = ImmutableDictionary<string, WindowSignals>.Empty;
        internal ImmutableDictionary<(string Window, object Key), object> Local { get; init; } = ImmutableDictionary<(string, object), object>.Empty;

        internal ImmutableDictionary<SignalTarget, ImmutableDictionary<object, SourceScope>> Scopes { get; init; } =
            ImmutableDictionary<SignalTarget, ImmutableDictionary<object, SourceScope>>.Empty;

        internal SourceScope ScopeFor(SignalTarget target, object source) =>
            Scopes.GetValueOrDefault(target)?.GetValueOrDefault(source, SourceScope.Structure) ?? SourceScope.Structure;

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
                Scopes = next.IsEmpty ? Scopes.Remove(id) : Scopes,
                Readers = readers
            };
        }

        internal SignalGraph WithoutTarget(SignalTarget removed)
        {
            var keys = Local.Keys.Where(k => !removed.IsLayer && k.Window == removed.Id).ToArray();
            var tracks = Tracks.Keys.Where(k => k.Target == removed).ToArray();
            var sources = keys.Select(k => Local[k])
                .Concat((removed.IsLayer ? LayerSources.GetValueOrDefault(removed.Id)?.Sources
                    : Windows.GetValueOrDefault(removed.Id)?.Sources) ?? [])
                .Concat(tracks.Select(k => Tracks[k].Source))
                .Concat(tracks.Select(k => Tracks[k])).ToArray();
            var graph = WithReads(removed, ImmutableHashSet<object>.Empty).ForgetSuppressionTarget(removed);
            if (!removed.IsLayer) graph = graph.WithoutComponents(removed.Id);
            if (!removed.IsLayer)
                foreach (var stack in Stacks.Keys)
                    graph = graph.WithoutStackEntry(stack, removed.Id);
            foreach (var track in tracks) graph = graph.WithoutTimeline(Tracks[track].Id);
            return graph.WithoutSources(sources) with {
                LayerSources = removed.IsLayer ? LayerSources.Remove(removed.Id) : LayerSources,
                Windows = removed.IsLayer ? Windows : Windows.Remove(removed.Id),
                Controllers = Controllers.Remove(removed),
                Tracks = Tracks.RemoveRange(tracks),
                Local = Local.RemoveRange(keys),
                PendingActions = removed.IsLayer ? PendingActions
                    : PendingActions.RemoveAll(action => action.WindowId == removed.Id),
                WindowOrder = removed.IsLayer ? WindowOrder : WindowOrder.Remove(removed.Id),
            };
        }

        internal SignalGraph WithoutSources(object[] sources)
        {
            var graph = WithoutSubscriptions(sources);
            var effects = Effects;
            if (sources.Length > 0) {
                // Other windows or layers may have read these signals.
                var targets = new HashSet<SignalTarget>();
                foreach (var source in sources)
                    if (graph.Readers.TryGetValue(source, out var readers)) targets.UnionWith(readers);
                foreach (var target in targets) {
                    graph = graph.WithReads(target, graph.Reads[target].Except(sources));
                    if (graph.Scopes.TryGetValue(target, out var scopes))
                        graph = graph with { Scopes = graph.Scopes.SetItem(target, scopes.RemoveRange(sources)) };
                }
                foreach (var (run, inputs) in Effects) {
                    var remaining = inputs.Except(sources);
                    effects = remaining.IsEmpty ? effects.Remove(run) : effects.SetItem(run, remaining);
                }
            }
            return graph with {
                Effects = effects,
                Values = Values.RemoveRange(sources),
                Listeners = graph.Listeners.RemoveRange(sources)
            };
        }
    }

    private SignalGraph? graph;
    private SignalGraph Graph { get => graph ?? Committed.Signals; set => graph = value; }
    internal sealed class ReadSet
    {
        internal HashSet<object> Sources { get; } = [];
        internal Dictionary<object, HashSet<string>>? Nodes { get; private set; }
        private string? path;

        internal void Visit(string node) => path = node;
        internal void Add(object source)
        {
            Sources.Add(source);
            if (path is null) return;
            Nodes ??= [];
            if (!Nodes.TryGetValue(source, out var paths)) Nodes[source] = paths = [];
            paths.Add(path);
        }
    }

    private ReadSet? reads;
    private readonly record struct PendingInvalidation(HashSet<string>? Paths, bool Decoration);
    private Dictionary<SignalTarget, PendingInvalidation>? invalidated;

    internal bool PlacementOnly(string id) =>
        invalidated?.GetValueOrDefault(new(id)) is { Paths.Count: 0, Decoration: false };

    private void Invalidate(SignalTarget target, string[]? paths = null, bool decoration = false)
    {
        invalidated ??= [];
        if (!invalidated.TryGetValue(target, out var previous)) {
            invalidated[target] = new(paths is null ? null : [.. paths], decoration);
            return;
        }
        var merged = previous.Paths;
        if (merged is not null) {
            // Mixed placement and decoration writes require a full refresh.
            if (paths is null || (paths.Length == 0) != (merged.Count == 0)) merged = null;
            else merged.UnionWith(paths);
        }
        invalidated[target] = new(merged, previous.Decoration || decoration);
    }

    private interface ISource
    {
        Func<bool>? IsCurrent { set; }
        bool IsSnapshot { get; set; }
        void CheckSubscription();
    }

    // The graph is transactional. A source retired by an aborted close must
    // become usable again when the previous graph is restored.
    private void ScopeSources(IEnumerable<object> sources, Func<bool> isCurrent, bool snapshot = false)
    {
        foreach (ISource source in sources) {
            source.IsCurrent = isCurrent;
            source.IsSnapshot = snapshot;
        }
    }

    private static void CheckSubscriptions(IEnumerable<object> sources)
    {
        foreach (ISource source in sources) source.CheckSubscription();
    }

    private static bool SignalValuesEqual<T>(T left, T right)
    {
        // Default equality already coalesces NaNs. Object.is additionally
        // distinguishes the two zeros, including in nullable and boxed signals.
        if (!EqualityComparer<T>.Default.Equals(left, right)) return false;
        if (left is double d && d == 0 && right is double otherDouble)
            return double.IsNegative(d) == double.IsNegative(otherDouble);
        if (left is float f && f == 0 && right is float otherFloat)
            return float.IsNegative(f) == float.IsNegative(otherFloat);
        if (left is Half h && h == Half.Zero && right is Half otherHalf)
            return Half.IsNegative(h) == Half.IsNegative(otherHalf);
        return true;
    }

    private sealed class Source<T>(RuntimeUpdates owner, T initial, bool component = false,
        (string Window, object Key)? local = null) : ISignal<T>, ISource
    {
        public Func<bool>? IsCurrent { private get; set; }
        public bool IsSnapshot { get; set; }
        public void CheckSubscription()
        {
            CheckMounted();
            if (IsCurrent?.Invoke() == false) throw new ObjectDisposedException("Signal");
        }

        public T Value
        {
            get {
                owner.reads?.Add(this);
                return Peek();
            }
            set {
                owner.CheckActive();
                CheckMounted();
                if (SignalValuesEqual(Peek(), value)) return;
                var graph = owner.Graph;
                owner.Graph = graph with { Values = graph.Values.SetItem(this, new(++owner.nextVersion, value)) };
                owner.SignalChanged(this);
                owner.Notify(this);
                if (graph.Listeners.TryGetValue(this, out var listener)) listener();
            }
        }

        public T Peek() => owner.Graph.Values.TryGetValue(this, out var value) ? (T)value.Value! : initial;
        private void CheckMounted()
        {
            if (local is { } key && owner.Graph.Local.GetValueOrDefault(key) != this)
                throw new ObjectDisposedException(nameof(WaylandWindow));
            if (component && !owner.Graph.HookValues.ContainsKey(this))
                throw new ObjectDisposedException("Component");
        }
        public void Update(Func<T, T> update)
        {
            // Reject expired handles before running user code, including its side effects.
            owner.CheckActive();
            CheckMounted();
            Value = update(Peek());
        }
        public IDisposable Subscribe(Action listener)
        {
            CheckSubscription();
            return owner.Subscribe(this, listener);
        }
        public event Action Changed
        {
            add { CheckSubscription(); owner.Listen(this, value, true); }
            remove => owner.Listen(this, value, false);
        }
    }

    private void Listen(object source, Action callback, bool add)
    {
        CheckActive();
        Graph = Graph.WithListener(source, callback, add);
    }

    // A published result holds only the value and source versions. Keeping the
    // evaluation delegate here would retain earlier render passes and handlers.
    internal sealed class Tracked<T>(T value, (object Source, ulong Version)[]? dependencies)
    {
        internal T Value => value;
        internal IEnumerable<object> Inputs => dependencies?.Select(d => d.Source) ?? [];

        internal string[] ChangedNodes(RuntimeUpdates owner, ReadSet reads)
        {
            if (dependencies is null || reads.Nodes is null) return [];
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (source, version) in dependencies) {
                if (owner.Graph.Values.GetValueOrDefault(source).Version == version) continue;
                if (!reads.Nodes.TryGetValue(source, out var nodes)) return [];
                paths.UnionWith(nodes);
            }
            return paths.ToArray();
        }

        internal bool TryReuse(RuntimeUpdates owner, bool subscribe = true)
        {
            if (dependencies is null) return false;
            var values = owner.Graph.Values;
            foreach (var (source, version) in dependencies)
                if (values.GetValueOrDefault(source).Version != version) return false;
            if (subscribe && owner.reads is { } subscriber)
                foreach (var (source, _) in dependencies) subscriber.Add(source);
            return true;
        }
    }

    internal Tracked<T> Track<T>(Func<T> compute, bool subscribe = true, ReadSet? capture = null)
    {
        var values = Graph.Values;
        var saved = reads;
        var inputs = (reads = capture ?? new()).Sources;
        try {
            var result = compute();
            if (subscribe && saved is not null)
                foreach (var source in inputs) saved.Add(source);
            // A write during computation can invalidate an earlier read.
            return new(result, ReferenceEquals(values, Graph.Values)
                ? inputs.Select(source => (source, values.GetValueOrDefault(source).Version)).ToArray()
                : null);
        } finally {
            reads = saved;
        }
    }

    private sealed class Derived<T>(RuntimeUpdates owner, Func<T> compute, object? identity = null) : IReadOnlySignal<T>
    {
        private Tracked<T>? cached;
        private bool computing;

        public T Value => Read(true);
        public T Peek() => Read(false);

        public IDisposable Subscribe(Action listener)
        {
            var signal = identity ?? this;
            if (cached is not null) CheckSubscriptions(cached.Inputs);
            var subscription = owner.Subscribe(signal, listener);
            if (cached is not null && !owner.Graph.Observations.ContainsKey(signal))
                owner.ObserveComputed(signal, cached, notify: false);
            return subscription;
        }

        private T Read(bool subscribe)
        {
            if (computing) throw new InvalidOperationException("Circular computed signal");
            var signal = identity ?? this;
            var reuse = cached is not null && cached.TryReuse(owner, subscribe);
            if (!reuse) {
                computing = true;
                try { cached = owner.Track(compute, subscribe); }
                finally { computing = false; }
            }
            var result = cached!;
            owner.ObserveComputed(signal, result, notify: true, reused: reuse);
            return result.Value;
        }
    }

    // Each render builds a fresh map. Failed publication keeps the previous
    // map, and removed paths release their children and captured callbacks.
    internal sealed class Regions(RuntimeUpdates owner)
    {
        private readonly Dictionary<string, (Reactive Binding, Tracked<IReadOnlyList<CompositionNode>> Value)> entries = [];

        internal IReadOnlyList<CompositionNode> Resolve(string path, Reactive binding, Regions? previous)
        {
            if (previous is not null && previous.entries.TryGetValue(path, out var prior)
                && prior.Binding.Render.Method == binding.Render.Method
                && Equals(prior.Binding.Inputs, binding.Inputs) && prior.Value.TryReuse(owner)) {
                entries.Add(path, prior);
                return prior.Value.Value;
            }
            var next = owner.Track(binding.Render);
            entries.Add(path, (binding, next));
            return next.Value;
        }
    }

    private sealed class SignalEffect(RuntimeUpdates owner, Action run) : IDisposable
    {
        private bool running;

        internal void Start()
        {
            owner.Graph = owner.Graph with { Effects = owner.Graph.Effects.Add(Run, []) };
            try { Run(); }
            catch {
                Dispose();
                throw;
            }
        }

        private void Run()
        {
            // A listener snapshot may still contain an already disposed effect.
            if (running || !owner.Graph.Effects.ContainsKey(Run)) return;
            var saved = owner.reads;
            var inputs = (owner.reads = new()).Sources;
            running = true;
            try { run(); }
            finally {
                running = false;
                owner.reads = saved;
            }
            if (!owner.Graph.Effects.TryGetValue(Run, out var previous)) return;
            CheckSubscriptions(inputs);
            var next = inputs.ToImmutableHashSet();
            foreach (var source in previous.Except(next)) owner.Listen(source, Run, false);
            foreach (var source in next.Except(previous)) owner.Listen(source, Run, true);
            var effects = owner.Graph.Effects;
            owner.Graph = owner.Graph with { Effects = next.IsEmpty ? effects.Remove(Run) : effects.SetItem(Run, next) };
        }

        public void Dispose()
        {
            owner.CheckActive();
            if (!owner.Graph.Effects.TryGetValue(Run, out var inputs)) return;
            foreach (var source in inputs) owner.Listen(source, Run, false);
            owner.Graph = owner.Graph with { Effects = owner.Graph.Effects.Remove(Run) };
        }
    }

    public IDisposable Effect(Action run)
    {
        CheckActive();
        ArgumentNullException.ThrowIfNull(run);
        var effect = new SignalEffect(this, run);
        effect.Start();
        return effect;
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
        ArgumentNullException.ThrowIfNull(initialize);
        return LocalState(window, key, initialize);
    }

    ISignal<T> IWindowStateStore.Get<T>(WaylandWindow window, WindowStateKey<T> key)
    {
        CheckActive();
        return LocalState<T>(window, key);
    }

    private readonly HashSet<(string Window, object Key)> initializing = [];

    private ISignal<T> LocalState<T>(WaylandWindow window, object key, Func<T>? initialize = null)
    {
        window.Signals.EnsureCurrent();
        var id = (window.Id, key);
        if (Graph.Local.TryGetValue(id, out var signal))
            return signal as ISignal<T> ?? throw new InvalidOperationException($"Window state '{key}' has a different type");
        if (!initializing.Add(id)) throw new InvalidOperationException($"Circular window state initializer '{key}'");
        try {
            var initial = key is WindowStateKey<T> typed ? typed.Initialize(window) : initialize!();
            var result = new Source<T>(this, initial, local: id);
            Graph = Graph with { Local = Graph.Local.Add(id, result) };
            return result;
        } finally { initializing.Remove(id); }
    }

    internal WindowSignals ObserveSignals(Wire.WaylandWindowSnapshot snapshot)
    {
        if (Graph.Windows.TryGetValue(snapshot.Id, out var signals)) {
            signals.Update(snapshot);
            return signals;
        }
        var id = snapshot.Id;
        signals = new(snapshot, this, current => Graph.Windows.GetValueOrDefault(id) == current);
        ScopeSources(signals.Sources, () => Graph.Windows.GetValueOrDefault(id) == signals, snapshot: true);
        var graph = Graph;
        Graph = graph with {
            Windows = graph.Windows.Add(id, signals),
            WindowOrder = graph.WindowOrder.Add(id, graph.NextWindowOrder),
            NextWindowOrder = checked(graph.NextWindowOrder + 1),
        };
        return signals;
    }

    internal WindowTransformSettings? PreviewTransform(string id) => Graph.Windows.GetValueOrDefault(id)?.Transform;

    internal void ClearSignals() => Committed = Committed with { Signals = new() };

    internal void BeginRender() => reads = new();

    internal T Capture<T>(ReadSet capture, Func<T> compute)
    {
        var saved = reads;
        reads = capture;
        try { return compute(); }
        finally { reads = saved; }
    }

    internal void EndRender(string id, ReadSet tree, ReadSet? placement, ReadSet? effects = null, ReadSet? uniforms = null)
    {
        var target = new SignalTarget(id);
        var root = reads!.Sources;
        var scopes = ImmutableDictionary.CreateBuilder<object, SourceScope>();
        foreach (var source in tree.Sources) {
            if (root.Contains(source)) continue;
            var paths = tree.Nodes?.GetValueOrDefault(source);
            scopes[source] = new(true, false, false, paths?.ToArray());
        }
        if (placement is not null)
            foreach (var source in placement.Sources)
                scopes[source] = Scope(source) with { Placement = true };
        if (effects is not null)
            foreach (var source in effects.Sources)
                scopes[source] = Scope(source) with { Effect = true };
        if (uniforms?.Nodes is { } bindings)
            foreach (var (source, paths) in bindings)
                scopes[source] = Scope(source) with { Uniforms = paths.ToArray() };
        root.UnionWith(scopes.Keys);
        EndRender(target);
        Graph = Graph with { Scopes = scopes.Count == 0 ? Graph.Scopes.Remove(target)
            : Graph.Scopes.SetItem(target, scopes.ToImmutable()) };

        SourceScope Scope(object source) => scopes.TryGetValue(source, out var scope)
            ? scope : root.Contains(source) ? SourceScope.Structure : default;
    }

    internal void EndRender(string id) => EndRender(new SignalTarget(id));
    internal void EndLayerRender(string id) => EndRender(new SignalTarget(id, IsLayer: true));

    private void EndRender(SignalTarget id)
    {
        // Recompute the read set on every successful render, including branches
        // which no longer read any signals.
        Graph = Graph.WithReads(id, reads!.Sources.ToImmutableHashSet());
        invalidated?.Remove(id);
        reads = null;
    }

    internal void ForgetWindow(string id)
    {
        Graph = Graph.WithoutTarget(new(id));
        invalidated?.Remove(new(id));
    }

    internal void ForgetLayer(string id)
    {
        var target = new SignalTarget(id, IsLayer: true);
        Graph = Graph.WithoutTarget(target);
        invalidated?.Remove(target);
    }

    internal void ReleaseClosedWindow(string id) =>
        Committed = Committed with { Signals = Committed.Signals.WithoutTarget(new(id)) };
}
