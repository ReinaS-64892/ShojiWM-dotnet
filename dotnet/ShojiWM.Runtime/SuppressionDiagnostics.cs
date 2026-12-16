using System.Text.Json;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    private readonly bool suppressionDebugEnabled =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHOJI_SSD_SUPPRESSION_DEBUG"));
    private ulong nextSuppressionId;

    private void DebugSuppression(string message, Suppression entry)
    {
        if (suppressionDebugEnabled) WriteSuppressionDebug(message, DescribeSuppression(entry));
    }

    private void DebugSuppressionViolation(string message, Suppression entry, string scope, string id)
    {
        if (suppressionDebugEnabled) WriteSuppressionDebug(message, new {
            suppression = DescribeSuppression(entry), scope, id,
        });
    }

    private void DebugUnknownSignalFallback()
    {
        if (!suppressionDebugEnabled) return;
        var stack = Graph.Suppressions;
        WriteSuppressionDebug("runtime-track-write-unknown-fallback", new {
            hasSuppression = !stack.IsEmpty,
            suppression = stack.IsEmpty ? null : DescribeSuppression(stack[^1]),
        });
    }

    private object DescribeSuppression(Suppression entry) => new {
        id = entry.DiagnosticId,
        allowManagedWindowOnly = entry.Enabled,
        onViolation = entry.Policy switch {
            SsdRebuildPolicy.Fallback => "fallback",
            SsdRebuildPolicy.Warn => "warn",
            SsdRebuildPolicy.FallbackLast => "fallback-last",
            SsdRebuildPolicy.Throw => "throw",
            SsdRebuildPolicy.SuppressUnsafe => "suppress-unsafe",
            _ => throw new ArgumentOutOfRangeException(nameof(entry)),
        },
        windowIds = entry.Windows?.Order(StringComparer.Ordinal).ToArray(),
        layerIds = entry.Layers?.Order(StringComparer.Ordinal).ToArray(),
        delayedRuntimeDirty = entry.All,
        delayedDirtyWindows = entry.Delayed.Where(target => !target.IsLayer).Select(target => target.Id)
            .Order(StringComparer.Ordinal).ToArray(),
        delayedDirtyLayers = entry.Delayed.Where(target => target.IsLayer).Select(target => target.Id)
            .Order(StringComparer.Ordinal).ToArray(),
        stackDepth = Graph.Suppressions.Count,
    };

    private static void WriteSuppressionDebug(string message, object details) =>
        Console.WriteLine($"ssd-suppression {message} {JsonSerializer.Serialize(details)}");
}
