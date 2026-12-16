using System.Collections.Immutable;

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

internal sealed partial class RuntimeUpdates : IProcesses
{
    private ImmutableSortedDictionary<string, WireProcessEntry>? processEntries;
    private ImmutableSortedDictionary<string, WireProcessEntry> ProcessEntries => processEntries ?? Committed.ProcessEntries;
    internal List<WireProcessEntry> ProcessSnapshot() => [.. ProcessEntries.Values];

    public void Once(string id, ProcessSpec spec, RunPolicy run = RunPolicy.OncePerSession) =>
        Register(new() { Id = id, Launch = WireProcessLaunch.From(spec), Run = run });

    public void Service(string id, ProcessSpec spec, RestartPolicy restart = RestartPolicy.OnExit,
        ReloadPolicy reload = ReloadPolicy.KeepIfUnchanged) =>
        Register(new() { Id = id, Launch = WireProcessLaunch.From(spec), Service = true, Restart = restart, Reload = reload });

    private void Register(WireProcessEntry entry)
    {
        CheckActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Id);
        if (!Enum.IsDefined(entry.Run) || !Enum.IsDefined(entry.Restart) || !Enum.IsDefined(entry.Reload))
            throw new ArgumentException("Invalid process policy");
        processEntries = ProcessEntries.SetItem(entry.Id, entry);
    }
}
