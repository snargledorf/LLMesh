namespace LLMesh.Discovery.Backends;

public interface IBackendMetadataEnricher
{
    string Key { get; }
    int Priority { get; }

    bool MatchesType(string backendType);
    bool CanEnrich(BackendEnrichmentContext context);
    Task EnrichAsync(BackendEnrichmentContext context, CancellationToken cancellationToken);
}
