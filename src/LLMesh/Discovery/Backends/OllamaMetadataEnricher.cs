using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public sealed class OllamaMetadataEnricher(HttpClient httpClient, ILogger logger) : IBackendMetadataEnricher
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, OllamaShowMetadata> _staticInfoCache =
        new ConcurrentDictionary<string, OllamaShowMetadata>(StringComparer.OrdinalIgnoreCase);

    public string Key => "ollama";
    public int Priority => 300;

    public bool MatchesType(string backendType)
    {
        return string.Equals(backendType, "ollama", StringComparison.OrdinalIgnoreCase);
    }

    public bool CanEnrich(BackendEnrichmentContext context)
    {
        if (!context.HasNativeRootUrl)
            return false;

        if (context.HasExplicitType && !MatchesType(context.Backend.Type!) && !context.MatchesType("openai", "openai-compatible"))
            return false;

        if (context.AnyMissingContextLength || context.AnyMissingModality)
            return true;

        return context.AnyMissingMaxCompletionTokens && LooksLikeOllama(context);
    }

    public async Task EnrichAsync(BackendEnrichmentContext context, CancellationToken cancellationToken)
    {
        string rootUrl = context.NativeRootUrl!;
        string? apiKey = context.Backend.ApiKey;

        bool ollamaConfirmed = false;
        if (context.AnyMissingContextLength)
            ollamaConfirmed = await TryEnrichFromPsAsync(context.Models, rootUrl, apiKey, cancellationToken);

        bool looksLikeOllama = ollamaConfirmed || LooksLikeOllama(context);

        if (looksLikeOllama && (context.AnyMissingContextLength || context.AnyMissingModality || context.AnyMissingMaxCompletionTokens))
            await TryEnrichFromShowAsync(context.Models, rootUrl, apiKey, cancellationToken);
    }

    private bool LooksLikeOllama(BackendEnrichmentContext context)
    {
        return (context.HasExplicitType && MatchesType(context.Backend.Type!)) ||
            context.Models.Any(p => string.Equals(p.OwnedBy, "library", StringComparison.OrdinalIgnoreCase)) ||
            context.Backend.Name.Contains("ollama", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> TryEnrichFromPsAsync(
        List<DiscoveredModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument? doc = await BackendHttpHelper.GetJsonAsync(httpClient, $"{rootUrl}/api/ps", apiKey, ProbeTimeout, cancellationToken);
            if (doc == null || !doc.RootElement.TryGetProperty("models", out JsonElement modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
                return false;

            var contextById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in modelsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                int? ctx = JsonParsingHelper.TryReadPositiveIntProperty(item, "context_length");
                if (!ctx.HasValue)
                    continue;

                string? name = JsonParsingHelper.TryReadNonEmptyString(item, "name");
                string? model = JsonParsingHelper.TryReadNonEmptyString(item, "model");
                if (!string.IsNullOrWhiteSpace(name))
                    contextById[name] = ctx.Value;
                if (!string.IsNullOrWhiteSpace(model))
                    contextById[model] = ctx.Value;
            }

            foreach (DiscoveredModelEntry entry in parsedModels)
            {
                if (!entry.Model.ContextLength.HasValue && contextById.TryGetValue(entry.Model.Id, out int ctx))
                {
                    entry.Model.ContextLength = ctx;
                    entry.OnlyTrainContext = false;
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Ollama /api/ps probe failed at {RootUrl}.", rootUrl);
            return false;
        }
    }

    private async Task TryEnrichFromShowAsync(
        List<DiscoveredModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        List<DiscoveredModelEntry> targets = parsedModels
            .Where(p => !p.Model.ContextLength.HasValue || !p.HasModality || !p.Model.MaxCompletionTokens.HasValue)
            .ToList();

        if (targets.Count == 0)
            return;

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = new List<Task>(targets.Count);

        foreach (DiscoveredModelEntry entry in targets)
        {
            tasks.Add(Task.Run(async () =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    string cacheKey = $"{rootUrl}|{entry.Model.Id}";
                    if (_staticInfoCache.TryGetValue(cacheKey, out OllamaShowMetadata? cachedInfo))
                    {
                        ApplyOllamaMetadata(entry, cachedInfo);
                        return;
                    }

                    var payload = new { model = entry.Model.Id };
                    using JsonDocument? doc = await BackendHttpHelper.PostJsonAsync(httpClient, $"{rootUrl}/api/show", payload, apiKey, ProbeTimeout, cancellationToken);
                    if (doc == null)
                        return;

                    int? parsedCtx = ParseShowContextLength(doc.RootElement);
                    int? parsedMaxCompletion = ParseShowMaxCompletionTokens(doc.RootElement);
                    ModalityInfo? parsedModality = ParseShowModality(doc.RootElement);

                    var info = new OllamaShowMetadata
                    {
                        ContextLength = parsedCtx,
                        MaxCompletionTokens = parsedMaxCompletion,
                        Modality = parsedModality?.Modality,
                        InputModalities = parsedModality?.InputModalities,
                        OutputModalities = parsedModality?.OutputModalities
                    };
                    _staticInfoCache[cacheKey] = info;
                    ApplyOllamaMetadata(entry, info);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Ollama /api/show probe failed for {Model} at {RootUrl}.", entry.Model.Id, rootUrl);
                }
                finally
                {
                    throttle.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);
    }

    private static void ApplyOllamaMetadata(DiscoveredModelEntry entry, OllamaShowMetadata info)
    {
        if (!entry.Model.ContextLength.HasValue && info.ContextLength.HasValue)
        {
            entry.Model.ContextLength = info.ContextLength.Value;
            entry.OnlyTrainContext = false;
        }

        if (!entry.Model.MaxCompletionTokens.HasValue && info.MaxCompletionTokens.HasValue)
            entry.Model.MaxCompletionTokens = info.MaxCompletionTokens.Value;

        if (!entry.HasModality && !string.IsNullOrWhiteSpace(info.Modality))
        {
            entry.Model.Modality = info.Modality;
            entry.Model.InputModalities = info.InputModalities != null ? new List<string>(info.InputModalities) : null;
            entry.Model.OutputModalities = info.OutputModalities != null ? new List<string>(info.OutputModalities) : null;
            entry.HasModality = true;
        }
    }

    private static ModalityInfo? ParseShowModality(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("capabilities", out JsonElement capabilities) &&
            capabilities.ValueKind == JsonValueKind.Array)
            return ModalityParser.ParseCapabilitiesArray(capabilities);

        if (root.TryGetProperty("model_info", out JsonElement modelInfo) &&
            modelInfo.ValueKind == JsonValueKind.Object)
        {
            var inputs = new List<string> { "text" };
            bool detectedMultimodal = false;

            foreach (JsonProperty property in modelInfo.EnumerateObject())
            {
                string key = property.Name.ToLowerInvariant();
                if (key.Contains(".vision.", StringComparison.Ordinal) ||
                    key.StartsWith("clip.", StringComparison.Ordinal) ||
                    key == "projector_type")
                {
                    ModalityParser.AddUnique(inputs, "image");
                    detectedMultimodal = true;
                }
                else if (key.Contains(".audio.", StringComparison.Ordinal))
                {
                    ModalityParser.AddUnique(inputs, "audio");
                    detectedMultimodal = true;
                }
            }

            if (detectedMultimodal)
                return ModalityParser.Build(inputs, new List<string> { "text" });

            return ModalityParser.Build(new List<string> { "text" }, new List<string> { "text" });
        }

        return null;
    }

    private static int? ParseShowContextLength(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        int? numCtx = TryParsePositiveParameter(root, "num_ctx");
        if (numCtx.HasValue)
            return numCtx.Value;

        if (root.TryGetProperty("model_info", out JsonElement modelInfo) &&
            modelInfo.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in modelInfo.EnumerateObject())
            {
                bool isContextKey =
                    string.Equals(property.Name, "context_length", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase);

                if (isContextKey && JsonParsingHelper.TryReadPositiveInt(property.Value, out int infoCtx))
                    return infoCtx;
            }
        }

        return null;
    }

    private static int? ParseShowMaxCompletionTokens(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        return TryParsePositiveParameter(root, "num_predict");
    }

    private static int? TryParsePositiveParameter(JsonElement root, string parameterName)
    {
        if (root.TryGetProperty("parameters", out JsonElement parametersElement) &&
            parametersElement.ValueKind == JsonValueKind.String)
        {
            string? parameters = parametersElement.GetString();
            if (!string.IsNullOrWhiteSpace(parameters))
            {
                foreach (string rawLine in parameters.Split('\n'))
                {
                    string line = rawLine.Trim();
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 &&
                        string.Equals(parts[0], parameterName, StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
                        value > 0)
                        return value;
                }
            }
        }

        return null;
    }

    private sealed class OllamaShowMetadata
    {
        public int? ContextLength { get; set; }
        public int? MaxCompletionTokens { get; set; }
        public string? Modality { get; set; }
        public List<string>? InputModalities { get; set; }
        public List<string>? OutputModalities { get; set; }
    }
}
