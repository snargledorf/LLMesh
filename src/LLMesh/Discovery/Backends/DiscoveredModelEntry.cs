using LLMesh.Models;

namespace LLMesh.Discovery.Backends;

public sealed class DiscoveredModelEntry
{
    public BackendModel Model { get; set; } = new BackendModel();
    public string? OwnedBy { get; set; }
    public bool OnlyTrainContext { get; set; }
    public bool HasModality { get; set; }
}
