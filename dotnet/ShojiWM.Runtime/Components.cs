using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    private long nextMountOrder;

    internal sealed class Instance(long mountOrder)
    {
        internal readonly long MountOrder = mountOrder;
        internal readonly List<object> Slots = [];
        internal readonly List<object> Sources = [];
    }

    internal sealed partial record SignalGraph
    {
        internal ImmutableDictionary<string, Dictionary<string, Instance>> Components { get; init; } =
            ImmutableDictionary<string, Dictionary<string, Instance>>.Empty;
        // Separate from Values so refreshing a computed delegate doesn't invalidate the tree cache.
        internal ImmutableDictionary<object, object> HookValues { get; init; } = ImmutableDictionary<object, object>.Empty;

        internal SignalGraph DropInstances(IEnumerable<Instance> instances)
        {
            var sources = instances.SelectMany(i => i.Sources).ToArray();
            return WithoutSources(sources) with { HookValues = HookValues.RemoveRange(sources) };
        }

        internal SignalGraph WithoutComponents(string id)
        {
            if (!Components.TryGetValue(id, out var previous)) return this;
            var graph = DropInstances(previous.Values);
            foreach (var effect in Slots(previous.Values)) graph = graph.WithoutEffectSubscriptions(effect);
            return graph with { Components = Components.Remove(id) };
        }
    }

    internal sealed class ComponentPass(RuntimeUpdates owner, string id, bool preview)
    {
        internal readonly Dictionary<string, Instance> Next = [];
        internal readonly List<(EffectSlot? Old, EffectSlot New)> Layout = [], Effects = [];

        internal CompositionNode Expand(string path, Component component)
        {
            var previous = preview ? null : owner.Graph.Components.GetValueOrDefault(id)?.GetValueOrDefault(path);
            var next = new Instance(previous?.MountOrder ?? ++owner.nextMountOrder);
            if (!Next.TryAdd(path, next)) throw new InvalidOperationException($"duplicate component path: {path}");
            var hooks = new Hooks(owner, previous, next, this);
            try {
                var node = component.Render(hooks) ?? throw new InvalidOperationException("Component returned no decoration");
                if (previous is not null && next.Slots.Count != previous.Slots.Count)
                    throw new InvalidOperationException("Component hook count changed");
                return node;
            } finally { hooks.Finished = true; }
        }

        internal void Discard() => owner.Graph = owner.Graph.DropInstances(Next.Values);
    }

    internal void FinishComponents(string id, ComponentPass? pass)
    {
        if (Graph.Components.TryGetValue(id, out var previous)) {
            var removed = previous.Where(p => pass?.Next.ContainsKey(p.Key) != true).Select(p => p.Value).ToArray();
            foreach (var effect in Slots(removed)) Retire(effect);
            Graph = Graph.DropInstances(removed);
        }
        if (pass is null) {
            if (Graph.Components.ContainsKey(id)) Graph = Graph with { Components = Graph.Components.Remove(id) };
            return;
        }
        Graph = Graph with { Components = Graph.Components.SetItem(id, pass.Next) };
        foreach (var (old, next) in pass.Layout.Concat(pass.Effects)) {
            if (old is not null) Retire(old);
            StartEffect(next);
            (started ??= []).Add(next);
        }
    }

    private void StartEffect(EffectSlot slot)
    {
        var saved = subscribingEffect;
        subscribingEffect = slot;
        try { slot.Start(); }
        finally { subscribingEffect = saved; }
    }

    internal enum Phase { Layout, Effect, Cleanup }

    internal sealed class EffectSlot(Phase phase, Func<Action?> run, object?[] dependencies)
    {
        internal readonly Phase Kind = phase;
        internal readonly object?[] Dependencies = dependencies;
        private Action? cleanup;
        internal void Start() => cleanup = run();
        internal void Stop()
        {
            var callback = cleanup;
            cleanup = null;
            callback?.Invoke();
        }
    }

    private static IEnumerable<EffectSlot> Slots(IEnumerable<Instance> instances) =>
        // The upstream instance map keeps insertion order across keyed moves.
        instances.OrderBy(instance => instance.MountOrder)
            .SelectMany(instance => instance.Slots.OfType<EffectSlot>());

    // Close and disable are final. A faulty cleanup must not skip later callbacks.
    internal void UnmountComponents(string? id = null)
    {
        List<Exception>? errors = null;
        foreach (var (window, tree) in Graph.Components) {
            if (id is not null && window != id) continue;
            foreach (var effect in Slots(tree.Values)) {
                try { effect.Stop(); }
                catch (Exception error) { (errors ??= []).Add(error); }
            }
        }
        if (errors is not null) throw new AggregateException(errors);
    }

    // Effects run inside the update scope so writes reach this frame's dirty list.
    // Keep their inverse operations until the native result has also been encoded.
    private List<EffectSlot>? started, retired;
    internal bool PublishingComponents;
    private bool awaitingEncoding;
    private void Retire(EffectSlot slot)
    {
        (retired ??= []).Add(slot);
        slot.Stop();
        Graph = Graph.WithoutEffectSubscriptions(slot);
    }

    internal void AcceptComponents()
    {
        started = retired = null;
        awaitingEncoding = false;
    }

    internal void RejectEncoding(SignalGraph previous)
    {
        if (!awaitingEncoding) return;
        using var scope = Begin();
        RevertComponents(previous);
    }

    private void RevertComponents(SignalGraph previous)
    {
        if (started is null && retired is null) return;
        if (started is not null)
            for (var i = started.Count - 1; i >= 0; i--) TryRestore(started[i].Stop);
        Graph = previous;
        if (retired is not null)
            foreach (var slot in retired)
                if (slot.Kind != Phase.Cleanup) TryRestore(() => StartEffect(slot));
        AcceptComponents();

        static void TryRestore(Action callback)
        {
            try { callback(); }
            catch (Exception error) { Console.Error.WriteLine($"ShojiWM component rollback: {error}"); }
        }
    }

    private sealed class ComponentComputed<T>(RuntimeUpdates owner) : IReadOnlySignal<T>
    {
        private IReadOnlySignal<T> Signal => (IReadOnlySignal<T>?)owner.Graph.HookValues.GetValueOrDefault(this)
            ?? throw new ObjectDisposedException("Component");
        public T Value => Signal.Value;
        public T Peek() => Signal.Peek();
        public IDisposable Subscribe(Action listener) => Signal.Subscribe(listener);
    }

    private sealed record Memo<T>(T Value, object?[] Dependencies);

    private sealed class Hooks(RuntimeUpdates owner, Instance? previous, Instance next, ComponentPass pass) : IComponentContext
    {
        internal bool Finished;

        private T? Prior<T>() where T : class
        {
            if (Finished) throw new InvalidOperationException("Hooks require an active component render");
            if (previous is null) return null;
            if (next.Slots.Count >= previous.Slots.Count || previous.Slots[next.Slots.Count] is not T slot)
                throw new InvalidOperationException("Component hook order changed");
            return slot;
        }

        private T Save<T>(T slot) where T : class
        {
            next.Slots.Add(slot);
            return slot;
        }

        public ISignal<T> UseState<T>(T initial) => UseState<T>(() => initial);
        public ISignal<T> UseState<T>(Func<T> initialize)
        {
            var signal = Prior<Source<T>>() ?? new Source<T>(owner, initialize(), component: true);
            next.Sources.Add(signal);
            owner.Graph = owner.Graph with { HookValues = owner.Graph.HookValues.SetItem(signal, signal) };
            return Save(signal);
        }

        public IReadOnlySignal<T> UseComputed<T>(Func<T> compute)
        {
            var signal = Prior<ComponentComputed<T>>() ?? new ComponentComputed<T>(owner);
            next.Sources.Add(signal);
            owner.Graph = owner.Graph with { HookValues = owner.Graph.HookValues.SetItem(signal, new Derived<T>(owner, compute, signal)) };
            return Save(signal);
        }

        public ComponentRef<T> UseRef<T>(T initial) => Save(Prior<ComponentRef<T>>() ?? new(initial));

        public void UseLayoutEffect(Func<Action?> run, params object?[] dependencies) => Queue(Phase.Layout, run, dependencies);
        public void UseEffect(Func<Action?> run, params object?[] dependencies) => Queue(Phase.Effect, run, dependencies);
        public void OnCleanup(Action cleanup) => Queue(Phase.Cleanup, () => cleanup, []);

        private static bool SameDependencies(object?[] previous, object?[] next)
        {
            if (previous.Length != next.Length) return false;
            for (var i = 0; i < previous.Length; i++) {
                var left = previous[i];
                var right = next[i];
                if (ReferenceEquals(left, right)) continue;
                if (left is null || right is null) return false;
                var type = left.GetType();
                if (type != right.GetType() || (!type.IsValueType && left is not string) ||
                    !SignalValuesEqual<object?>(left, right)) return false;
            }
            return true;
        }

        private void Queue(Phase phase, Func<Action?> run, object?[] dependencies)
        {
            var old = Prior<EffectSlot>();
            if (old is not null && old.Kind != phase) throw new InvalidOperationException("Component hook order changed");
            if (phase != Phase.Cleanup && old is not null && SameDependencies(old.Dependencies, dependencies)) {
                Save(old);
                return;
            }
            var slot = Save(new EffectSlot(phase, run, [.. dependencies]));
            (phase == Phase.Layout ? pass.Layout : pass.Effects).Add((old, slot));
        }

        public T UseMemo<T>(Func<T> compute, params object?[] dependencies)
        {
            var memo = Prior<Memo<T>>();
            if (memo is null || !SameDependencies(memo.Dependencies, dependencies))
                memo = new(compute(), [.. dependencies]);
            return Save(memo).Value;
        }
    }
}
