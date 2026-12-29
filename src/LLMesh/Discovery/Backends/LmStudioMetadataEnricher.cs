using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public sealed class LmStudioMetadataEnricher(HttpClient httpClient, ILogger logger) : IBackendMetadataEnricher
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public string Key => "lmstudio";
    public int Priority => 100;

    public bool MatchesType(string backendType)
    {
        return string.Equals(backendType, "lmstudio", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backendType, "lm-studio", StringComparison.OrdinalIgnoreCase);
    }

    public bool CanEnrich(BackendEnrichmentContext context)
    {
        if (!context.HasNativeRootUrl)
            return false;

        if (context.HasExplicitType && !MatchesType(context.Backend.Type!) && !context.MatchesType("openai", "openai-compatible"))
            return false;

        if (context.AnyMissingContextLength || context.AnyMissingModality)
            return true;

        return context.HasExplicitType && MatchesType(context.Backend.Type!) && context.AnyMissingMaxCompletionTokens;
    }

    public async Task EnrichAsync(BackendEnrichmentContext context, CancellationToken cancellationToken)
    {
        string rootUrl = context.NativeRootUrl!;
        string? apiKey = context.Backend.ApiKey;

        try
        {
            using JsonDocument? doc = await BackendHttpHelper.GetJsonAsync(httpClient, $"{rootUrl}/api/v1/models", apiKey, ProbeTimeout, cancellationToken)
                ?? await BackendHttpHelper.GetJsonAsync(httpClient, $"{rootUrl}/api/v0/models", apiKey, ProbeTimeout, cancellationToken);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            JsonElement listElement = default;
            bool foundList = doc.RootElement.TryGetProperty("models", out listElement) && listElement.ValueKind == JsonValueKind.Array;
            if (!foundList)
                foundList = doc.RootElement.TryGetProperty("data", out listElement) && listElement.ValueKind == JsonValueKind.Array;

            if (!foundList)
                return;

            var contextById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var maxCompletionById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var modalityById = new Dictionary<string, ModalityInfo>(StringComparer.OrdinalIgnoreCase);
            var nameById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement item in listElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string? key = JsonParsingHelper.TryReadNonEmptyString(item, "key");
                string? id = JsonParsingHelper.TryReadNonEmptyString(item, "id");
                string? displayName = JsonParsingHelper.TryReadNonEmptyString(item, "display_name");
                int? baseCtx = JsonParsingHelper.TryReadPositiveIntProperty(item, "loaded_context_length")
                    ?? JsonParsingHelper.TryReadPositiveIntProperty(item, "max_context_length");
                int? baseMaxCompletion = ExtractMaxCompletionTokens(item);
                ModalityInfo? modality = ModalityParser.ExtractModality(item);

                int? firstLoadedCtx = null;
                int? firstLoadedMaxCompletion = null;
                var loadedInstances = new List<(string? InstanceId, int? ContextLength, int? MaxCompletionTokens)>();
                if (item.TryGetProperty("loaded_instances", out JsonElement instancesElement) &&
                    instancesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement instance in instancesElement.EnumerateArray())
                    {
                        if (instance.ValueKind != JsonValueKind.Object)
                            continue;

                        string? instanceId = JsonParsingHelper.TryReadNonEmptyString(instance, "id");
                        int? instanceCtx = null;
                        int? instanceMaxCompletion = null;
                        if (instance.TryGetProperty("config", out JsonElement configElement) &&
                            configElement.ValueKind == JsonValueKind.Object)
                        {
                            instanceCtx = JsonParsingHelper.TryReadPositiveIntProperty(configElement, "context_length");
                            instanceMaxCompletion = ExtractMaxCompletionTokens(configElement);
                        }

                        if (!firstLoadedCtx.HasValue && instanceCtx.HasValue)
                            firstLoadedCtx = instanceCtx.Value;

                        if (!firstLoadedMaxCompletion.HasValue && instanceMaxCompletion.HasValue)
                            firstLoadedMaxCompletion = instanceMaxCompletion.Value;

                        loadedInstances.Add((instanceId, instanceCtx, instanceMaxCompletion));
                    }
                }

                int? primaryCtx = firstLoadedCtx ?? baseCtx;
                int? primaryMaxCompletion = firstLoadedMaxCompletion ?? baseMaxCompletion;
                if (!string.IsNullOrWhiteSpace(key))
                    RegisterMetadata(key, primaryCtx, primaryMaxCompletion, modality, displayName, contextById, maxCompletionById, modalityById, nameById);

                if (!string.IsNullOrWhiteSpace(id))
                    RegisterMetadata(id, primaryCtx, primaryMaxCompletion, modality, displayName, contextById, maxCompletionById, modalityById, nameById);

                foreach ((string? instanceId, int? instanceCtx, int? instanceMaxCompletion) in loadedInstances)
                {
                    if (!string.IsNullOrWhiteSpace(instanceId))
                        RegisterMetadata(instanceId, instanceCtx ?? baseCtx, instanceMaxCompletion ?? baseMaxCompletion, modality, displayName, contextById, maxCompletionById, modalityById, nameById);
                }
            }

            foreach (DiscoveredModelEntry entry in context.Models)
            {
                if (!entry.Model.ContextLength.HasValue && contextById.TryGetValue(entry.Model.Id, out int ctx))
                {
                    entry.Model.ContextLength = ctx;
                    entry.OnlyTrainContext = false;
                }

                if (!entry.Model.MaxCompletionTokens.HasValue && maxCompletionById.TryGetValue(entry.Model.Id, out int maxCompletion))
                    entry.Model.MaxCompletionTokens = maxCompletion;

                if (!entry.HasModality && modalityById.TryGetValue(entry.Model.Id, out ModalityInfo? modality))
                {
                    ModalityParser.Apply(entry.Model, modality);
                    entry.HasModality = true;
                }

                if (string.IsNullOrWhiteSpace(entry.Model.Name) && nameById.TryGetValue(entry.Model.Id, out string? name))
                    entry.Model.Name = name;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "LM Studio native metadata probe failed at {RootUrl}.", rootUrl);
        }
    }

    private static int? ExtractMaxCompletionTokens(JsonElement obj)
    {
        return OpenAiModelParser.ExtractMaxCompletionTokens(obj)
            ?? JsonParsingHelper.TryReadPositiveIntProperty(obj, "max_predicted_tokens");
    }

    private static void RegisterMetadata(
        string identifier,
        int? contextLength,
        int? maxCompletionTokens,
        ModalityInfo? modality,
        string? displayName,
        Dictionary<string, int> contextById,
        Dictionary<string, int> maxCompletionById,
        Dictionary<string, ModalityInfo> modalityById,
        Dictionary<string, string> nameById)
    {
        if (contextLength.HasValue)
            contextById[identifier] = contextLength.Value;

        if (maxCompletionTokens.HasValue)
            maxCompletionById[identifier] = maxCompletionTokens.Value;

        if (modality != null)
            modalityById[identifier] = modality;

        if (!string.IsNullOrWhiteSpace(displayName))
            nameById[identifier] = displayName;
    }
}
