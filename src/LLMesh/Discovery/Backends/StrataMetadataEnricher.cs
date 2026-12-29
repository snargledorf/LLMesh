using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public sealed class StrataMetadataEnricher(HttpClient httpClient, ILogger logger) : IBackendMetadataEnricher
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public string Key => "strata";
    public int Priority => 150;

    public bool MatchesType(string backendType)
    {
        return string.Equals(backendType, "strata", StringComparison.OrdinalIgnoreCase);
    }

    public bool CanEnrich(BackendEnrichmentContext context)
    {
        if (!context.HasNativeRootUrl)
            return false;

        if (context.HasExplicitType && !MatchesType(context.Backend.Type!) && !context.MatchesType("openai", "openai-compatible"))
            return false;

        bool isStrata =
            (context.HasExplicitType && MatchesType(context.Backend.Type!)) ||
            context.Models.Any(p => string.Equals(p.OwnedBy, "strata", StringComparison.OrdinalIgnoreCase)) ||
            context.Backend.Name.Contains("strata", StringComparison.OrdinalIgnoreCase);

        if (!isStrata)
            return false;

        return context.Models.Any(NeedsPropsEnrichment);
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
                if (IsImageGenerationModel(entry))
                    continue;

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
            logger.LogDebug(ex, "Strata /props probe failed at {RootUrl}.", rootUrl);
        }
    }

    private static bool IsImageGenerationModel(DiscoveredModelEntry entry)
    {
        return entry.Model.OutputModalities != null &&
            entry.Model.OutputModalities.Contains("image", StringComparer.OrdinalIgnoreCase) &&
            !entry.Model.OutputModalities.Contains("text", StringComparer.OrdinalIgnoreCase);
    }

    private static bool NeedsPropsEnrichment(DiscoveredModelEntry entry)
    {
        return !IsImageGenerationModel(entry) &&
            (!entry.Model.ContextLength.HasValue ||
             entry.OnlyTrainContext ||
             !entry.HasModality ||
             !entry.Model.MaxCompletionTokens.HasValue);
    }
}
