using ShojiWM.Wire;

namespace ShojiWM;

public sealed class AnimationEasing
{
    public bool IsBezier { get; init; }
    public double X1 { get; init; }
    public double Y1 { get; init; }
    public double X2 { get; init; }
    public double Y2 { get; init; }

    public static AnimationEasing Linear { get; } = new();
    public static AnimationEasing CubicBezier(double x1, double y1, double x2, double y2) =>
        new() { IsBezier = true, X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };
}

public abstract class WindowAnimationTrack
{
    public required double Duration { get; init; }
    public AnimationEasing Easing { get; init; } = AnimationEasing.Linear;
    public ManagedWindowAnimationMode? Mode { get; init; }

    internal ulong Milliseconds => double.IsFinite(Duration)
        ? checked((ulong)Math.Max(1, Math.Floor(Duration)))
        : throw new ArgumentOutOfRangeException(nameof(Duration));
    internal ManagedWindowAnimationMode GeometryMode(ManagedWindowAnimationMode fallback) =>
        Mode == ManagedWindowAnimationMode.Multiply
            ? throw new ArgumentException("Multiply is only supported for opacity", nameof(Mode))
            : Mode ?? fallback;
}

public sealed class RectAnimation : WindowAnimationTrack
{
    public ManagedWindowRectSnapshot? From { get; init; }
    public required ManagedWindowRectSnapshot To { get; init; }
}

public sealed class OffsetAnimation : WindowAnimationTrack
{
    public ManagedWindowPointSnapshot? From { get; init; }
    public required ManagedWindowPointSnapshot To { get; init; }
}

public sealed class OpacityAnimation : WindowAnimationTrack
{
    public double? From { get; init; }
    public required double To { get; init; }
}

public sealed class WindowAnimation
{
    public string Channel { get; init; } = "default";
    public RectAnimation? Rect { get; init; }
    public OffsetAnimation? Offset { get; init; }
    public OpacityAnimation? Opacity { get; init; }

    internal ManagedWindowAnimationSnapshot Snapshot() => new() {
        Channel = Channel,
        Rect = Rect is null ? null : new() {
            From = Rect.From, To = Rect.To, Duration = Rect.Milliseconds,
            Easing = Rect.Easing, Mode = Rect.GeometryMode(ManagedWindowAnimationMode.Override),
        },
        Offset = Offset is null ? null : new() {
            From = Offset.From, To = Offset.To, Duration = Offset.Milliseconds,
            Easing = Offset.Easing, Mode = Offset.GeometryMode(ManagedWindowAnimationMode.Add),
        },
        Opacity = Opacity is null ? null : new() {
            From = Opacity.From, To = Opacity.To, Duration = Opacity.Milliseconds,
            Easing = Opacity.Easing, Mode = Opacity.Mode ?? ManagedWindowAnimationMode.Multiply,
        },
    };
}
