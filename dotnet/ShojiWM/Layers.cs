using ShojiWM.Wire;

namespace ShojiWM;

public sealed record LayerInsets(double Top, double Right, double Bottom, double Left);

public interface ILayers
{
    LayerSignals Signals(WaylandLayerSnapshot layer);
    IAnimationController Animation(WaylandLayerSnapshot layer);
    IReadOnlyList<string> List { get; }
    IReadOnlyDictionary<string, WaylandLayerSnapshot> Current { get; }
    IReadOnlyList<WaylandLayerSnapshot> ForOutput(string outputName);
    LayerInsets ReservedInsets(string outputName, Func<WaylandLayerSnapshot, bool>? filter = null);
    ManagedWindowRectSnapshot? UsableArea(string outputName, Func<WaylandLayerSnapshot, bool>? filter = null);
}
