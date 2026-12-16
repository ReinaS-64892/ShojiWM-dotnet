namespace ShojiWM;

public enum SsdRebuildPolicy { Fallback, Warn, FallbackLast, Throw, SuppressUnsafe }

public sealed record SsdRebuildOptions
{
    public bool AllowManagedWindowOnly { get; init; } = true;
    public IReadOnlyCollection<string>? WindowIds { get; init; }
    public IReadOnlyCollection<string>? LayerIds { get; init; }
    public SsdRebuildPolicy OnViolation { get; init; } = SsdRebuildPolicy.Fallback;
}

public interface IRuntimeController
{
    /// Use a using statement for a single callback, or dispose in a later runtime callback.
    IDisposable SuppressSsdRebuild(SsdRebuildOptions? options = null);
}
