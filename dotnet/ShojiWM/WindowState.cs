namespace ShojiWM;

/// Declare once and reuse across windows. Identity belongs to the key, not its name.
public sealed class WindowStateKey<T>
{
    public string Name { get; }
    internal Func<WaylandWindow, T> Initialize { get; }

    public WindowStateKey(string name, T initial) : this(name, _ => initial) { }

    public WindowStateKey(string name, Func<WaylandWindow, T> initialize)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(initialize);
        Name = name;
        Initialize = initialize;
    }

    public override string ToString() => Name;
}

internal interface IWindowStateStore
{
    ISignal<T> Get<T>(WaylandWindow window, WindowStateKey<T> key);
}
