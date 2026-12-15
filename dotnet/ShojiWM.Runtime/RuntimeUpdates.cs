using System.Collections.Immutable;
using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed class WireUpdates
{
    public List<WireProcessLaunch> Processes { get; init; } = [];
    public RuntimeWorkspaceConfigUpdate? Workspace { get; set; }
    public List<WireOutputSetting>? Displays { get; set; }
    public WireInputSettings? Input { get; set; }
    public RuntimeEnvUpdates? Env { get; set; }
}

// Changes are local to one callback until its result is ready. Neither the
// configuration nor a candidate assembly changes the CLR's process environment.
internal sealed class RuntimeUpdates : IRuntimeEnvironment
{
    private readonly int thread = Environment.CurrentManagedThreadId;
    private bool active;
    private WireUpdates? pending;
    private ImmutableDictionary<string, string?> inherited = ImmutableDictionary<string, string?>.Empty;
    internal ImmutableDictionary<string, string?> Values { get; set; } = ImmutableDictionary<string, string?>.Empty;
    private ImmutableDictionary<string, string?>? edits;
    internal void Inherit(RuntimeUpdates previous) => inherited = previous.inherited.SetItems(previous.Values);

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

    internal void Spawn(ProcessSpec spec)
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
        internal WireUpdates? Complete()
        {
            if (owner.edits is not null) owner.Values = owner.edits;
            return owner.pending;
        }
        public void Dispose()
        {
            owner.active = false;
            owner.edits = null;
            owner.pending = null;
        }
    }
}
