namespace ShojiWM;

public enum RunPolicy { OncePerSession, OncePerConfigVersion }
public enum RestartPolicy { Never, OnFailure, OnExit }
public enum ReloadPolicy { KeepIfUnchanged, AlwaysRestart }

/// A direct argument vector or an explicit shell command. Relative working
/// directories are resolved against the original config, before staging.
public sealed record ProcessSpec
{
    private ProcessSpec() { }
    public static ProcessSpec Exec(params string[] arguments) => new() { Arguments = arguments };
    public static ProcessSpec Shell(string command) => new() { ShellCommand = command };
    public IReadOnlyList<string> Arguments { get; private init; } = [];
    public string? ShellCommand { get; private init; }
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

public interface IProcesses
{
    void Once(string id, ProcessSpec spec, RunPolicy run = RunPolicy.OncePerSession);
    void Service(string id, ProcessSpec spec, RestartPolicy restart = RestartPolicy.OnExit,
        ReloadPolicy reload = ReloadPolicy.KeepIfUnchanged);
    void Spawn(ProcessSpec spec);
}
