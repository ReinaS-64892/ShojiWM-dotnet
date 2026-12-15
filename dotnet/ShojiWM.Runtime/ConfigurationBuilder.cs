namespace ShojiWM.Runtime;

internal sealed class ConfigurationBuilder : IConfigBuilder
{
    public IDebugController Debug => Updates;
    public ISignals Signals => Updates;
    public IScheduler Scheduler => Updates;
    public IKeyBindings Key => Updates;
    internal RuntimeUpdates Updates { get; } = new();
    internal ProcessRegistry Registry { get; }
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
        Registry = new(Updates);
        Workspaces = new(Updates);
    }
    public ICursor Cursor => Updates;
    public ICompositorEvents Events => Updates;
    public IPointer Pointer => Updates;
    public IRuntimeEnvironment Env => Updates;
    public IProcesses Process => Registry;

    public void Finish() { Registry.Finish(); Workspaces.Finish(); }
    public void Clear() { Updates.ClearBindings(); Workspaces.Clear(); Inputs.Clear(); Outputs.Clear(); Updates.ClearEvents(); Updates.ClearPolls(); Updates.ClearSignals(); }
}
