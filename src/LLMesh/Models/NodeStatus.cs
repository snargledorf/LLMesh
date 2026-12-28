namespace LLMesh.Models;

public sealed class NodeStatus
{
    public string Hostname { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public bool IsOnline { get; set; }
    public string ConnectionType { get; set; } = "local";
    public string RelayRegion { get; set; } = string.Empty;
    public string TargetBaseUrl { get; set; } = string.Empty;
    public List<string> OnlineBackends { get; set; } = new List<string>();
    public List<BackendModel> LocalModels { get; set; } = new List<BackendModel>();
    public List<RemoteModelMetadata> RemoteModels { get; set; } = new List<RemoteModelMetadata>();
    public List<string> ModelIds { get; set; } = new List<string>();
    public DateTimeOffset LastUpdated { get; set; } = DateTimeOffset.UtcNow;
}
