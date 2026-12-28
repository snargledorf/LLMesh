namespace LLMesh.Models;

public sealed class AggregatedModelEntry
{
    public string ExposedId { get; set; } = string.Empty;
    public string UpstreamModelId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public string BackendBaseUrl { get; set; } = string.Empty;
    public string? BackendApiKey { get; set; }
    public string RemoteNodeBaseUrl { get; set; } = string.Empty;
    public long Created { get; set; }
}
