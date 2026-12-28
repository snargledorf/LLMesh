namespace LLMesh.Models;

public sealed class BackendModel
{
    public string Id { get; set; } = string.Empty;
    public string BackendName { get; set; } = string.Empty;
    public string BackendBaseUrl { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public long Created { get; set; }
}
