using ShojiWM.Wire;

namespace ShojiWM.Runtime;

public sealed partial class RuntimeSession
{
    private static object SnapshotForDebug(WaylandWindowSnapshot snapshot) => new {
        windowId = snapshot.Id, snapshot.Title, snapshot.AppId, snapshot.Position, snapshot.Rect,
        focused = snapshot.IsFocused, resizable = snapshot.IsResizable, transient = snapshot.IsTransient,
    };

    private void TraceTree(string windowId, WindowEntry? before, bool reuseRoot, bool reusedTree,
        bool held, ulong treeId)
    {
        if (before is null) {
            RuntimeUpdates.WriteSuppressionDebug("runtime-evaluate-new-cache-reevaluate",
                new { windowId, dirtyNodeIds = Array.Empty<string>(), treeId });
            return;
        }

        var wasPreconfigured = before.InitialConfigured && !before.Committed;
        if (reusedTree) {
            RuntimeUpdates.WriteSuppressionDebug("runtime-evaluate-existing-clean",
                new { windowId, wasPreconfigured, updated = treeId != before.TreeId, held, treeId });
            return;
        }

        // Only a reused root can narrow a rebuild to the previous tree's reads.
        var dirtyNodeIds = reuseRoot && before.Cache is { } cache
            ? cache.Tree.ChangedNodes(registrations.Updates, cache.Nodes) : [];
        RuntimeUpdates.WriteSuppressionDebug("runtime-evaluate-existing-dirty",
            new { windowId, wasPreconfigured, dirtyNodeIds, treeId });
    }
}
