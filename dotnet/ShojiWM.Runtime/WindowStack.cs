using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    // Keep order, handles and signal identity in the same transaction as the
    // numeric values. Discarding a failed turn must roll back all three.
    internal sealed record StackEntry(WaylandWindow Window, ISignal<int> Source, IReadOnlySignal<int> Index);
    internal sealed record StackState(ImmutableList<string> Order, ImmutableDictionary<string, StackEntry> Entries)
    {
        internal static readonly StackState Empty = new([], ImmutableDictionary<string, StackEntry>.Empty);
    }

    internal sealed partial record SignalGraph
    {
        internal ImmutableDictionary<IWindowStack, StackState> Stacks { get; init; } =
            ImmutableDictionary<IWindowStack, StackState>.Empty;

        internal SignalGraph WithoutStackEntry(IWindowStack stack, string id)
        {
            if (!Stacks.TryGetValue(stack, out var state) || !state.Entries.TryGetValue(id, out var entry))
                return this;
            var next = new StackState(state.Order.Remove(id), state.Entries.Remove(id));
            return WithoutSources([entry.Source]) with {
                Stacks = next.Entries.IsEmpty ? Stacks.Remove(stack) : Stacks.SetItem(stack, next),
            };
        }
    }

    internal IWindowStack CreateWindowStack(int baseZIndex, int step)
    {
        CheckActive();
        return new WindowStack(this, baseZIndex, step);
    }

    // RenderWindow can be skipped when its input key is unchanged. Keep the
    // stack's handles current independently of whether ZIndex is called again.
    internal void RefreshStackWindow(WaylandWindow window)
    {
        foreach (var (stack, state) in Graph.Stacks) {
            if (!state.Entries.TryGetValue(window.Id, out var entry) ||
                ReferenceEquals(entry.Window.Snapshot, window.Snapshot)) continue;
            var next = state with { Entries = state.Entries.SetItem(window.Id, entry with { Window = window }) };
            Graph = Graph with { Stacks = Graph.Stacks.SetItem(stack, next) };
        }
    }

    private sealed class WindowStack(RuntimeUpdates owner, int baseZIndex, int step) : IWindowStack
    {
        private StackState State
        {
            get => owner.Graph.Stacks.GetValueOrDefault(this, StackState.Empty);
            set => owner.Graph = owner.Graph with { Stacks = owner.Graph.Stacks.SetItem(this, value) };
        }

        public IReadOnlyList<string> Ids => State.Order;
        public IReadOnlyList<WaylandWindow> Windows => State.Order.Select(id => State.Entries[id].Window).ToArray();
        public WaylandWindow? Front => State.Order.IsEmpty ? null : State.Entries[State.Order[^1]].Window;
        public WaylandWindow? Back => State.Order.IsEmpty ? null : State.Entries[State.Order[0]].Window;
        public bool Has(WaylandWindow window) => State.Order.Contains(window.Id);
        public int ZIndexValue(WaylandWindow window) => State.Entries.GetValueOrDefault(window.Id)?.Source.Peek() ?? baseZIndex;
        public IReadOnlySignal<int> ZIndex(WaylandWindow window) => Ensure(window).Index;

        private StackEntry Ensure(WaylandWindow window)
        {
            owner.CheckActive();
            window.Signals.EnsureCurrent();
            var state = State;
            var id = window.Id;
            if (state.Entries.TryGetValue(id, out var entry)) return entry;
            var source = owner.Create(baseZIndex);
            owner.ScopeSources([source], () => ReferenceEquals(State.Entries.GetValueOrDefault(id)?.Source, source));
            entry = new(window, source, source.Map(static value => value));
            State = state with { Entries = state.Entries.SetItem(id, entry) };
            return entry;
        }

        public void Add(WaylandWindow window, WindowStackPlacement at = WindowStackPlacement.Front)
        {
            if (!Enum.IsDefined(at)) throw new ArgumentOutOfRangeException(nameof(at));
            var entry = Ensure(window);
            var front = at == WindowStackPlacement.Front;
            var order = State.Order;
            if (!order.IsEmpty && (front ? order[^1] : order[0]) == window.Id) return;
            order = order.Remove(window.Id);
            var z = baseZIndex;
            if (!order.IsEmpty) {
                var edge = State.Entries[front ? order[^1] : order[0]].Source.Peek();
                z = checked(front ? edge + step : edge - step);
            }
            State = State with { Order = front ? order.Add(window.Id) : order.Insert(0, window.Id) };
            entry.Source.Value = z;
        }

        public void Raise(WaylandWindow window) => Add(window);
        public void Lower(WaylandWindow window) => Add(window, WindowStackPlacement.Back);
        public void MoveBefore(WaylandWindow window, WaylandWindow target) => Move(window, target, false);
        public void MoveAfter(WaylandWindow window, WaylandWindow target) => Move(window, target, true);

        private void Move(WaylandWindow window, WaylandWindow target, bool after)
        {
            owner.CheckActive();
            target.Signals.EnsureCurrent();
            Ensure(window);
            var order = State.Order.Remove(window.Id);
            var index = order.IndexOf(target.Id);
            order = index < 0 ? order.Add(window.Id) : order.Insert(after ? index + 1 : index, window.Id);
            // Relative placement renumbers the stack; edge moves only touch one index.
            _ = checked((int)(baseZIndex + (long)(order.Count - 1) * step));
            State = State with { Order = order };
            for (var i = 0; i < order.Count; i++) {
                if (!ReferenceEquals(State.Order, order)) break; // an effect reordered the stack
                State.Entries[order[i]].Source.Value = (int)(baseZIndex + (long)i * step);
            }
        }

        public void Remove(WaylandWindow window)
        {
            owner.CheckActive();
            window.Signals.EnsureCurrent();
            owner.Graph = owner.Graph.WithoutStackEntry(this, window.Id);
        }

        public void Clear()
        {
            owner.CheckActive();
            owner.Graph = owner.Graph.WithoutSources(State.Entries.Values.Select(e => (object)e.Source).ToArray())
                with { Stacks = owner.Graph.Stacks.Remove(this) };
        }
    }
}
