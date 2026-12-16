namespace ShojiWM;

/// Registrations are scoped to one configuration generation.
public interface IConfigBuilder
{
    /// Replace the resolver used on the next decoration negotiation.
    void ConfigureDecoration(WindowDecorationResolver resolver);
    IWindowStack CreateWindowStack(int baseZIndex = 0, int step = 1);
    IIpcServer CreateIpcServer(string? socketPath = null);
    IDebugController Debug { get; }
    IRuntimeController Runtime { get; }
    ISignals Signals { get; }
    IScheduler Scheduler { get; }
    IKeyBindings Key { get; }
    ILayers Layer { get; }
    IOutputs Output { get; }
    IInputDevices Input { get; }
    IWorkspaces Workspace { get; }
    IProcesses Process { get; }
    ICursor Cursor { get; }
    ICompositorEvents Events { get; }
    IPointer Pointer { get; }
    IRuntimeEnvironment Env { get; }
}

public interface IDebugController
{
    bool FpsCounter { get; set; }
    bool Profile { get; set; }
}

public enum KeyPhase { Press, Release }

public interface IKeyBindings
{
    /// Register a shortcut, replacing any previous registration with the same ID.
    void Bind(string id, string shortcut, Action handler, KeyPhase on = KeyPhase.Press);
    bool Unbind(string id);
}

public interface ICursor
{
    void Configure(string theme, int size = 24);
    void Reload();
}

public interface IPointer
{
    void BindWindowMoveModifier(string modifier);
    void BindWindowResizeModifier(string modifier);
}

public interface IRuntimeEnvironment
{
    string? Get(string key);
    void Set(string key, string value);
    void Unset(string key);
    void Apply(IEnumerable<KeyValuePair<string, string?>> values);
    /// Publish explicit names or all variables set by the current configuration.
    void Publish(IEnumerable<string>? keys = null);
}
