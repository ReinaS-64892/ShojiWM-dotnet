using System.Collections.Immutable;
using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed class WireWindowScope
{
    public required string WindowId { get; init; }
    public required List<string> NodeIds { get; init; }
}

internal sealed class WireUpdates
{
    public bool Animating { get; set; }
    public RuntimeDebugConfigUpdate? Debug { get; set; }
    public RuntimeKeyBindingConfigUpdate? KeyBindings { get; set; }
    public List<string> DirtyLayerIds { get; set; } = [];
    public List<WireWindowScope> WindowScopes { get; init; } = [];
    public bool RuntimeDirty { get; set; }
    public List<string> DirtyWindowIds { get; set; } = [];
    public List<WirePoll> Polls { get; init; } = [];
    public List<WireProcessEntry>? ProcessEntries { get; set; }
    public List<WireProcessLaunch> Processes { get; init; } = [];
    public RuntimeWorkspaceConfigUpdate? Workspace { get; set; }
    public List<WireOutputSetting>? Displays { get; set; }
    public WireInputSettings? Input { get; set; }
    public RuntimeCursorConfigUpdate? Cursor { get; set; }
    public RuntimePointerConfigUpdate? Pointer { get; set; }
    public RuntimeEventConfigUpdate? Events { get; set; }
    public RuntimeEnvUpdates? Env { get; set; }
}

// Changes are local to one callback until its result is ready. Neither the
// configuration nor a candidate assembly changes the CLR's process environment.
internal sealed partial class RuntimeUpdates : IRuntimeEnvironment, ICursor, IPointer
{
    private readonly int thread = Environment.CurrentManagedThreadId;
    private bool active;
    private WireUpdates? pending;
    private ImmutableDictionary<string, string?> inherited = ImmutableDictionary<string, string?>.Empty;
    internal readonly record struct State(ImmutableDictionary<string, string?> Values,
        RuntimeCursorConfigUpdate? Cursor, RuntimePointerConfigUpdate? Pointer, Listeners Events,
        ImmutableDictionary<ulong, Registration> Polls, SignalGraph Signals)
    {
        internal RuntimeDebugConfigUpdate? Debug { get; init; }
        internal ImmutableSortedDictionary<string, WireProcessEntry> ProcessEntries { get; init; } =
            ImmutableSortedDictionary.Create<string, WireProcessEntry>(StringComparer.Ordinal);
        internal ImmutableSortedDictionary<string, KeyRegistration> Bindings { get; init; } =
            ImmutableSortedDictionary.Create<string, KeyRegistration>(StringComparer.Ordinal);
        internal IReadOnlyDictionary<string, WaylandLayerSnapshot> Layers { get; init; } =
            ImmutableDictionary<string, WaylandLayerSnapshot>.Empty;
    }
    internal State Committed { get; set; } = new(ImmutableDictionary<string, string?>.Empty, null, null, new(), ImmutableDictionary<ulong, Registration>.Empty, new());
    private ImmutableDictionary<string, string?> Values => Committed.Values;
    private ImmutableDictionary<string, string?>? edits;
    internal void Inherit(RuntimeUpdates previous, LifecycleEnableRequest? session = null)
    {
        inherited = previous.inherited.SetItems(previous.Values);
        // Host-provided defaults are visible during Configure without
        // publishing spurious environment edits back to the compositor.
        if (session?.WaylandDisplay is { } wayland) inherited = inherited.SetItem("WAYLAND_DISPLAY", wayland);
        if (session?.Display is { } display) inherited = inherited.SetItem("DISPLAY", display);
    }

    private void CheckActive()
    {
        if (thread != Environment.CurrentManagedThreadId || !active)
            throw new InvalidOperationException("An active configuration callback is required");
    }
    private static string Key(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0'))
            throw new ArgumentException("Invalid environment variable name", nameof(key));
        return key;
    }
    public string? Get(string key)
    {
        CheckActive();
        if ((edits ?? Values).TryGetValue(Key(key), out var value) || inherited.TryGetValue(key, out value)) return value;
        return Environment.GetEnvironmentVariable(key);
    }

    private RuntimeEnvUpdates EnvironmentChanges => (pending ??= new()).Env ??= new();
    private void Update(string key, string? value)
    {
        CheckActive();
        edits = (edits ?? Values).SetItem(Key(key), value);
        EnvironmentChanges.Operations.Add(new() { Key = key, Value = value });
    }
    public void Set(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("Invalid environment variable value", nameof(value));
        Update(key, value);
    }
    public void Unset(string key) => Update(key, null);
    public void Apply(IEnumerable<KeyValuePair<string, string?>> values)
    {
        foreach (var (key, value) in values)
            if (value is null) Unset(key); else Set(key, value);
    }
    public void Publish(IEnumerable<string>? keys = null)
    {
        CheckActive();
        keys ??= (edits ?? Values).Where(pair => pair.Value is not null).Select(pair => pair.Key);
        var names = EnvironmentChanges.Publish;
        foreach (var name in keys.Select(Key))
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        names.Sort(StringComparer.Ordinal);
    }

    public void Configure(string theme, int size = 24)
    {
        CheckActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(theme);
        if (theme.Contains('\0')) throw new ArgumentException("Invalid cursor theme", nameof(theme));
        if (size is < 1 or > 512) throw new ArgumentOutOfRangeException(nameof(size));
        SetCursor(theme.Trim(), (uint)size, false);
    }

    public void Reload()
    {
        CheckActive();
        var cursor = pending?.Cursor ?? Committed.Cursor;
        if (cursor is not null) SetCursor(cursor.Theme, cursor.Size, true);
        else {
            var theme = Get("XCURSOR_THEME")?.Trim();
            SetCursor(string.IsNullOrEmpty(theme) ? "default" : theme,
                uint.TryParse(Get("XCURSOR_SIZE"), out var size) && size is >= 1 and <= 512 ? size : 24, true);
        }
    }

    private void SetCursor(string theme, uint size, bool reload)
    {
        Set("XCURSOR_THEME", theme);
        Set("XCURSOR_SIZE", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Publish(["XCURSOR_THEME", "XCURSOR_SIZE"]);
        pending!.Cursor = new() { Theme = theme, Size = size, Reload = reload };
    }

    public void BindWindowMoveModifier(string modifier) => BindModifier(modifier, true);
    public void BindWindowResizeModifier(string modifier) => BindModifier(modifier, false);
    private void BindModifier(string modifier, bool move)
    {
        CheckActive();
        ArgumentNullException.ThrowIfNull(modifier);
        var parts = modifier.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Reject invalid changes before committing local state. Keep aliases in
        // sync with shojiwm_lib::runtime_pointer::parse_runtime_pointer_modifier.
        var seen = new HashSet<string>();
        foreach (var part in parts) {
            var key = part.ToLowerInvariant() switch {
                "ctrl" or "control" => "ctrl",
                "alt" or "mod1" => "alt",
                "shift" => "shift",
                "super" or "logo" or "meta" or "win" or "mod4" => "logo",
                _ => throw new ArgumentException($"Unknown modifier '{part}'", nameof(modifier))
            };
            if (!seen.Add(key)) throw new ArgumentException($"Duplicate modifier '{part}'", nameof(modifier));
        }
        var normalized = string.Join('+', parts);
        ArgumentException.ThrowIfNullOrEmpty(normalized, nameof(modifier));
        var current = pending?.Pointer ?? Committed.Pointer;
        (pending ??= new()).Pointer = new() {
            WindowMoveModifier = move ? normalized : current?.WindowMoveModifier,
            WindowResizeModifier = move ? current?.WindowResizeModifier : normalized
        };
    }

    internal void SetDisplays(List<WireOutputSetting> displays)
    {
        CheckActive();
        (pending ??= new()).Displays = displays;
    }

    internal void SetInput(WireInputSettings input)
    {
        CheckActive();
        (pending ??= new()).Input = input;
    }

    internal void SetWorkspace(RuntimeWorkspaceConfigUpdate workspace)
    {
        CheckActive();
        (pending ??= new()).Workspace = workspace;
    }

    public void Spawn(ProcessSpec spec)
    {
        CheckActive();
        (pending ??= new()).Processes.Add(WireProcessLaunch.From(spec));
    }

    internal Scope Begin(WireUpdates? initial = null) => new(this, initial);
    internal readonly struct Scope : IDisposable
    {
        private readonly RuntimeUpdates owner;
        internal Scope(RuntimeUpdates owner, WireUpdates? initial)
        {
            this.owner = owner;
            owner.pending = initial;
            owner.active = true;
        }
        internal WireUpdates? Complete(bool includeRegistrations = true)
        {
            // Initial configuration sends both full snapshots separately, including empty lists.
            if (includeRegistrations && owner.processEntries is not null)
                (owner.pending ??= new()).ProcessEntries = owner.ProcessSnapshot();
            if (includeRegistrations && owner.bindings is not null)
                (owner.pending ??= new()).KeyBindings = owner.KeySnapshot();
            if (owner.invalidated is { Count: > 0 } targets) {
                var pending = owner.pending ??= new();
                foreach (var (target, (paths, _)) in targets.OrderBy(t => t.Key.Id, StringComparer.Ordinal)) {
                    (target.IsLayer ? pending.DirtyLayerIds : pending.DirtyWindowIds).Add(target.Id);
                    if (paths is not null)
                        pending.WindowScopes.Add(new() { WindowId = target.Id, NodeIds = paths.Order(StringComparer.Ordinal).ToList() });
                }
            }
            var debug = owner.ResolveDebug(owner.Committed.Debug);
            if (debug != owner.Committed.Debug)
                (owner.pending ??= new()).Debug = debug;
            if (owner.pending is not null || owner.Graph.Active.IsEmpty != owner.Committed.Signals.Active.IsEmpty)
                (owner.pending ??= new()).Animating = !owner.Graph.Active.IsEmpty;
            owner.Committed = new(owner.edits ?? owner.Values,
                owner.pending?.Cursor ?? owner.Committed.Cursor,
                owner.pending?.Pointer ?? owner.Committed.Pointer, owner.Events, owner.Polls, owner.Graph) {
                    Layers = owner.Layers, Bindings = owner.Bindings, ProcessEntries = owner.ProcessEntries, Debug = debug
                };
            if (owner.PublishingComponents)
                owner.awaitingEncoding = owner.started is not null || owner.retired is not null;
            else owner.AcceptComponents();
            return owner.pending;
        }
        public void Dispose()
        {
            if (!owner.awaitingEncoding) owner.RevertComponents(owner.Committed.Signals);
            owner.active = false;
            owner.layers = null;
            owner.fpsCounter = owner.profile = null;
            owner.bindings = null;
            owner.processEntries = null;
            owner.graph = null;
            owner.reads = null;
            owner.invalidated = null;
            owner.polls = null;
            owner.subscriptions = null;
            owner.edits = null;
            owner.pending = null;
        }
    }
}
