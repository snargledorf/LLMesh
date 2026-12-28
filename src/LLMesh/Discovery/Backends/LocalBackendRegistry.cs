namespace LLMesh.Discovery.Backends;

public static class LocalBackendRegistry
{
    public static IReadOnlyList<IBackendMetadataEnricher> CreateDefaultEnrichers(
        HttpClient httpClient,
        ILoggerFactory loggerFactory)
    {
        return new List<IBackendMetadataEnricher>
        {
            new LmStudioMetadataEnricher(httpClient, loggerFactory.CreateLogger<LmStudioMetadataEnricher>()),
            new StrataMetadataEnricher(httpClient, loggerFactory.CreateLogger<StrataMetadataEnricher>()),
            new LlamaCppMetadataEnricher(httpClient, loggerFactory.CreateLogger<LlamaCppMetadataEnricher>()),
            new OllamaMetadataEnricher(httpClient, loggerFactory.CreateLogger<OllamaMetadataEnricher>())
        };
    }

    public static IReadOnlyList<IBackendMetadataEnricher> CreateDefaultEnrichers(
        HttpClient httpClient,
        ILogger logger)
    {
        return new List<IBackendMetadataEnricher>
        {
            new LmStudioMetadataEnricher(httpClient, logger),
            new StrataMetadataEnricher(httpClient, logger),
            new LlamaCppMetadataEnricher(httpClient, logger),
            new OllamaMetadataEnricher(httpClient, logger)
        };
    }

    public static IReadOnlyList<ILocalBackend> CreateDefaultBackends(
        HttpClient httpClient,
        ILoggerFactory loggerFactory,
        IEnumerable<ILocalBackend>? additionalBackends = null,
        IEnumerable<IBackendMetadataEnricher>? additionalEnrichers = null)
    {
        List<IBackendMetadataEnricher> enrichers = CreateDefaultEnrichers(httpClient, loggerFactory).ToList();
        if (additionalEnrichers != null)
            enrichers.AddRange(additionalEnrichers);

        var backends = new List<ILocalBackend>
        {
            new OpenAiCompatibleBackend(
                httpClient,
                enrichers,
                loggerFactory.CreateLogger<OpenAiCompatibleBackend>())
        };

        if (additionalBackends != null)
            backends.AddRange(additionalBackends);

        return backends;
    }

    public static IReadOnlyList<ILocalBackend> CreateDefaultBackends(
        HttpClient httpClient,
        ILogger logger,
        IEnumerable<ILocalBackend>? additionalBackends = null,
        IEnumerable<IBackendMetadataEnricher>? additionalEnrichers = null)
    {
        List<IBackendMetadataEnricher> enrichers = CreateDefaultEnrichers(httpClient, logger).ToList();
        if (additionalEnrichers != null)
            enrichers.AddRange(additionalEnrichers);

        var backends = new List<ILocalBackend>
        {
            new OpenAiCompatibleBackend(httpClient, enrichers, logger)
        };

        if (additionalBackends != null)
            backends.AddRange(additionalBackends);

        return backends;
    }
}
