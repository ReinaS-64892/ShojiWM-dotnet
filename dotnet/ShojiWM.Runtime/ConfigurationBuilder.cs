namespace ShojiWM.Runtime;

internal sealed class ConfigurationBuilder : IConfigBuilder
{
    internal List<IpcServer> Servers { get; } = [];
    private bool registering = true;
    public void ConfigureDecoration(WindowDecorationResolver resolver) => Updates.ConfigureDecoration(resolver);
    public IWindowStack CreateWindowStack(int baseZIndex = 0, int step = 1) =>
        Updates.CreateWindowStack(baseZIndex, step);

    public IIpcServer CreateIpcServer(string? socketPath = null)
    {
        if (!registering) throw new InvalidOperationException("Create IPC servers during Configure");
        socketPath ??= Path.Combine(Updates.Get("XDG_RUNTIME_DIR") ?? "/tmp",
            $"shojiwm-{Updates.Get("WAYLAND_DISPLAY") ?? "wayland-0"}.sock");
        var path = Path.GetFullPath(socketPath);
        if (Servers.Any(s => s.SocketPath == path)) throw new ArgumentException($"Duplicate IPC socket {path}");
        var server = new IpcServer(path);
        Servers.Add(server);
        return server;
    }
    public IDebugController Debug => Updates;
    public IRuntimeController Runtime => Updates;
    public ISignals Signals => Updates;
    public IScheduler Scheduler => Updates;
    public IKeyBindings Key => Updates;
    internal RuntimeUpdates Updates { get; } = new();
    public ILayers Layer { get; }
    public IOutputs Output => Outputs;
    internal OutputRegistry Outputs { get; }
    public IInputDevices Input => Inputs;
    internal InputRegistry Inputs { get; }
    internal WorkspaceRegistry Workspaces { get; }
    public IWorkspaces Workspace => Workspaces;
    internal ConfigurationBuilder()
    {
        Inputs = new(Updates);
        Outputs = new(Updates);
        Layer = new LayerRegistry(Updates, Outputs);
        Workspaces = new(Updates);
    }
    public ICursor Cursor => Updates;
    public ICompositorEvents Events => Updates;
    public IPointer Pointer => Updates;
    public IRuntimeEnvironment Env => Updates;
    public IProcesses Process => Updates;

    public void Finish() { registering = false; Workspaces.Finish(); }
    public void Clear()
    {
        foreach (var server in Servers) server.Close();
        Servers.Clear();
        Updates.ClearBindings(); Workspaces.Clear(); Inputs.Clear(); Outputs.Clear(); Updates.ClearEvents(); Updates.ClearPolls(); Updates.ClearSignals();
    }
}
