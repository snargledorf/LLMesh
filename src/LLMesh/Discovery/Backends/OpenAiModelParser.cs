using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models;

namespace LLMesh.Discovery.Backends;

public static class OpenAiModelParser
{
    public static List<DiscoveredModelEntry> ParseModelsPayload(
        JsonElement root,
        BackendConfig backend,
        string baseUrl)
    {
        var entries = new List<DiscoveredModelEntry>();
        if (root.ValueKind != JsonValueKind.Object)
            return entries;

        JsonElement listElement = default;
        bool foundList = root.TryGetProperty("data", out listElement) && listElement.ValueKind == JsonValueKind.Array;
        if (!foundList)
            foundList = root.TryGetProperty("models", out listElement) && listElement.ValueKind == JsonValueKind.Array;

        if (!foundList)
            return entries;

        foreach (JsonElement item in listElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string? id = JsonParsingHelper.TryReadNonEmptyString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                continue;

            long created = 0;
            if (item.TryGetProperty("created", out JsonElement createdProp) &&
                createdProp.ValueKind == JsonValueKind.Number &&
                createdProp.TryGetInt64(out long parsedCreated))
                created = parsedCreated;

            string? name = JsonParsingHelper.TryReadNonEmptyString(item, "name");
            string? description = JsonParsingHelper.TryReadNonEmptyString(item, "description");
            string? ownedBy = JsonParsingHelper.TryReadNonEmptyString(item, "owned_by");
            (int? contextLength, bool onlyTrainContext) = ExtractContextLength(item);
            int? maxCompletionTokens = ExtractMaxCompletionTokens(item);
            ModalityInfo? modality = ModalityParser.ExtractModality(item);

            var model = new BackendModel
            {
                Id = id,
                Name = name,
                Description = description,
                BackendName = backend.Name,
                BackendBaseUrl = baseUrl,
                ApiKey = backend.ApiKey,
                Created = created,
                ContextLength = contextLength,
                MaxCompletionTokens = maxCompletionTokens
            };

            if (modality != null)
                ModalityParser.Apply(model, modality);

            entries.Add(new DiscoveredModelEntry
            {
                Model = model,
                OwnedBy = ownedBy,
                OnlyTrainContext = onlyTrainContext,
                HasModality = modality != null
            });
        }

        return entries;
    }

    public static (int? ContextLength, bool OnlyTrainContext) ExtractContextLength(JsonElement item)
    {
        int? loadedCtx = JsonParsingHelper.TryReadPositiveIntProperty(item, "loaded_context_length");
        if (loadedCtx.HasValue)
            return (loadedCtx.Value, false);

        int? contextLength = JsonParsingHelper.TryReadPositiveIntProperty(item, "context_length");
        if (contextLength.HasValue)
            return (contextLength.Value, false);

        if (item.TryGetProperty("top_provider", out JsonElement topProvider) &&
            topProvider.ValueKind == JsonValueKind.Object)
        {
            int? providerCtx = JsonParsingHelper.TryReadPositiveIntProperty(topProvider, "context_length");
            if (providerCtx.HasValue)
                return (providerCtx.Value, false);
        }

        int? maxModelLen = JsonParsingHelper.TryReadPositiveIntProperty(item, "max_model_len");
        if (maxModelLen.HasValue)
            return (maxModelLen.Value, false);

        int? maxContextLength = JsonParsingHelper.TryReadPositiveIntProperty(item, "max_context_length");
        if (maxContextLength.HasValue)
            return (maxContextLength.Value, false);

        if (item.TryGetProperty("limit", out JsonElement limit) &&
            limit.ValueKind == JsonValueKind.Object)
        {
            int? limitCtx = JsonParsingHelper.TryReadPositiveIntProperty(limit, "context");
            if (limitCtx.HasValue)
                return (limitCtx.Value, false);
        }

        int? contextWindow = JsonParsingHelper.TryReadPositiveIntProperty(item, "context_window");
        if (contextWindow.HasValue)
            return (contextWindow.Value, false);

        int? nCtx = JsonParsingHelper.TryReadPositiveIntProperty(item, "n_ctx");
        if (nCtx.HasValue)
            return (nCtx.Value, false);

        if (item.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object)
        {
            int? metaCtx = JsonParsingHelper.TryReadPositiveIntProperty(meta, "n_ctx");
            if (metaCtx.HasValue)
                return (metaCtx.Value, false);

            int? metaTrainCtx = JsonParsingHelper.TryReadPositiveIntProperty(meta, "n_ctx_train");
            if (metaTrainCtx.HasValue)
                return (metaTrainCtx.Value, true);
        }

        return (null, false);
    }

    public static int? ExtractMaxCompletionTokens(JsonElement item)
    {
        int? direct = JsonParsingHelper.TryReadPositiveIntProperty(item, "max_completion_tokens");
        if (direct.HasValue)
            return direct.Value;

        if (item.TryGetProperty("top_provider", out JsonElement topProvider) &&
            topProvider.ValueKind == JsonValueKind.Object)
        {
            int? providerMax = JsonParsingHelper.TryReadPositiveIntProperty(topProvider, "max_completion_tokens");
            if (providerMax.HasValue)
                return providerMax.Value;
        }

        int? maxOutputTokens = JsonParsingHelper.TryReadPositiveIntProperty(item, "max_output_tokens");
        if (maxOutputTokens.HasValue)
            return maxOutputTokens.Value;

        int? outputTokenLimit = JsonParsingHelper.TryReadPositiveIntProperty(item, "output_token_limit")
            ?? JsonParsingHelper.TryReadPositiveIntProperty(item, "outputTokenLimit");
        if (outputTokenLimit.HasValue)
            return outputTokenLimit.Value;

        if (item.TryGetProperty("limit", out JsonElement limit) &&
            limit.ValueKind == JsonValueKind.Object)
        {
            int? limitOutput = JsonParsingHelper.TryReadPositiveIntProperty(limit, "output");
            if (limitOutput.HasValue)
                return limitOutput.Value;
        }

        if (item.TryGetProperty("per_request_limits", out JsonElement perRequestLimits) &&
            perRequestLimits.ValueKind == JsonValueKind.Object)
        {
            int? perRequestCompletion = JsonParsingHelper.TryReadPositiveIntProperty(perRequestLimits, "completion_tokens");
            if (perRequestCompletion.HasValue)
                return perRequestCompletion.Value;
        }

        int? nPredict = JsonParsingHelper.TryReadPositiveIntProperty(item, "n_predict");
        if (nPredict.HasValue)
            return nPredict.Value;

        if (item.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object)
        {
            int? metaMaxCompletion = JsonParsingHelper.TryReadPositiveIntProperty(meta, "max_completion_tokens")
                ?? JsonParsingHelper.TryReadPositiveIntProperty(meta, "max_output_tokens")
                ?? JsonParsingHelper.TryReadPositiveIntProperty(meta, "n_predict");
            if (metaMaxCompletion.HasValue)
                return metaMaxCompletion.Value;

            if (meta.TryGetProperty("llamaswap", out JsonElement llamaSwap) &&
                llamaSwap.ValueKind == JsonValueKind.Object)
            {
                int? llamaSwapMaxOut = JsonParsingHelper.TryReadPositiveIntProperty(llamaSwap, "max_output_tokens");
                if (llamaSwapMaxOut.HasValue)
                    return llamaSwapMaxOut.Value;
            }
        }

        return null;
    }

    public static bool TryGetNativeRootUrl(string baseUrl, out string rootUrl)
    {
        rootUrl = string.Empty;
        if (!baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return false;

        if (baseUrl.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            return false;

        rootUrl = baseUrl[..^3].TrimEnd('/');
        return !string.IsNullOrWhiteSpace(rootUrl);
    }
}
