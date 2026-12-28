using System.Globalization;
using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public static class JsonParsingHelper
{
    public static string? TryReadNonEmptyString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    public static int? TryReadPositiveIntProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && TryReadPositiveInt(prop, out int value))
            return value;

        return null;
    }

    public static bool TryReadPositiveInt(JsonElement element, out int value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt32(out value) && value > 0;

        if (element.ValueKind == JsonValueKind.String)
        {
            string? text = element.GetString();
            return !string.IsNullOrWhiteSpace(text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                value > 0;
        }

        return false;
    }

    public static List<string>? TryReadStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        foreach (JsonElement item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    ModalityParser.AddUnique(list, value.Trim().ToLowerInvariant());
            }
        }

        return list.Count > 0 ? list : null;
    }

    public static bool IsTrueFlag(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;
    }
}
