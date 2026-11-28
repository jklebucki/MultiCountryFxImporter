using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

/// <summary>
/// Reads IFS flags that arrive as "TRUE"/"FALSE" strings, JSON booleans, numbers or null. Anything unknown is false,
/// so an unexpected value never breaks reading the currency list (imports depend on it).
/// </summary>
public sealed class LenientBooleanConverter : JsonConverter<bool>
{
    public override bool HandleNull => true;

    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False:
            case JsonTokenType.Null:
                return false;
            case JsonTokenType.Number:
                return reader.TryGetInt64(out var number) && number != 0;
            case JsonTokenType.String:
                var text = reader.GetString()?.Trim();
                return string.Equals(text, "TRUE", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(text, "Y", StringComparison.OrdinalIgnoreCase) ||
                       text == "1";
            default:
                reader.Skip();
                return false;
        }
    }

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
        => writer.WriteBooleanValue(value);
}
