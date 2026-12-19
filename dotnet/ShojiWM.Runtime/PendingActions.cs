using System.Collections.Immutable;
using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    internal sealed partial record SignalGraph
    {
        // Commit deferred actions with the operation that produced or consumed
        // them. A failed native encoding must restore the previous queue.
        internal ImmutableList<RuntimeWindowAction> PendingActions { get; init; } = [];
        internal ImmutableDictionary<string, ulong> WindowOrder { get; init; } =
            ImmutableDictionary<string, ulong>.Empty;
        internal ulong NextWindowOrder { get; init; }
    }

    internal RuntimeWindowAction[] DrainActions(IReadOnlyList<RuntimeWindowAction> actions, string? onlyWindow = null)
    {
        CheckActive();
        var graph = Graph;
        var pendingActions = graph.PendingActions;
        if (pendingActions.IsEmpty && actions.Count == 0) return [];
        if (onlyWindow is null) {
            if (!pendingActions.IsEmpty) Graph = graph with { PendingActions = [] };
            RuntimeWindowAction[] all = pendingActions.IsEmpty ? [.. actions] : [.. pendingActions, .. actions];
            var firstWindow = all[0].WindowId;
            for (var i = 1; i < all.Length; i++) {
                if (all[i].WindowId == firstWindow) continue;
                // Stable ordering keeps older actions first within each window.
                return all.OrderBy(action => graph.WindowOrder.GetValueOrDefault(action.WindowId, ulong.MaxValue))
                    .ToArray();
            }
            return all;
        }

        var drained = new List<RuntimeWindowAction>();
        var deferred = ImmutableList.CreateBuilder<RuntimeWindowAction>();
        foreach (var action in pendingActions.Concat(actions)) {
            if (action.WindowId == onlyWindow) drained.Add(action);
            else if (graph.Windows.ContainsKey(action.WindowId)) deferred.Add(action);
        }
        Graph = graph with { PendingActions = deferred.ToImmutable() };
        return drained.ToArray();
    }
}
