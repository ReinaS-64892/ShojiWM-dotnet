using System.Collections.ObjectModel;
using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed record WireDeviceSetting
{
    public required string Key { get; init; }
    public RuntimeInputDeviceConfig? Value { get; init; }
}

internal sealed class WireInputSettings
{
    public RuntimeInputDeviceConfig? Global { get; init; }
    public required List<WireDeviceSetting> Devices { get; init; }
}

internal static class DeviceDiff
{
    internal static DeviceChange<T>? Compare<T>(IReadOnlyDictionary<string, T> previous,
        IReadOnlyDictionary<string, T> current, Func<T, T, bool> equal)
    {
        Dictionary<string, T> added = [], removed = [], changed = [];
        foreach (var (key, value) in current) {
            if (!previous.TryGetValue(key, out var before)) added.Add(key, value);
            else if (!equal(before, value)) changed.Add(key, value);
        }
        foreach (var (key, value) in previous)
            if (!current.ContainsKey(key)) removed.Add(key, value);
        return added.Count + changed.Count + removed.Count == 0 ? null : new(current, added, removed, changed);
    }
}

internal sealed class InputRegistry(RuntimeUpdates updates) : IInputDevices
{
    private Func<IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot>, RuntimeInputConfig>? factory;
    private WireInputSettings? last;
    private bool initialized;
    public IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot> Current { get; private set; } =
        ReadOnlyDictionary<string, RuntimeInputDeviceSnapshot>.Empty;
    public KeyboardLayoutSnapshot? Layout { get; private set; }
    public event Action<DeviceChange<RuntimeInputDeviceSnapshot>>? Changed;
    public event Action<KeyboardLayoutSnapshot>? LayoutChanged;

    public void Configure(Func<IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot>, RuntimeInputConfig> factory)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        if (initialized) Reconfigure();
    }

    public void Reconfigure() => Evaluate(true);

    private void Evaluate(bool force)
    {
        if (factory is null) return;
        var config = factory(Current);
        var next = new WireInputSettings {
            Global = config.Global,
            Devices = config.Device.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new WireDeviceSetting { Key = pair.Key, Value = pair.Value }).ToList()
        };
        if (!force && last is not null && last.Global == next.Global && last.Devices.SequenceEqual(next.Devices)) return;
        updates.SetInput(next);
        last = next;
    }

    internal void Sync(DeviceStateRequest request)
    {
        var current = request.Context.Inputs.ToDictionary().AsReadOnly();
        var change = DeviceDiff.Compare(Current, current, static (a, b) => a == b);
        if (change is not null || !initialized) {
            Current = current;
            Evaluate(!initialized);
            initialized = true;
            if (change is not null) Changed?.Invoke(change);
        }
        if (request.Layout is { } layout && Layout != layout) {
            Layout = layout;
            LayoutChanged?.Invoke(layout);
        }
    }

    internal void Clear()
    {
        factory = null;
        Changed = null;
        LayoutChanged = null;
    }
}
