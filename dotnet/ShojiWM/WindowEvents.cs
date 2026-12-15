namespace ShojiWM;

public interface ICompositorEvents : IPointerEvents
{
    event Action<WaylandWindow> Open;
    event Action<WaylandWindow> InitialConfigure;
    event Action<WaylandWindow, bool> Focus;
    event Action<WaylandWindow> FirstCommit;
    event Action<WaylandWindow> StartClose;
    event Action<WaylandWindow> Close;
}
