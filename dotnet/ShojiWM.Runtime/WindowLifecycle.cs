using ShojiWM.Wire;

namespace ShojiWM.Runtime;

public sealed partial class RuntimeSession
{
    private WaylandWindow Window(WaylandWindowSnapshot snapshot) =>
        new(snapshot, actions.Add, duration => {
            if (windows.TryGetValue(snapshot.Id, out var entry))
                windows[snapshot.Id] = entry with { DurationMs = duration };
        });

    // State requests and initial size probes can arrive before a real buffer.
    // Only a live evaluation consumes FirstCommit.
    private WaylandWindow ObserveWindow(WaylandWindowSnapshot snapshot, bool initial = false, bool commit = false)
    {
        var window = Window(snapshot);
        windows.TryGetValue(snapshot.Id, out var previous);
        var entry = previous ?? new WindowEntry(snapshot, []);
        windows[snapshot.Id] = entry with {
            Snapshot = snapshot,
            InitialConfigured = entry.InitialConfigured || initial,
            Committed = entry.Committed || commit,
        };
        var updates = registrations.Updates;
        if (previous is null) {
            updates.Events.Open?.Invoke(window);
            if (initial) updates.Events.InitialConfigure?.Invoke(window);
        }
        if (previous?.Snapshot.IsFocused != snapshot.IsFocused)
            updates.Events.Focus?.Invoke(window, snapshot.IsFocused);
        if (previous is { InitialConfigured: false } && initial)
            updates.Events.InitialConfigure?.Invoke(window);
        if (commit && !entry.Committed) updates.Events.FirstCommit?.Invoke(window);
        return window;
    }

    internal HandlerInvocationResult StartClose(StartCloseRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            if (!windows.TryGetValue(request.WindowId, out var entry)) return new(false, null, []);
            if (!entry.Closing) {
                windows[request.WindowId] = entry with { Closing = true };
                var window = Window(entry.Snapshot);
                registrations.Updates.Events.StartClose?.Invoke(window);
                entry = windows[request.WindowId];
                if (entry.DurationMs == 0)
                    actions.Add(new() { WindowId = request.WindowId, Action = WaylandWindowAction.FinalizeClose });
            }
            return new(true, null, [.. actions]) { CloseDurationMs = entry.DurationMs, Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    public HandlerInvocationResult WindowClosed(WindowClosedRequest request)
    {
        var current = RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            if (!windows.Remove(request.WindowId, out var entry)) return new(false, null, []);
            registrations.Updates.Events.Close?.Invoke(Window(entry.Snapshot));
            current.OnWindowClosed(request.WindowId);
            return new(true, null, []) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }
}
