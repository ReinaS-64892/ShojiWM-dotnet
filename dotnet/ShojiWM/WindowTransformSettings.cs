using ShojiWM.Wire;

namespace ShojiWM;

/// Per-window values that also apply to decorations without a ManagedWindow root.
public sealed record WindowTransformSettings
{
    public TransformOrigin Origin { get; init; } = new() { X = .5, Y = .5 };
    public double TranslateX { get; init; }
    public double TranslateY { get; init; }
    public double ScaleX { get; init; } = 1;
    public double ScaleY { get; init; } = 1;
    public double Opacity { get; init; } = 1;
    public WindowTransformSignals? Signals { get; init; }
}

public abstract record TransformSignals
{
    public IReadOnlySignal<TransformOrigin>? Origin { get; init; }
    public IReadOnlySignal<double>? OriginX { get; init; }
    public IReadOnlySignal<double>? OriginY { get; init; }
    public IReadOnlySignal<double>? TranslateX { get; init; }
    public IReadOnlySignal<double>? TranslateY { get; init; }
    public IReadOnlySignal<double>? ScaleX { get; init; }
    public IReadOnlySignal<double>? ScaleY { get; init; }
}

public sealed record ManagedWindowTransformSignals : TransformSignals
{
    public IReadOnlySignal<double>? Scale { get; init; }
}

public sealed record WindowTransformSignals : TransformSignals
{
    public IReadOnlySignal<double>? Opacity { get; init; }
}
