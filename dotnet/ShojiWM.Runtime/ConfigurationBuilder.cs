using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed class ConfigurationBuilder : IConfigBuilder, IKeyBindings
{
    private readonly SortedDictionary<string, (RuntimeKeyBindingEntry Entry, Action Handler)> bindings = new(StringComparer.Ordinal);
    private bool registering = true;
    public ISignals Signals => Updates;
    public IScheduler Scheduler => Updates;
    public IKeyBindings Key => this;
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

    public void Bind(string id, string shortcut, Action handler, KeyPhase on = KeyPhase.Press)
    {
        if (!registering) throw new InvalidOperationException("Register bindings during Configure");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(shortcut);
        var normalized = string.Join('+', shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        ArgumentException.ThrowIfNullOrWhiteSpace(normalized, nameof(shortcut));
        var phase = on switch {
            KeyPhase.Press => RuntimeKeyBindingPhase.Press,
            KeyPhase.Release => RuntimeKeyBindingPhase.Release,
            _ => throw new ArgumentOutOfRangeException(nameof(on)),
        };
        bindings[id] = (new() { Id = id, Shortcut = normalized, On = phase }, handler);
    }

    public void Finish() { registering = false; Registry.Finish(); Workspaces.Finish(); }
    public RuntimeKeyBindingConfigUpdate Snapshot() => new() { Entries = bindings.Values.Select(b => b.Entry).ToList() };

    public bool Invoke(string id)
    {
        if (!bindings.TryGetValue(id, out var binding)) return false;
        binding.Handler();
        return true;
    }

    public void Clear() { bindings.Clear(); Workspaces.Clear(); Inputs.Clear(); Outputs.Clear(); Updates.ClearEvents(); Updates.ClearPolls(); Updates.ClearSignals(); }
}
