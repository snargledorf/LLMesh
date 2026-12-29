using LLMesh.Config;

namespace LLMesh.Discovery.Backends;

public sealed class BackendEnrichmentContext
{
    public required BackendConfig Backend { get; init; }
    public required string BaseUrl { get; init; }
    public string? NativeRootUrl { get; init; }
    public required List<DiscoveredModelEntry> Models { get; init; }

    public bool HasNativeRootUrl => !string.IsNullOrWhiteSpace(NativeRootUrl);
    public bool HasExplicitType => !string.IsNullOrWhiteSpace(Backend.Type);
    public bool AnyMissingContextLength => Models.Any(m => !m.Model.ContextLength.HasValue);
    public bool AnyMissingMaxCompletionTokens => Models.Any(m => !m.Model.MaxCompletionTokens.HasValue);
    public bool AnyMissingModality => Models.Any(m => !m.HasModality);
    public bool AnyOnlyTrainContext => Models.Any(m => m.OnlyTrainContext);
    public bool NeedsAnyEnrichment => Models.Any(m => !m.Model.ContextLength.HasValue || m.OnlyTrainContext || !m.HasModality);

    public bool MatchesType(params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(Backend.Type))
            return false;

        string requested = Backend.Type.Trim();
        foreach (string key in keys)
        {
            if (string.Equals(requested, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
