using System.Collections.ObjectModel;
using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed record WireOutputSetting
{
    public required string Key { get; init; }
    public RuntimeOutputMode? Mode { get; init; }
    public string? Source { get; init; }
    public bool Best { get; init; }
    public uint? Width { get; init; }
    public uint? Height { get; init; }
    public double? RefreshRate { get; init; }
    public bool Auto { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public double? Scale { get; init; }
    public RuntimeOutputTransform? Transform { get; init; }
    public RuntimeOutputSubpixel? Subpixel { get; init; }

    internal static WireOutputSetting From(string key, OutputConfig? config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return config switch {
            null => new() { Key = key },
            OutputConfig.Disabled => new() { Key = key, Mode = RuntimeOutputMode.Disabled },
            OutputConfig.Mirror mirror when !string.IsNullOrWhiteSpace(mirror.Source) => new() {
                Key = key, Mode = RuntimeOutputMode.Mirror, Source = mirror.Source, Subpixel = mirror.Subpixel
            },
            OutputConfig.Extend extend when extend.Scale is null || (extend.Scale > 0 && double.IsFinite(extend.Scale.Value)) => new() {
                Key = key, Mode = RuntimeOutputMode.Extend,
                Best = extend.Resolution == OutputResolution.Best,
                Width = extend.Resolution?.Width, Height = extend.Resolution?.Height, RefreshRate = extend.Resolution?.RefreshRate,
                Auto = extend.Position == OutputPosition.Auto, X = extend.Position?.X, Y = extend.Position?.Y,
                Scale = extend.Scale, Transform = extend.Transform, Subpixel = extend.Subpixel
            },
            _ => throw new ArgumentException($"Invalid display configuration for {key}"),
        };
    }
}

internal sealed class OutputRegistry(RuntimeUpdates updates) : IOutputs
{
    private Func<OutputContext, IReadOnlyDictionary<string, OutputConfig?>>? factory;
    private List<WireOutputSetting>? last;
    public OutputContext State { get; private set; } = new(ReadOnlyDictionary<string, WaylandOutputSnapshot>.Empty);
    public event Action<DeviceChange<WaylandOutputSnapshot>>? Changed;

    public void Configure(Func<OutputContext, IReadOnlyDictionary<string, OutputConfig?>> factory)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        Reconfigure();
    }

    public void Reconfigure() => Evaluate(true);

    private void Evaluate(bool force)
    {
        if (factory is null || State.Current.Count == 0) return;
        var next = factory(State).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => WireOutputSetting.From(pair.Key, pair.Value)).ToList();
        if (!force && last is not null && last.SequenceEqual(next)) return;
        updates.SetDisplays(next);
        last = next;
    }

    private static bool Same(WaylandOutputSnapshot a, WaylandOutputSnapshot b) =>
        a.Name == b.Name && a.Description == b.Description && a.Make == b.Make && a.Model == b.Model &&
        a.Serial == b.Serial && a.Connector == b.Connector && a.Enabled == b.Enabled &&
        a.Resolution == b.Resolution && a.Position == b.Position && a.Scale == b.Scale &&
        a.Transform == b.Transform && a.Subpixel == b.Subpixel && a.DetectedSubpixel == b.DetectedSubpixel &&
        a.AvailableModes.SequenceEqual(b.AvailableModes);

    internal void Sync(DeviceStateRequest request)
    {
        var current = request.Context.Displays.ToDictionary().AsReadOnly();
        var change = DeviceDiff.Compare(State.Current, current, Same);
        if (change is null) return;
        State = new(current);
        Evaluate(false);
        Changed?.Invoke(change);
    }

    internal void Clear()
    {
        factory = null;
        Changed = null;
    }
}
