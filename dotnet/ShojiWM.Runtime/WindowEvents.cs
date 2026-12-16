using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed partial record Listeners
    {
        internal WindowDecorationResolver? Decoration { get; init; }
        internal Action<WaylandWindow>? Open { get; init; }
        internal Action<WaylandWindow>? InitialConfigure { get; init; }
        internal Action<WaylandWindow, bool>? Focus { get; init; }
        internal Action<WaylandWindow>? FirstCommit { get; init; }
        internal Action<WaylandWindow>? StartClose { get; init; }
        internal Action<WaylandWindow>? Close { get; init; }
        internal Action<WaylandWindow, WindowMoveEventSnapshot>? WindowMove { get; init; }
        internal Action<WaylandWindow, WindowResizeEventSnapshot>? WindowResize { get; init; }
        internal Action<WaylandWindow, WindowMaximizeRequestEventSnapshot>? WindowMaximizeRequest { get; init; }
        internal Action<WaylandWindow, WindowMinimizeRequestEventSnapshot>? WindowMinimizeRequest { get; init; }
        internal Action<WaylandWindow, WindowFullscreenRequestEventSnapshot>? WindowFullscreenRequest { get; init; }
        internal Action<WaylandWindow, WindowActivateRequestEventSnapshot>? WindowActivateRequest { get; init; }
    }
    internal void ConfigureDecoration(WindowDecorationResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        Events = Events with { Decoration = resolver };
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
    public event Action<WaylandWindow, WindowMoveEventSnapshot> WindowMove
    {
        add => Events = Events with { WindowMove = Events.WindowMove + value };
        remove => Events = Events with { WindowMove = Events.WindowMove - value };
    }
    public event Action<WaylandWindow, WindowResizeEventSnapshot> WindowResize
    {
        add => Events = Events with { WindowResize = Events.WindowResize + value };
        remove => Events = Events with { WindowResize = Events.WindowResize - value };
    }
    public event Action<WaylandWindow, WindowMaximizeRequestEventSnapshot> WindowMaximizeRequest
    {
        add => Events = Events with { WindowMaximizeRequest = Events.WindowMaximizeRequest + value };
        remove => Events = Events with { WindowMaximizeRequest = Events.WindowMaximizeRequest - value };
    }
    public event Action<WaylandWindow, WindowMinimizeRequestEventSnapshot> WindowMinimizeRequest
    {
        add => Events = Events with { WindowMinimizeRequest = Events.WindowMinimizeRequest + value };
        remove => Events = Events with { WindowMinimizeRequest = Events.WindowMinimizeRequest - value };
    }
    public event Action<WaylandWindow, WindowFullscreenRequestEventSnapshot> WindowFullscreenRequest
    {
        add => Events = Events with { WindowFullscreenRequest = Events.WindowFullscreenRequest + value };
        remove => Events = Events with { WindowFullscreenRequest = Events.WindowFullscreenRequest - value };
    }
    public event Action<WaylandWindow, WindowActivateRequestEventSnapshot> WindowActivateRequest
    {
        add => Events = Events with { WindowActivateRequest = Events.WindowActivateRequest + value };
        remove => Events = Events with { WindowActivateRequest = Events.WindowActivateRequest - value };
    }
}
