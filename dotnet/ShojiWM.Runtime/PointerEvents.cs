using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : ICompositorEvents
{
    internal sealed partial record Listeners
    {
        internal Action<PointerMoveEventSnapshot>? Move { get; init; }
        internal Func<PointerMoveEventSnapshot, ValueTask>? MoveAsync { get; init; }
        internal Action<GestureSwipeEventSnapshot>? Swipe { get; init; }
        internal Func<GestureSwipeEventSnapshot, ValueTask>? SwipeAsync { get; init; }
    }

    private Listeners? subscriptions;
    internal Listeners Events
    {
        get => subscriptions ?? Committed.Events;
        private set {
            CheckActive();
            var previous = Events;
            subscriptions = value;
            if (previous.Move == value.Move && previous.MoveAsync == value.MoveAsync &&
                previous.Swipe == value.Swipe && previous.SwipeAsync == value.SwipeAsync) return;
            (pending ??= new()).Events = new() {
                PointerMove = value.Move is not null,
                PointerMoveAsync = value.MoveAsync is not null,
                GestureSwipe = value.Swipe is not null,
                GestureSwipeAsync = value.SwipeAsync is not null
            };
        }
    }

    public event Action<PointerMoveEventSnapshot> PointerMove
    {
        add => Events = Events with { Move = Events.Move + value };
        remove => Events = Events with { Move = Events.Move - value };
    }
    public event Func<PointerMoveEventSnapshot, ValueTask> PointerMoveAsync
    {
        add => Events = Events with { MoveAsync = Events.MoveAsync + value };
        remove => Events = Events with { MoveAsync = Events.MoveAsync - value };
    }
    public event Action<GestureSwipeEventSnapshot> GestureSwipe
    {
        add => Events = Events with { Swipe = Events.Swipe + value };
        remove => Events = Events with { Swipe = Events.Swipe - value };
    }
    public event Func<GestureSwipeEventSnapshot, ValueTask> GestureSwipeAsync
    {
        add => Events = Events with { SwipeAsync = Events.SwipeAsync + value };
        remove => Events = Events with { SwipeAsync = Events.SwipeAsync - value };
    }

    internal void ClearEvents() => Committed = Committed with { Events = new(), Layers = System.Collections.Immutable.ImmutableDictionary<string, WaylandLayerSnapshot>.Empty };
}

// Keep awaited continuations on the managed host thread while the compositor
// continues processing input. No borrowed native payload escapes the call.
internal sealed class HookContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
    public override void Post(SendOrPostCallback callback, object? state)
    {
        lock (queue) {
            queue.Enqueue((callback, state));
            Monitor.Pulse(queue);
        }
    }

    private void Wait(Task task)
    {
        // A task may also complete off-context without posting a continuation.
        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => {
            lock (queue) Monitor.Pulse(queue);
        });
        while (true) {
            (SendOrPostCallback Callback, object? State) work;
            lock (queue) {
                while (!task.IsCompleted && queue.Count == 0) Monitor.Wait(queue);
                if (task.IsCompleted) break;
                work = queue.Dequeue();
            }
            work.Callback(work.State);
        }
        task.GetAwaiter().GetResult();
    }

    internal static void Invoke<T>(Func<T, ValueTask> handlers, T snapshot)
    {
        var previous = Current;
        var context = new HookContext();
        SetSynchronizationContext(context);
        try {
            foreach (var handler in Delegate.EnumerateInvocationList(handlers)) {
                var operation = handler(snapshot);
                if (operation.IsCompleted) {
                    operation.GetAwaiter().GetResult();
                    continue;
                }
                context.Wait(operation.AsTask());
            }
        } finally { SetSynchronizationContext(previous); }
    }
}
