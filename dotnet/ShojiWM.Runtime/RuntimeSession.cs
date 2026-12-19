using ShojiWM.Wire;

namespace ShojiWM.Runtime;

/// Owns managed callbacks and cached snapshots. Each operation enters its own
/// method; neither semantic nor transport operation dispatch happens here.
public sealed partial class RuntimeSession : IDisposable
{
    private IWindowConfig? config;
    public RuntimeSession(IWindowConfig config) => this.config = config;
    private sealed record RenderCache(object Inputs, RuntimeUpdates.Tracked<CompositionNode> Root,
        RuntimeUpdates.Tracked<WireDecorationNode> Tree, RuntimeUpdates.ReadSet Nodes);
    private sealed record WindowEntry(WaylandWindowSnapshot Snapshot, Dictionary<string, (string Id, Action Callback)> Handlers,
        bool InitialConfigured = false, bool Committed = false, bool Closing = false, ulong DurationMs = 0, RuntimeUpdates.Regions? Regions = null,
        RenderCache? Cache = null, ulong TreeId = 0, WireDecorationNode? Tree = null, ManagedWindow? Placement = null,
        RuntimeUpdates.UniformBindings? Uniforms = null);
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
        var updates = registrations.Updates;
        var checkpoint = updates.Committed;
        updates.PublishingComponents = true;
        try {
            var result = renderAndEncode(this, request);
            updates.AcceptComponents();
            return result;
        } catch {
            updates.RejectEncoding(checkpoint.Signals);
            registrations.Updates.Committed = checkpoint;
            // Close is a notification about a window that is already gone.
            if (request is WindowClosedRequest closed) registrations.Updates.ReleaseClosedWindow(closed.WindowId);
            if (windowId is null) throw;
            if (previous is null) windows.Remove(windowId);
            else windows[windowId] = previous;
            throw;
        } finally { updates.PublishingComponents = false; }
    }

    public EvaluationResult Evaluate(EvaluateRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            return Render(ValidateSnapshot(request.Snapshot, request.WindowId), request.Context, false) with {
                Actions = registrations.Updates.DrainActions(actions), Updates = changes.Complete(),
            };
        } finally { actions.Clear(); }
    }
    public EvaluationResult EvaluatePreview(EvaluatePreviewRequest request)
    {
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var snapshot = ValidateSnapshot(request.Snapshot, request.WindowId);
            // A sizing probe must not overwrite the snapshot or signal values
            // of an already committed window.
            var preconfigure = !windows.TryGetValue(snapshot.Id, out var live) || !live.Committed;
            var trace = preconfigure && registrations.Updates.SsdDebugEnabled;
            if (trace) RuntimeUpdates.WriteSuppressionDebug(live is null
                ? "runtime-preconfigure-new-cache" : "runtime-preconfigure-existing-cache",
                new { snapshot = SnapshotForDebug(snapshot) });
            var preconfiguredWindow = preconfigure ? ObserveWindow(snapshot, initial: true) : null;
            if (trace) RuntimeUpdates.WriteSuppressionDebug("runtime-preconfigure-reevaluate", new {
                windowId = snapshot.Id, phase = live is null ? "new-cache" : "existing-cache",
                dirtyNodeIds = Array.Empty<string>(),
            });
            var tree = Render(snapshot, request.Context, true, preconfiguredWindow: preconfiguredWindow);
            if (trace) RuntimeUpdates.WriteSuppressionDebug("runtime-preconfigure-result",
                new { windowId = snapshot.Id, managedWindow = tree.ManagedWindow });
            return tree with { Actions = registrations.Updates.DrainActions(actions, snapshot.Id), Updates = changes.Complete() };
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
            windows.TryGetValue(request.WindowId, out var entry);
            ValidateSnapshot(snapshot, request.WindowId);
            if (request.Snapshot is not null && registrations.Updates.SsdDebugEnabled)
                RuntimeUpdates.WriteSuppressionDebug("runtime-evaluate-cached-update-snapshot",
                    new { windowId = request.WindowId, snapshot = SnapshotForDebug(snapshot) });
            var result = Render(snapshot, request.Context, false, reuse: true);
            if (request.TreeId != 0 && entry?.TreeId == request.TreeId && entry.Tree is { } prior) {
                if (request.TreeId == result.TreeId)
                    result = result with { ReuseTree = true };
                else if (TreeChanges(prior, result.Node) is { } changeset)
                    result = result with { BaseTreeId = request.TreeId, Replacements = changeset };
            }
            return result with { Actions = registrations.Updates.DrainActions(actions), Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }
    // A replacement owns all descendants. Different sibling identities
    // require a full tree, as does replacing the root itself.
    private static List<WireDecorationNode>? TreeChanges(WireDecorationNode previous, WireDecorationNode current)
    {
        var replacements = new List<WireDecorationNode>();
        return Visit(previous, current) ? replacements : null;

        bool Visit(WireDecorationNode old, WireDecorationNode next)
        {
            if (ReferenceEquals(old, next)) return true;
            if (old.NodeId is null || old.NodeId != next.NodeId) return false;
            // Shader pipelines and font name lists can contain mutable values.
            // Re-send them on rebuild even if the config reused the reference.
            if (old.Kind != next.Kind || old.Props != next.Props || next.Props.Shader is not null ||
                next.Props.Style.FontFamily is not null || old.Children.Count != next.Children.Count) {
                if (ReferenceEquals(next, current)) return false;
                replacements.Add(next);
                return true;
            }
            for (var i = 0; i < old.Children.Count; i++)
                if (!Visit(old.Children[i], next.Children[i])) return false;
            return true;
        }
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
                    // EndRender consumes the notification. Also check tree identity afterwards:
                    // an earlier edit or a changed render input can still require a rebuild.
                    var placementOnly = registrations.Updates.PlacementOnly(request.WindowId);
                    var result = Render(entry.Snapshot, request.Context, false, reuse: true);
                    var reuseTree = placementOnly && result.ManagedWindow is not null && entry.TreeId == result.TreeId;
                    return new(true, reuseTree ? null : result.Node, registrations.Updates.DrainActions(actions, request.WindowId)) {
                        ManagedWindow = result.ManagedWindow, WindowEffects = result.WindowEffects, Updates = changes.Complete(),
                    };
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
        var background = RequireConfig().BackgroundEffect is { } effect ? EffectSnapshot.Resolve(effect) : null;
        return new(registrations.Updates.KeySnapshot(), registrations.Updates.ProcessSnapshot(), changes.Complete(includeRegistrations: false), background);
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
            return new(invoked, null, invoked ? registrations.Updates.DrainActions(actions) : [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal HandlerInvocationResult WorkspaceActivate(WorkspaceActivateRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var invoked = enabled && registrations.Workspaces.Activate(request.Event);
            return new(invoked, null, invoked ? registrations.Updates.DrainActions(actions) : [.. actions]) { Updates = changes.Complete() };
        } finally { actions.Clear(); }
    }

    internal KeyBindingResult InvokeKeyBinding(InvokeKeyBindingRequest request)
    {
        RequireConfig();
        using var changes = registrations.Updates.Begin();
        actions.Clear();
        try {
            var invoked = enabled && registrations.Updates.InvokeKey(request.BindingId);
            return new(invoked, invoked ? registrations.Updates.DrainActions(actions) : [.. actions]) { Updates = changes.Complete() };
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
                builder.Updates.Inherit(registrations.Updates, request);
                using var changes = builder.Updates.Begin(new() { Pointer = new(), Events = new() });
                try { current.Configure(builder); }
                finally { builder.Finish(); }
                registrations = builder;
                enabled = true;
                current.OnEnable(new RuntimeEnableEvent(request.Reason, state));
                builder.Workspaces.Reconfigure();
                builder.Updates.FinishDebugSetup(current.DebugConfig);
                startup = changes.Complete(includeRegistrations: false);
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
    private EvaluationResult Render(WaylandWindowSnapshot snapshot, EvaluationContext request, bool preview,
        bool reuse = false, WaylandWindow? preconfiguredWindow = null)
    {
        var current = RequireConfig();
        var context = new RenderContext(request.NowMs, preview, request.Displays, request.Inputs);
        var updates = registrations.Updates;
        var trace = !preview && updates.SsdDebugEnabled;
        windows.TryGetValue(snapshot.Id, out var before);
        var firstRender = !preview && before is { InitialConfigured: true, Committed: false };
        if (trace && (before is null || firstRender))
            RuntimeUpdates.WriteSuppressionDebug(before is null ? "runtime-evaluate-new-cache"
                : "runtime-evaluate-preconfigured-to-render",
                new { nowMs = request.NowMs, snapshot = SnapshotForDebug(snapshot) });
        // Rewind active opening tracks before focus and first-commit callbacks.
        if (firstRender) updates.ReanchorAnimations(snapshot.Id, NativeEntryPoint.FrameTime ?? request.NowMs);
        var window = preconfiguredWindow ?? (preview ? new WaylandWindow(snapshot, _ => { }) {
            StateStore = updates,
            Animation = updates.Animation(new(snapshot.Id)),
            Signals = new(snapshot) { Transform = updates.PreviewTransform(snapshot.Id) },
        } : ObserveWindow(snapshot, commit: true));
        // Initial sizing owns dependencies and component state until the first live render.
        var updateLiveState = !preview || preconfiguredWindow is not null;
        if (updateLiveState) updates.BeginRender();
        windows.TryGetValue(snapshot.Id, out var previous);
        var held = !preview && previous?.Tree is not null && updates.HoldingTree(snapshot.Id);
        var inputs = preview || held ? null : current.WindowRenderInputs(window, context);
        var prior = reuse || held ? previous?.Cache : null;
        var reuseRoot = inputs is not null && prior is not null &&
            Equals(inputs, prior.Inputs) && prior.Root.TryReuse(updates);
        CompositionNode RenderRoot() => current.RenderWindow(window, context)
            ?? throw new InvalidOperationException("config returned no composition");
        var tracked = inputs is null ? null : reuseRoot ? prior!.Root : updates.Track(RenderRoot);
        var composition = held ? previous!.Placement : tracked?.Value ?? RenderRoot();
        var handlers = new Dictionary<string, (string Id, Action Callback)>();
        RuntimeUpdates.Regions? regions = null;
        var nodes = new RuntimeUpdates.ReadSet();
        RuntimeUpdates.ComponentPass? components = null;
        RuntimeUpdates.UniformBindings? uniforms = null;
        WireDecorationNode BuildTree() => composition!.ToWire((key, callback) => {
            var id = previous is not null && previous.Handlers.TryGetValue(key, out var existing)
                ? existing.Id : $"handler-{generationId}-{checked(++nextHandlerId)}";
            handlers.Add(key, (id, callback));
            return id;
        }, "root", (path, binding) => preview ? binding.Render() :
            (regions ??= new(updates)).Resolve(path, binding, reuse ? previous?.Regions : null),
            updateLiveState ? nodes.Visit : null,
            (path, component) => (components ??= new(updates, snapshot.Id, !updateLiveState)).Expand(path, component),
            preview ? null : (path, shader) => (uniforms ??= new(updates)).Bind(path, shader));

        RenderCache? cache = null;
        if (held || (reuseRoot && prior!.Tree.TryReuse(updates, subscribe: false))) {
            nodes = held ? updates.RestoreTreeReads(snapshot.Id) : prior!.Nodes;
            cache = prior;
            handlers = previous!.Handlers;
            regions = previous.Regions;
        } else if (tracked is not null) {
            cache = new(inputs!, tracked, updates.Track(BuildTree, subscribe: false, capture: nodes), nodes);
        }
        var reusedTree = held || (cache is not null && ReferenceEquals(cache, prior));
        var tree = reusedTree ? previous!.Tree! : cache?.Tree.Value ?? (updateLiveState ? updates.Capture(nodes, BuildTree) : BuildTree());
        if (reusedTree && previous!.Uniforms is { } bindings)
            uniforms = bindings.Refresh(ref tree);
        // Track placement independently of the cached composition and wire tree.
        WireManagedWindow? ResolvePlacement()
        {
            var transform = window.Signals.Transform;
            var root = composition as ManagedWindow;
            var policy = root?.OpaqueRegion ?? current.WindowOpaqueRegion(window);
            return root is null && transform is null && policy is null
                ? null : new WireManagedWindow(root, transform, policy);
        }
        var placement = new RuntimeUpdates.ReadSet();
        var managed = updateLiveState ? updates.Capture(placement, ResolvePlacement) : ResolvePlacement();
        if (updateLiveState) window.Signals.UpdatePlacement(managed?.Rect);
        var effectReads = new RuntimeUpdates.ReadSet();
        WindowEffects? ResolveEffects() => EffectSnapshot.Resolve(current.EvaluateWindowEffects(window));
        var effects = updateLiveState ? updates.Capture(effectReads, ResolveEffects) : ResolveEffects();
        // Uniform changes replace wire values without remounting components.
        var treeId = preview ? 0 : reusedTree && ReferenceEquals(tree, previous!.Tree)
            ? previous!.TreeId : checked(++nextTreeId);
        if (trace) TraceTree(snapshot.Id, before, reuseRoot, reusedTree, held, treeId);
        if (updateLiveState) {
            updates.EndRender(snapshot.Id, nodes, placement, effectReads, uniforms?.Reads);
            if (!reusedTree) updates.FinishComponents(snapshot.Id, components);
        } else components?.Discard();
        if (!preview) {
            windows[snapshot.Id] = windows[snapshot.Id] with {
                Handlers = handlers, Regions = regions, Cache = cache, TreeId = treeId, Tree = tree,
                Placement = composition as ManagedWindow, Uniforms = uniforms,
            };
        }
        return new(tree, []) {
            TreeId = treeId,
            WindowEffects = effects,
            ManagedWindow = managed,
        };
    }
    private void Disable(string reason)
    {
        // Let OnDisable unsubscribe normally. Its changes belong to the
        // retiring generation and must never replace the new host filter.
        using var changes = registrations.Updates.Begin();
        try {
            try { if (enabled) config?.OnDisable(reason); }
            finally { registrations.Updates.UnmountComponents(); }
        }
        finally {
            policyState?.ClearSignals();
            policyState = null;
            enabled = false; startup = null; registrations.Clear(); windows.Clear(); actions.Clear();
        }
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
