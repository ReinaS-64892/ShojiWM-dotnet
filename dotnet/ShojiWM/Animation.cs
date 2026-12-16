namespace ShojiWM;

/// Identity is per instance. Reuse a token across callbacks and surfaces.
public sealed class AnimationVariable(string? debugName = null)
{
    public string? DebugName { get; } = debugName;
}

public enum AnimationRepeatMode { Loop, PingPong }

public sealed record AnimationStartOptions
{
    public required double Duration { get; init; }
    public double? From { get; init; }
    public double To { get; init; } = 1;
    public Func<double, double>? Easing { get; init; }
    public AnimationRepeatMode? Repeat { get; init; }
}

public interface IAnimationController
{
    IReadOnlySignal<double> Signal(AnimationVariable variable);
    void Start(AnimationVariable variable, AnimationStartOptions options);
    void Stop(AnimationVariable variable);
    void Set(AnimationVariable variable, double value);
    bool Running(AnimationVariable variable);
}
