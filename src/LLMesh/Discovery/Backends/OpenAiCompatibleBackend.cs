using System.Net.Http.Headers;
using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models;

namespace LLMesh.Discovery.Backends;

public sealed class OpenAiCompatibleBackend(
    HttpClient httpClient,
    IEnumerable<IBackendMetadataEnricher> enrichers,
    ILogger logger) : ILocalBackend
{
    private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(5);

    private readonly List<IBackendMetadataEnricher> _enrichers = enrichers
        .OrderBy(e => e.Priority)
        .ToList();

    public string Key => "openai-compatible";
    public int Priority => 1000;

    public bool CanHandle(BackendConfig backend)
    {
        if (string.IsNullOrWhiteSpace(backend.BaseUrl))
            return false;

        if (string.IsNullOrWhiteSpace(backend.Type))
            return true;

        string requestedType = backend.Type.Trim();
        if (string.Equals(requestedType, Key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requestedType, "openai", StringComparison.OrdinalIgnoreCase))
            return true;

        return _enrichers.Any(e => e.MatchesType(requestedType));
    }

    public async Task<BackendPollResult> PollAsync(BackendConfig backend, CancellationToken cancellationToken)
    {
        string baseUrl = backend.BaseUrl.TrimEnd('/');
        string modelsUrl = $"{baseUrl}/models";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ModelsTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
            if (!string.IsNullOrWhiteSpace(backend.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", backend.ApiKey);

            using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Backend {Name} ({Url}) returned {StatusCode}", backend.Name, modelsUrl, response.StatusCode);
                return BackendPollResult.Offline(backend.Name);
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);

            List<DiscoveredModelEntry> parsedModels = OpenAiModelParser.ParseModelsPayload(document.RootElement, backend, baseUrl);
            if (parsedModels.Count > 0)
            {
                string? nativeRootUrl = OpenAiModelParser.TryGetNativeRootUrl(baseUrl, out string parsedRootUrl)
                    ? parsedRootUrl
                    : null;

                var enrichmentContext = new BackendEnrichmentContext
                {
                    Backend = backend,
                    BaseUrl = baseUrl,
                    NativeRootUrl = nativeRootUrl,
                    Models = parsedModels
                };

                foreach (IBackendMetadataEnricher enricher in _enrichers)
                {
                    if (enricher.CanEnrich(enrichmentContext))
                        await enricher.EnrichAsync(enrichmentContext, cancellationToken);
                }
            }

            List<BackendModel> models = parsedModels.Select(p => p.Model).ToList();
            return BackendPollResult.Success(backend.Name, models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Local backend {Name} at {Url} is unreachable.", backend.Name, modelsUrl);
            return BackendPollResult.Offline(backend.Name);
        }
    }
}
