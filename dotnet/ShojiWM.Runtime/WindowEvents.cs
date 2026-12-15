namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed partial record Listeners
    {
        internal Action<WaylandWindow>? Open { get; init; }
        internal Action<WaylandWindow>? InitialConfigure { get; init; }
        internal Action<WaylandWindow, bool>? Focus { get; init; }
        internal Action<WaylandWindow>? FirstCommit { get; init; }
        internal Action<WaylandWindow>? StartClose { get; init; }
        internal Action<WaylandWindow>? Close { get; init; }
    }
    public event Action<WaylandWindow> Open
    {
        add => Events = Events with { Open = Events.Open + value };
        remove => Events = Events with { Open = Events.Open - value };
    }
    public event Action<WaylandWindow> InitialConfigure
    {
        add => Events = Events with { InitialConfigure = Events.InitialConfigure + value };
        remove => Events = Events with { InitialConfigure = Events.InitialConfigure - value };
    }
    public event Action<WaylandWindow, bool> Focus
    {
        add => Events = Events with { Focus = Events.Focus + value };
        remove => Events = Events with { Focus = Events.Focus - value };
    }
    public event Action<WaylandWindow> FirstCommit
    {
        add => Events = Events with { FirstCommit = Events.FirstCommit + value };
        remove => Events = Events with { FirstCommit = Events.FirstCommit - value };
    }
    public event Action<WaylandWindow> StartClose
    {
        add => Events = Events with { StartClose = Events.StartClose + value };
        remove => Events = Events with { StartClose = Events.StartClose - value };
    }
    public event Action<WaylandWindow> Close
    {
        add => Events = Events with { Close = Events.Close + value };
        remove => Events = Events with { Close = Events.Close - value };
    }
}
