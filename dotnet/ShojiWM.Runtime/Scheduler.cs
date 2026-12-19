using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed record WirePoll(ulong Id, double IntervalMs)
{
    public WirePoll() : this(0, 0) { }
}

internal sealed class SchedulerTickSnapshot
{
    public bool FrameOnly { get; init; }
    public required double NowMs { get; init; }
    public required List<ulong> Due { get; init; }
}
internal sealed record SchedulerTickRequest(SchedulerTickSnapshot Tick);

internal sealed partial class RuntimeUpdates : IScheduler
{
    internal sealed record Registration(IPoll Handle, Action<IPoll> Callback, bool Invalidate);
    private sealed class Poll(RuntimeUpdates owner, ulong id) : IPoll
    {
        public double NowMs => NativeEntryPoint.FrameTime ?? owner.nowMs;
        public bool Cancelled => !owner.Polls.ContainsKey(id);
        public void Cancel()
        {
            if (Cancelled) return;
            owner.CheckActive();
            owner.polls = owner.Polls.Remove(id);
            (owner.pending ??= new()).Polls.Add(new(id, 0));
        }
    }

    private double nowMs;
    private ulong nextPoll;
    private ImmutableDictionary<ulong, Registration>? polls;
    private ImmutableDictionary<ulong, Registration> Polls => polls ?? Committed.Polls;

    public IPoll CreatePoll(double intervalMs, Action<IPoll> callback, bool invalidateRuntime = true)
    {
        CheckActive();
        ArgumentNullException.ThrowIfNull(callback);
        if (!double.IsFinite(intervalMs) || intervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(intervalMs));
        var id = checked(++nextPoll);
        var handle = new Poll(this, id);
        polls = Polls.Add(id, new(handle, callback, invalidateRuntime));
        (pending ??= new()).Polls.Add(new(id, Math.Max(1, Math.Floor(intervalMs))));
        return handle;
    }

    internal bool Tick(SchedulerTickSnapshot tick)
    {
        nowMs = Math.Max(nowMs, tick.NowMs);
        // A failed Close callback can release the last track without sending
        // updates. Confirm idle on the next frame so native polling stops.
        if (Graph.Active.IsEmpty && tick.Due.Count == 0) pending ??= new();
        AdvanceAnimations(nowMs);
        if (tick.FrameOnly) return false;
        var dirty = false;
        foreach (var id in tick.Due) {
            // Earlier callbacks can cancel other polls in the same batch.
            if (!Polls.TryGetValue(id, out var registration)) continue;
            registration.Callback(registration.Handle);
            dirty |= registration.Invalidate;
        }
        return dirty;
    }

    internal void ClearPolls() => Committed = Committed with { Polls = Committed.Polls.Clear() };
}

public sealed partial class RuntimeSession
{
    internal HandlerInvocationResult SchedulerTick(SchedulerTickRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var dirty = enabled && registrations.Updates.Tick(request.Tick);
            if (enabled && !request.Tick.FrameOnly)
                foreach (var server in registrations.Servers) dirty |= server.Drain();
            return new(dirty, null, request.Tick.FrameOnly ? [.. actions] : registrations.Updates.DrainActions(actions)) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }
}
