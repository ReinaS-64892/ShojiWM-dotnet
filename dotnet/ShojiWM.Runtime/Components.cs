using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed class Instance
    {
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

        internal SignalGraph WithoutComponents(string id) => Components.TryGetValue(id, out var previous)
            ? DropInstances(previous.Values) with { Components = Components.Remove(id) } : this;
    }

    internal sealed class ComponentPass(RuntimeUpdates owner, string id, bool preview)
    {
        internal readonly Dictionary<string, Instance> Next = [];

        internal CompositionNode Expand(string path, Component component)
        {
            var previous = preview ? null : owner.Graph.Components.GetValueOrDefault(id)?.GetValueOrDefault(path);
            var next = new Instance();
            if (!Next.TryAdd(path, next)) throw new InvalidOperationException($"duplicate component path: {path}");
            var hooks = new Hooks(owner, previous, next);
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
        if (pass is null) {
            Graph = Graph.WithoutComponents(id);
            return;
        }
        if (Graph.Components.TryGetValue(id, out var previous))
            Graph = Graph.DropInstances(previous.Where(p => !pass.Next.ContainsKey(p.Key)).Select(p => p.Value));
        Graph = Graph with { Components = Graph.Components.SetItem(id, pass.Next) };
    }

    private sealed class ComponentComputed<T>(RuntimeUpdates owner) : IReadOnlySignal<T>
    {
        private IReadOnlySignal<T> Signal => (IReadOnlySignal<T>?)owner.Graph.HookValues.GetValueOrDefault(this)
            ?? throw new ObjectDisposedException("Component");
        public T Value => Signal.Value;
        public T Peek() => Signal.Peek();
    }

    private sealed record Memo<T>(T Value, object?[] Dependencies);

    private sealed class Hooks(RuntimeUpdates owner, Instance? previous, Instance next) : IComponentContext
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
            owner.Graph = owner.Graph with { HookValues = owner.Graph.HookValues.SetItem(signal, owner.Computed(compute)) };
            return Save(signal);
        }

        public ComponentRef<T> UseRef<T>(T initial) => Save(Prior<ComponentRef<T>>() ?? new(initial));

        public T UseMemo<T>(Func<T> compute, params object?[] dependencies)
        {
            var memo = Prior<Memo<T>>();
            if (memo is null || !memo.Dependencies.SequenceEqual(dependencies))
                memo = new(compute(), [.. dependencies]);
            return Save(memo).Value;
        }
    }
}
