using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed record LayerEffectsRequest(string OutputName, List<WaylandLayerSnapshot> Snapshots);
internal sealed record PopupEffectsRequest(string OutputName, List<WaylandPopupSnapshot> Snapshots);
internal sealed record SurfaceEffectsResponse(List<WireSurfaceEffect> Assignments, WireUpdates? Updates);
internal sealed class WireSurfaceEffect
{
    public required string Id { get; init; }
    public WindowEffects? Effects { get; init; }
    public OpaqueRegionPolicy? OpaqueRegion { get; init; }
}

public sealed partial class RuntimeSession
{
    internal SurfaceEffectsResponse LayerEffects(LayerEffectsRequest request)
    {
        using var changes = registrations.Updates.Begin();
        var current = RequireConfig();
        var assignments = new List<WireSurfaceEffect>();
        registrations.Updates.SyncLayers(request.Snapshots);
        foreach (var layer in request.Snapshots) {
            if (layer.OutputName != request.OutputName) continue;
            registrations.Updates.BeginRender();
            assignments.Add(new() { Id = layer.Id, Effects = current.EvaluateLayerEffects(layer) });
            registrations.Updates.EndLayerRender(layer.Id);
        }
        return new(assignments, changes.Complete());
    }

    internal SurfaceEffectsResponse PopupEffects(PopupEffectsRequest request)
    {
        using var changes = registrations.Updates.Begin();
        var current = RequireConfig();
        var assignments = new List<WireSurfaceEffect>();
        foreach (var popup in request.Snapshots) {
            if (popup.OutputName != request.OutputName) continue;
            assignments.Add(new() {
                Id = popup.Id, Effects = current.EvaluatePopupEffects(popup),
                OpaqueRegion = current.PopupOpaqueRegion(popup),
            });
        }
        return new(assignments, changes.Complete());
    }
}
