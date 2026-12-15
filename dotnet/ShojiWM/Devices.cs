using ShojiWM.Wire;

namespace ShojiWM;

public sealed record DeviceChange<T>(
    IReadOnlyDictionary<string, T> Current,
    IReadOnlyDictionary<string, T> Added,
    IReadOnlyDictionary<string, T> Removed,
    IReadOnlyDictionary<string, T> Changed);

public interface IInputDevices
{
    IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot> Current { get; }
    KeyboardLayoutSnapshot? Layout { get; }
    void Configure(Func<IReadOnlyDictionary<string, RuntimeInputDeviceSnapshot>, RuntimeInputConfig> factory);
    void Reconfigure();
    event Action<DeviceChange<RuntimeInputDeviceSnapshot>> Changed;
    event Action<KeyboardLayoutSnapshot> LayoutChanged;
}
