using ShojiWM.Wire;

namespace ShojiWM.Runtime;

/// Owns managed callbacks and cached snapshots. Each operation enters its own
/// method; neither semantic nor transport operation dispatch happens here.
public sealed partial class RuntimeSession : IDisposable
{
    private IWindowConfig? config;
    public RuntimeSession(IWindowConfig config) => this.config = config;
    private sealed record RenderCache(ulong TreeId, object Inputs, RuntimeUpdates.Tracked<CompositionNode> Root,
        RuntimeUpdates.Tracked<WireDecorationNode> Tree);
    private sealed record WindowEntry(WaylandWindowSnapshot Snapshot, Dictionary<string, (string Id, Action Callback)> Handlers,
        bool InitialConfigured = false, bool Committed = false, bool Closing = false, ulong DurationMs = 0, RuntimeUpdates.Regions? Regions = null,
        RenderCache? Cache = null);
    private readonly Dictionary<string, WindowEntry> windows = [];
    private readonly List<RuntimeWindowAction> actions = [];
    private ulong nextHandlerId;
    private ulong nextTreeId;
    private readonly string generationId = Guid.NewGuid().ToString("N");
    private bool enabled;
    private ConfigurationBuilder registrations = new();
    private WireUpdates? startup;
    internal RuntimeDebugConfigUpdate? DebugConfig => registrations.Updates.Committed.Debug;
    internal void InheritEnvironment(RuntimeSession previous) => registrations.Updates.Inherit(previous.registrations.Updates);

    private IWindowConfig RequireConfig() => config ?? throw new ObjectDisposedException(nameof(RuntimeSession));

    // A live render replaces one immutable window entry. The host serializes
    // calls, so restoring that entry also restores the previously visible
    // callbacks if result construction or native encoding fails.
    internal TResult Publish<TRequest, TResult>(string? windowId, TRequest request,
        Func<RuntimeSession, TRequest, TResult> renderAndEncode)
    {
        WindowEntry? previous = null;
        if (windowId is not null) windows.TryGetValue(windowId, out previous);
        var checkpoint = registrations.Updates.Committed;
        try { return renderAndEncode(this, request); }
        catch {
            registrations.Updates.Committed = checkpoint;
            // Close is a notification about a window that is already gone.
            if (request is WindowClosedRequest closed) registrations.Updates.ReleaseClosedWindow(closed.WindowId);
            if (windowId is null) throw;
            if (previous is null) windows.Remove(windowId);
            else windows[windowId] = previous;
            throw;
        }
    }

    public EvaluationResult Evaluate(EvaluateRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try { return Render(ValidateSnapshot(request.Snapshot, request.WindowId), request.Context, false) with { Updates = changes.Complete() }; }
        finally { actions.Clear(); }
    }
    public EvaluationResult EvaluatePreview(EvaluatePreviewRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var snapshot = ValidateSnapshot(request.Snapshot, request.WindowId);
            // A sizing probe must not overwrite the snapshot or signal values
            // of an already committed window.
            if (!windows.TryGetValue(snapshot.Id, out var live) || !live.Committed)
                ObserveWindow(snapshot, initial: true);
            var tree = Render(snapshot, request.Context, true);
            return tree with { Actions = tree.Actions.Where(a => a.WindowId == snapshot.Id).ToArray(), Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }
    public EvaluationResult EvaluateCandidatePreview(EvaluateCandidatePreviewRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try { return Render(ValidateSnapshot(request.Snapshot, request.WindowId), request.Context, true); }
        finally { actions.Clear(); }
    }
    public EvaluationResult EvaluateCached(EvaluateCachedRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var snapshot = request.Snapshot ??
                (windows.TryGetValue(request.WindowId, out var cached) ? cached.Snapshot : null)
                ?? throw new InvalidOperationException("evaluate requires a snapshot or a known windowId");
            var knownTree = request.TreeId != 0 && windows.TryGetValue(request.WindowId, out var entry)
                && entry.Cache?.TreeId == request.TreeId;
            var result = Render(ValidateSnapshot(snapshot, request.WindowId), request.Context, false, reuse: true);
            return result with {
                ReuseTree = knownTree && request.TreeId == result.TreeId,
                Updates = changes.Complete(),
            };
        } finally { actions.Clear(); }
    }
    public HandlerInvocationResult InvokeHandler(InvokeHandlerRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            RequireConfig();
            if (windows.TryGetValue(request.WindowId, out var entry)) {
                var handler = entry.Handlers.Values.FirstOrDefault(handler => handler.Id == request.HandlerId);
                if (handler.Callback is not null) {
                    handler.Callback();
                    var result = Render(entry.Snapshot, request.Context, false, reuse: true);
                    return new(true, result.Node, result.Actions) { ManagedWindow = result.ManagedWindow, WindowEffects = result.WindowEffects, Updates = changes.Complete() };
                }
            }
            return new(false, null, []);
        } finally { actions.Clear(); }
    }
    internal ConfigurationSnapshot ReadConfiguration(DeviceStateRequest request)
    {
        using var changes = registrations.Updates.Begin(startup);
        registrations.Inputs.Sync(request);
        registrations.Outputs.Sync(request);
        var background = RequireConfig().BackgroundEffect;
        return new(registrations.Updates.KeySnapshot(), registrations.Registry.Entries, changes.Complete(includeKeyBindings: false), background);
    }

    internal HandlerInvocationResult DeviceState(DeviceStateRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            registrations.Inputs.Sync(request);
            registrations.Outputs.Sync(request);
            return new(true, null, [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal HandlerInvocationResult PointerMove(PointerMoveRequest request) =>
        PointerHook(request.Event, request.Async, registrations.Updates.Events.Move, registrations.Updates.Events.MoveAsync);

    internal HandlerInvocationResult GestureSwipe(GestureSwipeRequest request) =>
        PointerHook(request.Event, request.Async, registrations.Updates.Events.Swipe, registrations.Updates.Events.SwipeAsync);

    private HandlerInvocationResult PointerHook<T>(T snapshot, bool asynchronous, Action<T>? sync, Func<T, ValueTask>? asyncHandler)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var invoked = enabled && (asynchronous ? asyncHandler is not null : sync is not null);
            if (invoked) {
                if (asynchronous) HookContext.Invoke(asyncHandler!, snapshot);
                else sync!(snapshot);
            }
            return new(invoked, null, [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal HandlerInvocationResult WorkspaceActivate(WorkspaceActivateRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var invoked = enabled && registrations.Workspaces.Activate(request.Event);
            return new(invoked, null, [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal KeyBindingResult InvokeKeyBinding(InvokeKeyBindingRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var invoked = enabled && registrations.Updates.InvokeKey(request.BindingId);
            return new(invoked, [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal IReadOnlyDictionary<string, byte[]>? CaptureReloadState()
    {
        if (!enabled) return null;
        var state = new RuntimePersistEvent();
        // Discard mutations to the outgoing generation's runtime registrations.
        using var changes = registrations.Updates.Begin();
        try {
            RequireConfig().OnPersist(state);
            return state.Finish();
        } catch (Exception error) {
            state.Finish();
            Console.Error.WriteLine($"ShojiWM .NET reload state: {error}");
            return null;
        } finally { actions.Clear(); }
    }

    internal void ActivateIpc(RuntimeSession? previous) =>
        IpcServer.Activate(registrations.Servers, previous?.registrations.Servers);

    public LifecycleEnableResult LifecycleEnable(LifecycleEnableRequest request)
    {
        var start = !enabled;
        var result = LifecycleEnable(request, null);
        if (start) {
            try { ActivateIpc(null); }
            catch { Disable("enable-failed"); throw; }
        }
        return result;
    }

    internal LifecycleEnableResult LifecycleEnable(LifecycleEnableRequest request, IReadOnlyDictionary<string, byte[]>? state)
    {
        actions.Clear();
        try {
            var current = RequireConfig();
            if (!enabled) {
                var builder = new ConfigurationBuilder();
                builder.Updates.Inherit(registrations.Updates);
                using var changes = builder.Updates.Begin(new() { Pointer = new(), Events = new() });
                try { current.Configure(builder); }
                finally { builder.Finish(); }
                registrations = builder;
                enabled = true;
                current.OnEnable(new RuntimeEnableEvent(request.Reason, state));
                builder.Workspaces.Reconfigure();
                builder.Updates.FinishDebugSetup(current.DebugConfig);
                startup = changes.Complete(includeKeyBindings: false);
            }
            return new([.. actions], DebugConfig);
        } finally { actions.Clear(); }
    }
    public void LifecycleDisable(LifecycleDisableRequest request)
    {
        RequireConfig();
        Disable(request.Reason);
    }
    public void DrainPreload() { RequireConfig(); actions.Clear(); }

    private static WaylandWindowSnapshot ValidateSnapshot(WaylandWindowSnapshot snapshot, string? windowId)
    {
        if (string.IsNullOrEmpty(snapshot.Id) || windowId is not null && windowId != snapshot.Id)
            throw new InvalidOperationException("snapshot id must match windowId");
        return snapshot;
    }
    private EvaluationResult Render(WaylandWindowSnapshot snapshot, EvaluationContext request, bool preview, bool reuse = false)
    {
        var current = RequireConfig();
        var context = new RenderContext(request.NowMs, preview, request.Displays, request.Inputs);
        var window = preview ? new WaylandWindow(snapshot, _ => { }) : ObserveWindow(snapshot, commit: true);
        var updates = registrations.Updates;
        if (!preview) updates.BeginRender();
        windows.TryGetValue(snapshot.Id, out var previous);
        var inputs = preview ? null : current.WindowRenderInputs(window, context);
        var prior = reuse ? previous?.Cache : null;
        var reuseRoot = inputs is not null && prior is not null &&
            Equals(inputs, prior.Inputs) && prior.Root.TryReuse(updates);
        CompositionNode RenderRoot() => current.RenderWindow(window, context)
            ?? throw new InvalidOperationException("config returned no composition");
        var tracked = inputs is null ? null : reuseRoot ? prior!.Root : updates.Track(RenderRoot);
        var composition = tracked?.Value ?? RenderRoot();
        var handlers = new Dictionary<string, (string Id, Action Callback)>();
        RuntimeUpdates.Regions? regions = null;
        WireDecorationNode BuildTree() => composition.ToWire((key, callback) => {
            var id = previous is not null && previous.Handlers.TryGetValue(key, out var existing)
                ? existing.Id : $"handler-{generationId}-{checked(++nextHandlerId)}";
            handlers.Add(key, (id, callback));
            return id;
        }, "root", (path, binding) => preview ? binding.Render() :
            (regions ??= new(updates)).Resolve(path, binding, reuse ? previous?.Regions : null));

        RenderCache? cache = null;
        if (reuseRoot && prior!.Tree.TryReuse(updates)) {
            cache = prior;
            handlers = previous!.Handlers;
            regions = previous.Regions;
        } else if (tracked is not null) {
            cache = new(checked(++nextTreeId), inputs!, tracked, updates.Track(BuildTree));
        }
        var tree = cache?.Tree.Value ?? BuildTree();
        // Track placement independently of the cached composition and wire tree.
        var managed = composition is ManagedWindow root ? new WireManagedWindow(root) : null;
        var effects = current.EvaluateWindowEffects(window);
        if (!preview) {
            registrations.Updates.EndRender(snapshot.Id);
            windows[snapshot.Id] = windows[snapshot.Id] with { Handlers = handlers, Regions = regions, Cache = cache };
        }
        return new(tree, [.. actions]) {
            TreeId = cache?.TreeId ?? 0,
            WindowEffects = effects,
            ManagedWindow = managed,
        };
    }
    private void Disable(string reason)
    {
        // Let OnDisable unsubscribe normally. Its changes belong to the
        // retiring generation and must never replace the new host filter.
        using var changes = registrations.Updates.Begin();
        try { if (enabled) config?.OnDisable(reason); }
        finally { enabled = false; startup = null; registrations.Clear(); windows.Clear(); actions.Clear(); }
    }
    public void Dispose()
    {
        var previous = config;
        try { Disable("shutdown"); }
        finally {
            config = null;
            if (previous is IAsyncDisposable asyncDisposable) asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            else if (previous is IDisposable disposable) disposable.Dispose();
        }
    }
}
