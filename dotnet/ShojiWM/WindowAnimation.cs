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
    public static AnimationEasing Ease { get; } = CubicBezier(.25, .1, .25, 1);
    public static AnimationEasing EaseIn { get; } = CubicBezier(.42, 0, 1, 1);
    public static AnimationEasing EaseOut { get; } = CubicBezier(0, 0, .58, 1);
    public static AnimationEasing EaseInOut { get; } = CubicBezier(.42, 0, .58, 1);
    public static AnimationEasing EaseOutCubic { get; } = CubicBezier(.22, 1, .36, 1);
    public static AnimationEasing EaseInOutCubic { get; } = CubicBezier(.65, 0, .35, 1);
    public static AnimationEasing EaseOutExpo { get; } = CubicBezier(.16, 1, .3, 1);

    public static AnimationEasing CubicBezier(double x1, double y1, double x2, double y2) =>
        new() { IsBezier = true, X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };

    public static implicit operator Func<double, double>(AnimationEasing curve) => curve.Sample;

    public double Sample(double progress)
    {
        var x = double.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 0;
        if (!IsBezier || x is 0 or 1) return x;
        var t = new Polynomial(X1, X2).Solve(x);
        return new Polynomial(Y1, Y2).At(t);
    }

    private readonly struct Polynomial
    {
        private readonly double a, b, c;

        internal Polynomial(double p1, double p2)
        {
            c = 3 * p1;
            b = 3 * (p2 - p1) - c;
            a = 1 - c - b;
        }

        internal double At(double t) => ((a * t + b) * t + c) * t;

        // Match easing.ts even around flat tangents where Newton's method stalls.
        internal double Solve(double x)
        {
            var t = x;
            for (var i = 0; i < 8; i++) {
                var error = At(t) - x;
                if (Math.Abs(error) < 1e-6) return t;
                var slope = (3 * a * t + 2 * b) * t + c;
                if (Math.Abs(slope) < 1e-6) break;
                t -= error / slope;
            }

            double low = 0, high = 1;
            t = x;
            for (var i = 0; i < 12; i++) {
                var estimate = At(t);
                if (Math.Abs(estimate - x) < 1e-7) return t;
                if (estimate < x) low = t;
                else high = t;
                t = (high - low) * .5 + low;
            }
            return t;
        }
    }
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

    // Sample each track once per ScheduleAnimation call. A signal returning
    // null omits that track even when a fixed value was supplied.
    public IReadOnlySignal<RectAnimation?>? RectSignal { get; init; }
    public IReadOnlySignal<OffsetAnimation?>? OffsetSignal { get; init; }
    public IReadOnlySignal<OpacityAnimation?>? OpacitySignal { get; init; }

    internal ManagedWindowAnimationSnapshot Snapshot()
    {
        var rect = RectSignal is null ? Rect : RectSignal.Value;
        var offset = OffsetSignal is null ? Offset : OffsetSignal.Value;
        var opacity = OpacitySignal is null ? Opacity : OpacitySignal.Value;
        return new() {
            Channel = Channel,
            Rect = rect is null ? null : new() {
                From = rect.From, To = rect.To, Duration = rect.Milliseconds,
                Easing = rect.Easing, Mode = rect.GeometryMode(ManagedWindowAnimationMode.Override),
            },
            Offset = offset is null ? null : new() {
                From = offset.From, To = offset.To, Duration = offset.Milliseconds,
                Easing = offset.Easing, Mode = offset.GeometryMode(ManagedWindowAnimationMode.Add),
            },
            Opacity = opacity is null ? null : new() {
                From = opacity.From, To = opacity.To, Duration = opacity.Milliseconds,
                Easing = opacity.Easing, Mode = opacity.Mode ?? ManagedWindowAnimationMode.Multiply,
            },
        };
    }
}
