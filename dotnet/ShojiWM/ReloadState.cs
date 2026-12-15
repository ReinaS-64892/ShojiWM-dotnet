using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ShojiWM;

/// Collect a snapshot for one reload attempt. The current generation stays live.
public sealed class RuntimePersistEvent
{
    private Dictionary<string, byte[]>? values = new(StringComparer.Ordinal);
    internal RuntimePersistEvent() { }
    private Dictionary<string, byte[]> Values =>
        values ?? throw new InvalidOperationException("The reload snapshot is closed");

    public void Persist<T>(string key, T value) =>
        Values[key] = JsonSerializer.SerializeToUtf8Bytes(value, ReloadJson.Options<T>());

    public void Persist<T>(string key, T value, JsonTypeInfo<T> type) =>
        Values[key] = JsonSerializer.SerializeToUtf8Bytes(value, type);

    public bool Delete(string key) => Values.Remove(key);

    internal IReadOnlyDictionary<string, byte[]> Finish()
    {
        var result = Values;
        values = null;
        return result;
    }
}

/// Read a generation-independent copy of the previous configuration's state.
public sealed class RuntimeEnableEvent
{
    private readonly IReadOnlyDictionary<string, byte[]>? values;
    internal RuntimeEnableEvent(string reason, IReadOnlyDictionary<string, byte[]>? values)
    {
        Reason = reason;
        this.values = values;
    }

    public string Reason { get; }
    public bool IsReloading => Reason == "reload";
    public bool Has(string key) => values?.ContainsKey(key) == true;

    public T? Restore<T>(string key, JsonTypeInfo<T> type) =>
        values is not null && values.TryGetValue(key, out var bytes)
            ? JsonSerializer.Deserialize(bytes, type)
            : default;

    public T? Restore<T>(string key) =>
        values is not null && values.TryGetValue(key, out var bytes)
            ? JsonSerializer.Deserialize<T>(bytes, ReloadJson.Options<T>())
            : default;
}

// Reflection-generated accessors for collectible types can keep the retiring
// assembly alive. Use the configuration's source-generated metadata instead.
internal sealed class ReloadJson : DefaultJsonTypeInfoResolver
{
    private static void Check(Type type)
    {
        if (type.IsCollectible)
            throw new NotSupportedException($"Pass source-generated JsonTypeInfo for reload state type '{type}'");
    }

    public override JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options)
    {
        Check(type);
        return base.GetTypeInfo(type, options);
    }

    internal static JsonSerializerOptions Options<T>()
    {
        Check(typeof(T));
        return new() { TypeInfoResolver = new ReloadJson() };
    }
}
