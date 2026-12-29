using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public sealed class LlamaCppMetadataEnricher(HttpClient httpClient, ILogger logger) : IBackendMetadataEnricher
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public string Key => "llamacpp";
    public int Priority => 200;

    public bool MatchesType(string backendType)
    {
        return string.Equals(backendType, "llamacpp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backendType, "llama.cpp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backendType, "llama-server", StringComparison.OrdinalIgnoreCase);
    }

    public bool CanEnrich(BackendEnrichmentContext context)
    {
        if (!context.HasNativeRootUrl || (!context.NeedsAnyEnrichment && !context.AnyMissingMaxCompletionTokens))
            return false;

        if (context.HasExplicitType)
        {
            if (MatchesType(context.Backend.Type!))
                return true;

            if (!context.MatchesType("openai", "openai-compatible"))
                return false;
        }

        return context.Models.Any(p => string.Equals(p.OwnedBy, "llamacpp", StringComparison.OrdinalIgnoreCase)) ||
            context.AnyOnlyTrainContext ||
            context.Backend.Name.Contains("llama.cpp", StringComparison.OrdinalIgnoreCase) ||
            context.Backend.Name.Contains("llama-server", StringComparison.OrdinalIgnoreCase);
    }

    public async Task EnrichAsync(BackendEnrichmentContext context, CancellationToken cancellationToken)
    {
        string rootUrl = context.NativeRootUrl!;
        string? apiKey = context.Backend.ApiKey;

        try
        {
            using JsonDocument? doc = await BackendHttpHelper.GetJsonAsync(httpClient, $"{rootUrl}/props", apiKey, ProbeTimeout, cancellationToken);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            int? activeCtx = null;
            int? nPredict = null;
            if (doc.RootElement.TryGetProperty("default_generation_settings", out JsonElement settings) &&
                settings.ValueKind == JsonValueKind.Object)
            {
                activeCtx = JsonParsingHelper.TryReadPositiveIntProperty(settings, "n_ctx");
                if (settings.TryGetProperty("params", out JsonElement genParams) &&
                    genParams.ValueKind == JsonValueKind.Object)
                    nPredict = JsonParsingHelper.TryReadPositiveIntProperty(genParams, "n_predict");

                nPredict ??= JsonParsingHelper.TryReadPositiveIntProperty(settings, "n_predict");
            }

            ModalityInfo? propsModality = null;
            if (doc.RootElement.TryGetProperty("modalities", out JsonElement modalitiesElement) &&
                modalitiesElement.ValueKind == JsonValueKind.Object)
                propsModality = ModalityParser.ParseModalityFlagsObject(modalitiesElement);

            foreach (DiscoveredModelEntry entry in context.Models)
            {
                if (activeCtx.HasValue && (!entry.Model.ContextLength.HasValue || entry.OnlyTrainContext))
                {
                    entry.Model.ContextLength = activeCtx.Value;
                    entry.OnlyTrainContext = false;
                }

                if (nPredict.HasValue && !entry.Model.MaxCompletionTokens.HasValue)
                    entry.Model.MaxCompletionTokens = nPredict.Value;

                if (propsModality != null && !entry.HasModality)
                {
                    ModalityParser.Apply(entry.Model, propsModality);
                    entry.HasModality = true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "llama.cpp /props probe failed at {RootUrl}.", rootUrl);
        }
    }
}
