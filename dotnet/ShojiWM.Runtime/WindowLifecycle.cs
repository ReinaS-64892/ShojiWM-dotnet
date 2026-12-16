using ShojiWM.Wire;

namespace ShojiWM.Runtime;

public sealed partial class RuntimeSession
{
    internal WindowDecorationDecisionSnapshot DecorationPolicy(DecorationPolicyRequest request)
    {
        var mode = RequireConfig().DecorationPolicy(ValidateSnapshot(request.Snapshot, null), request.Context);
        if (!Enum.IsDefined(mode)) throw new InvalidOperationException("Unknown window decoration mode");
        return new() { Mode = mode };
    }

    private WaylandWindow Window(WaylandWindowSnapshot snapshot) =>
        new(snapshot, actions.Add, duration => {
            if (windows.TryGetValue(snapshot.Id, out var entry))
                windows[snapshot.Id] = entry with { DurationMs = duration };
        }) {
            StateStore = registrations.Updates,
            Signals = registrations.Updates.ObserveSignals(snapshot),
            Animation = registrations.Updates.Animation(new(snapshot.Id)),
        };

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
        updates.RefreshStackWindow(window);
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

    internal HandlerInvocationResult WindowMove(WindowMoveRequest request) =>
        DispatchWindowEvent(request.WindowId, null, request.Event, static listeners => listeners.WindowMove);

    internal HandlerInvocationResult WindowResize(WindowResizeRequest request) =>
        DispatchWindowEvent(request.WindowId, null, request.Event, static listeners => listeners.WindowResize);

    internal HandlerInvocationResult WindowMaximize(WindowMaximizeRequest request) =>
        DispatchWindowEvent(request.Snapshot.Id, request.Snapshot, request.Event, static listeners => listeners.WindowMaximizeRequest);

    internal HandlerInvocationResult WindowMinimize(WindowMinimizeRequest request) =>
        DispatchWindowEvent(request.Snapshot.Id, request.Snapshot, request.Event, static listeners => listeners.WindowMinimizeRequest);

    internal HandlerInvocationResult WindowFullscreen(WindowFullscreenRequest request) =>
        DispatchWindowEvent(request.Snapshot.Id, request.Snapshot, request.Event, static listeners => listeners.WindowFullscreenRequest);

    internal HandlerInvocationResult WindowActivate(WindowActivateRequest request) =>
        DispatchWindowEvent(request.Snapshot.Id, request.Snapshot, request.Event, static listeners => listeners.WindowActivateRequest);

    private HandlerInvocationResult DispatchWindowEvent<T>(string id, WaylandWindowSnapshot? snapshot, T data,
        Func<RuntimeUpdates.Listeners, Action<WaylandWindow, T>?> select)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            WaylandWindow window;
            if (snapshot is not null) window = ObserveWindow(ValidateSnapshot(snapshot, id));
            else if (windows.TryGetValue(id, out var entry)) window = Window(entry.Snapshot);
            else return new(false, null, []);
            var listener = select(registrations.Updates.Events);
            listener?.Invoke(window, data);
            return new(listener is not null, null, [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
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
            try {
                registrations.Updates.Events.Close?.Invoke(Window(entry.Snapshot));
                current.OnWindowClosed(request.WindowId);
            } finally { registrations.Updates.UnmountComponents(request.WindowId); }
            registrations.Updates.ForgetWindow(request.WindowId);
            return new(true, null, []) { Updates = changes.Complete() };
        } catch {
            registrations.Updates.ReleaseClosedWindow(request.WindowId);
            throw;
        } finally { actions.Clear(); }
    }
}
