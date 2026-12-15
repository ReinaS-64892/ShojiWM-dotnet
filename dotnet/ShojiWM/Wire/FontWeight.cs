using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShojiWM.Wire;

[JsonConverter(typeof(FontWeightConverter))]
public sealed record FontWeight
{
    public int? Number { get; init; }
    public string? Keyword { get; init; }

    public static implicit operator FontWeight(int weight) => new() { Number = weight };
    public static implicit operator FontWeight(string weight) => new() { Keyword = weight };

    public void Validate()
    {
        if ((Number, Keyword) is (>= 0 and <= ushort.MaxValue, null) or
            (null, "normal" or "medium" or "semibold" or "bold")) return;
        throw new ArgumentException("FontWeight must be a 16-bit unsigned integer or a supported weight name");
    }
}

internal sealed class FontWeightConverter : JsonConverter<FontWeight>
{
    public override FontWeight Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        FontWeight value = reader.TokenType switch {
            JsonTokenType.Number when reader.TryGetInt32(out var n) => n,
            JsonTokenType.String => reader.GetString()!,
            _ => throw new JsonException("invalid FontWeight"),
        };
        try { value.Validate(); }
        catch (ArgumentException e) { throw new JsonException(e.Message, e); }
        return value;
    }

    public override void Write(Utf8JsonWriter writer, FontWeight value, JsonSerializerOptions options)
    {
        value.Validate();
        if (value.Number is int number) writer.WriteNumberValue(number);
        else writer.WriteStringValue(value.Keyword);
    }
}
