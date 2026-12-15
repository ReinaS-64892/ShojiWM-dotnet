namespace ShojiWM.Runtime;

internal sealed class WireProcessEnv
{
    public required string Key { get; init; }
    public required string Value { get; init; }
}

internal sealed class WireProcessLaunch
{
    public string? Shell { get; init; }
    public required List<string> Arguments { get; init; }
    public string? Cwd { get; init; }
    public required List<WireProcessEnv> Env { get; init; }

    public static WireProcessLaunch From(ProcessSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var args = spec.Arguments.ToList();
        if (spec.ShellCommand is { } shell) ArgumentException.ThrowIfNullOrWhiteSpace(shell);
        else if (args.Count == 0 || string.IsNullOrWhiteSpace(args[0]))
            throw new ArgumentException("A process needs an executable");
        if (args.Any(arg => arg is null || arg.Contains('\0')) ||
            spec.ShellCommand?.Contains('\0') == true || spec.WorkingDirectory?.Contains('\0') == true)
            throw new ArgumentException("Invalid process argument or working directory");
        var env = new List<WireProcessEnv>();
        if (spec.Environment is { } variables)
            foreach (var (key, value) in variables) {
                if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0') || value is null || value.Contains('\0'))
                    throw new ArgumentException("Invalid process environment");
                env.Add(new() { Key = key, Value = value });
            }
        return new() {
            Arguments = args, Shell = spec.ShellCommand, Env = env,
            Cwd = string.IsNullOrEmpty(spec.WorkingDirectory) ? null : spec.WorkingDirectory
        };
    }
}

internal sealed class WireProcessEntry
{
    public required string Id { get; init; }
    public required WireProcessLaunch Launch { get; init; }
    public bool Service { get; init; }
    public RunPolicy Run { get; init; }
    public RestartPolicy Restart { get; init; }
    public ReloadPolicy Reload { get; init; }
}

internal sealed class ProcessRegistry : IProcesses
{
    private readonly SortedDictionary<string, WireProcessEntry> entries = new(StringComparer.Ordinal);
    private readonly int thread = Environment.CurrentManagedThreadId;
    private bool registering = true;
    private bool active;
    private List<WireProcessLaunch>? pending;
    internal IReadOnlyList<WireProcessEntry> Entries => entries.Values.ToArray();
    internal void Finish() => registering = false;

    public void Once(string id, ProcessSpec spec, RunPolicy run = RunPolicy.OncePerSession) =>
        Register(new() { Id = id, Launch = WireProcessLaunch.From(spec), Run = run });

    public void Service(string id, ProcessSpec spec, RestartPolicy restart = RestartPolicy.OnExit,
        ReloadPolicy reload = ReloadPolicy.KeepIfUnchanged) =>
        Register(new() { Id = id, Launch = WireProcessLaunch.From(spec), Service = true, Restart = restart, Reload = reload });

    private void Register(WireProcessEntry entry)
    {
        if (!registering || Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("Register processes during Configure");
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Id);
        entries[entry.Id] = entry;
    }

    public void Spawn(ProcessSpec spec)
    {
        if (Environment.CurrentManagedThreadId != thread || !active)
            throw new InvalidOperationException("Spawn requires an active configuration callback");
        (pending ??= []).Add(WireProcessLaunch.From(spec));
    }

    // Each call owns its actions. Exceptions and preview renders discard them.
    internal Scope Begin() => new(this);
    internal readonly struct Scope : IDisposable
    {
        private readonly ProcessRegistry owner;
        internal Scope(ProcessRegistry owner)
        {
            this.owner = owner;
            owner.active = true;
        }
        internal IReadOnlyList<WireProcessLaunch> Actions => owner.pending is { } list ? list : [];
        public void Dispose() { owner.active = false; owner.pending = null; }
    }
}
