using System.Runtime.CompilerServices;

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

public static class RuntimeControllerExtensions
{
    public static void WithSsdRebuildSuppressed(this IRuntimeController runtime, SsdRebuildOptions? options,
        Action callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        callback();
    }

    public static T WithSsdRebuildSuppressed<T>(this IRuntimeController runtime, SsdRebuildOptions? options,
        Func<T> callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        return callback();
    }

    /// Await this method inside a runtime callback that supports asynchronous handlers.
    [OverloadResolutionPriority(1)]
    public static async Task WithSsdRebuildSuppressed(this IRuntimeController runtime, SsdRebuildOptions? options,
        Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        await callback();
    }

    /// Await this method inside a runtime callback that supports asynchronous handlers.
    [OverloadResolutionPriority(1)]
    public static async Task<T> WithSsdRebuildSuppressed<T>(this IRuntimeController runtime, SsdRebuildOptions? options,
        Func<Task<T>> callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        return await callback();
    }

    /// Await this method inside a runtime callback that supports asynchronous handlers.
    public static async ValueTask WithSsdRebuildSuppressed(this IRuntimeController runtime, SsdRebuildOptions? options,
        Func<ValueTask> callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        await callback();
    }

    /// Await this method inside a runtime callback that supports asynchronous handlers.
    public static async ValueTask<T> WithSsdRebuildSuppressed<T>(this IRuntimeController runtime, SsdRebuildOptions? options,
        Func<ValueTask<T>> callback)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(callback);
        using var suppression = runtime.SuppressSsdRebuild(options);
        return await callback();
    }
}
