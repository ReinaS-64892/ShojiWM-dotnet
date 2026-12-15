using ShojiWM.Wire;

namespace ShojiWM;

public sealed record OutputResolution
{
    private OutputResolution() { }
    public static OutputResolution Best { get; } = new();
    public static OutputResolution Exact(ushort width, ushort height, double? refreshRate = null)
    {
        ArgumentOutOfRangeException.ThrowIfZero(width);
        ArgumentOutOfRangeException.ThrowIfZero(height);
        if (refreshRate is double hz && (!double.IsFinite(hz) || hz <= 0))
            throw new ArgumentOutOfRangeException(nameof(refreshRate));
        return new() { Width = width, Height = height, RefreshRate = refreshRate };
    }
    public ushort? Width { get; private init; }
    public ushort? Height { get; private init; }
    public double? RefreshRate { get; private init; }
}

public sealed record OutputPosition
{
    private OutputPosition() { }
    public static OutputPosition Auto { get; } = new();
    public static OutputPosition At(int x, int y) => new() { X = x, Y = y };
    public int? X { get; private init; }
    public int? Y { get; private init; }
}

public abstract record OutputConfig
{
    private OutputConfig() { }
    public sealed record Extend : OutputConfig
    {
        public OutputResolution? Resolution { get; init; }
        public OutputPosition? Position { get; init; }
        public double? Scale { get; init; }
        public RuntimeOutputTransform? Transform { get; init; }
        public RuntimeOutputSubpixel? Subpixel { get; init; }
    }
    public sealed record Mirror(string Source, RuntimeOutputSubpixel? Subpixel = null) : OutputConfig;
    public sealed record Disabled : OutputConfig;
}

public sealed record OutputContext(IReadOnlyDictionary<string, WaylandOutputSnapshot> Current)
{
    public IReadOnlyList<WaylandOutputSnapshot> Connected => Current.Values.ToArray();
    public IReadOnlyList<WaylandOutputSnapshot> Outputs => Current.Values.Where(output => output.Enabled).ToArray();
}

public interface IOutputs
{
    OutputContext State { get; }
    void Configure(Func<OutputContext, IReadOnlyDictionary<string, OutputConfig?>> factory);
    void Reconfigure();
    event Action<DeviceChange<WaylandOutputSnapshot>> Changed;
}
