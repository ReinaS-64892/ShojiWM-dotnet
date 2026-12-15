namespace ShojiWM;

/// Registrations are scoped to one configuration generation.
public interface IConfigBuilder
{
    IKeyBindings Key { get; }
    IProcesses Process { get; }
}

public enum KeyPhase { Press, Release }

public interface IKeyBindings
{
    /// Register a shortcut, replacing any previous registration with the same ID.
    void Bind(string id, string shortcut, Action handler, KeyPhase on = KeyPhase.Press);
}
