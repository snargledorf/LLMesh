using System.Text.Json;
using LLMesh.Models;

namespace LLMesh.Discovery.Backends;

public sealed class ModalityInfo
{
    public string Modality { get; set; } = string.Empty;
    public List<string> InputModalities { get; set; } = new List<string>();
    public List<string> OutputModalities { get; set; } = new List<string>();
}

public static class ModalityParser
{
    public static void Apply(BackendModel model, ModalityInfo modality)
    {
        model.Modality = modality.Modality;
        model.InputModalities = new List<string>(modality.InputModalities);
        model.OutputModalities = new List<string>(modality.OutputModalities);
    }

    public static ModalityInfo? ExtractModality(JsonElement item)
    {
        if (item.TryGetProperty("architecture", out JsonElement architecture) &&
            architecture.ValueKind == JsonValueKind.Object)
        {
            ModalityInfo? fromArch = ParseStructuredModality(architecture);
            if (fromArch != null)
                return fromArch;
        }

        ModalityInfo? fromTopLevel = ParseStructuredModality(item);
        if (fromTopLevel != null)
            return fromTopLevel;

        if (item.TryGetProperty("modalities", out JsonElement modalities) &&
            modalities.ValueKind == JsonValueKind.Object)
            return ParseModalityFlagsObject(modalities);

        if (item.TryGetProperty("meta", out JsonElement meta) &&
            meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("modalities", out JsonElement metaModalities) &&
            metaModalities.ValueKind == JsonValueKind.Object)
            return ParseModalityFlagsObject(metaModalities);

        string? type = JsonParsingHelper.TryReadNonEmptyString(item, "type");
        if (item.TryGetProperty("capabilities", out JsonElement capabilities))
        {
            if (capabilities.ValueKind == JsonValueKind.Object && HasAnyModalityFlag(capabilities))
            {
                ModalityInfo fromCaps = ParseModalityFlagsObject(capabilities);
                if (string.Equals(type, "vlm", StringComparison.OrdinalIgnoreCase))
                    AddUnique(fromCaps.InputModalities, "image");

                if (string.Equals(type, "embeddings", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(type, "embedding", StringComparison.OrdinalIgnoreCase))
                    fromCaps.OutputModalities = new List<string> { "embeddings" };

                return Build(fromCaps.InputModalities, fromCaps.OutputModalities);
            }

            if (capabilities.ValueKind == JsonValueKind.Array)
                return ParseCapabilitiesArray(capabilities);
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            if (string.Equals(type, "vlm", StringComparison.OrdinalIgnoreCase))
                return Build(new List<string> { "text", "image" }, new List<string> { "text" });

            if (string.Equals(type, "embeddings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "embedding", StringComparison.OrdinalIgnoreCase))
                return Build(new List<string> { "text" }, new List<string> { "embeddings" });

            if (string.Equals(type, "llm", StringComparison.OrdinalIgnoreCase))
                return Build(new List<string> { "text" }, new List<string> { "text" });
        }

        return null;
    }

    public static ModalityInfo? ParseStructuredModality(JsonElement obj)
    {
        List<string>? inputs = JsonParsingHelper.TryReadStringArray(obj, "input_modalities");
        List<string>? outputs = JsonParsingHelper.TryReadStringArray(obj, "output_modalities");
        string? rawModality = JsonParsingHelper.TryReadNonEmptyString(obj, "modality");

        if (inputs == null && outputs == null && string.IsNullOrWhiteSpace(rawModality))
            return null;

        if (!string.IsNullOrWhiteSpace(rawModality) && rawModality.Contains("->", StringComparison.Ordinal))
        {
            string[] sides = rawModality.Split("->", 2, StringSplitOptions.TrimEntries);
            if (inputs == null && sides.Length >= 1)
                inputs = SplitModalitySide(sides[0]);
            if (outputs == null && sides.Length >= 2)
                outputs = SplitModalitySide(sides[1]);
        }

        List<string> normalizedInputs = NormalizeModalities(inputs, "text");
        List<string> normalizedOutputs = NormalizeModalities(outputs, "text");
        string resolvedModality = !string.IsNullOrWhiteSpace(rawModality)
            ? rawModality.Trim().ToLowerInvariant()
            : $"{string.Join('+', normalizedInputs)}->{string.Join('+', normalizedOutputs)}";

        return new ModalityInfo
        {
            Modality = resolvedModality,
            InputModalities = normalizedInputs,
            OutputModalities = normalizedOutputs
        };
    }

    public static ModalityInfo ParseModalityFlagsObject(JsonElement obj)
    {
        var inputs = new List<string> { "text" };
        var outputs = new List<string> { "text" };

        if (JsonParsingHelper.IsTrueFlag(obj, "vision") || JsonParsingHelper.IsTrueFlag(obj, "image"))
            AddUnique(inputs, "image");
        if (JsonParsingHelper.IsTrueFlag(obj, "audio"))
            AddUnique(inputs, "audio");
        if (JsonParsingHelper.IsTrueFlag(obj, "video"))
            AddUnique(inputs, "video");
        if (JsonParsingHelper.IsTrueFlag(obj, "file"))
            AddUnique(inputs, "file");

        return Build(inputs, outputs);
    }

    public static ModalityInfo ParseCapabilitiesArray(JsonElement array)
    {
        var inputs = new List<string> { "text" };
        bool hasCompletion = false;
        bool hasEmbedding = false;

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;

            string cap = (item.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (cap == "vision" || cap == "image")
                AddUnique(inputs, "image");
            else if (cap == "audio")
                AddUnique(inputs, "audio");
            else if (cap == "video")
                AddUnique(inputs, "video");
            else if (cap == "completion" || cap == "chat")
                hasCompletion = true;
            else if (cap == "embedding" || cap == "embeddings")
                hasEmbedding = true;
        }

        List<string> outputs = hasEmbedding && !hasCompletion
            ? new List<string> { "embeddings" }
            : new List<string> { "text" };

        return Build(inputs, outputs);
    }

    public static ModalityInfo Build(List<string> inputs, List<string> outputs)
    {
        List<string> normalizedInputs = NormalizeModalities(inputs, "text");
        List<string> normalizedOutputs = NormalizeModalities(outputs, "text");

        return new ModalityInfo
        {
            Modality = $"{string.Join('+', normalizedInputs)}->{string.Join('+', normalizedOutputs)}",
            InputModalities = normalizedInputs,
            OutputModalities = normalizedOutputs
        };
    }

    public static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase))
            list.Add(value);
    }

    private static bool HasAnyModalityFlag(JsonElement obj)
    {
        return obj.TryGetProperty("vision", out _) ||
            obj.TryGetProperty("image", out _) ||
            obj.TryGetProperty("audio", out _) ||
            obj.TryGetProperty("video", out _) ||
            obj.TryGetProperty("file", out _);
    }

    private static List<string> SplitModalitySide(string side)
    {
        var result = new List<string>();
        foreach (string token in side.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            AddUnique(result, token.ToLowerInvariant());

        return result;
    }

    private static List<string> NormalizeModalities(List<string>? values, string fallback)
    {
        var normalized = new List<string>();
        if (values != null)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    AddUnique(normalized, value.Trim().ToLowerInvariant());
            }
        }

        if (normalized.Count == 0)
            normalized.Add(fallback);

        return normalized;
    }
}
