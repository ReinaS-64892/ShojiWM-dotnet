using ShojiWM.Wire;

namespace ShojiWM;

public interface ICompositorEvents : IPointerEvents
{
    event Action<WaylandLayerSnapshot> CreateLayer;
    event Action<WaylandLayerSnapshot> UpdateLayer;
    event Action<WaylandLayerSnapshot> DestroyLayer;
    event Action<WaylandWindow> Open;
    event Action<WaylandWindow> InitialConfigure;
    event Action<WaylandWindow, bool> Focus;
    event Action<WaylandWindow> FirstCommit;
    event Action<WaylandWindow> StartClose;
    event Action<WaylandWindow> Close;
    event Action<WaylandWindow, WindowMoveEventSnapshot> WindowMove;
    event Action<WaylandWindow, WindowResizeEventSnapshot> WindowResize;
    event Action<WaylandWindow, WindowMaximizeRequestEventSnapshot> WindowMaximizeRequest;
    event Action<WaylandWindow, WindowMinimizeRequestEventSnapshot> WindowMinimizeRequest;
    event Action<WaylandWindow, WindowFullscreenRequestEventSnapshot> WindowFullscreenRequest;
    event Action<WaylandWindow, WindowActivateRequestEventSnapshot> WindowActivateRequest;
}
