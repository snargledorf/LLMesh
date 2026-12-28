namespace LLMesh.Models;

public sealed class BackendModel
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string BackendName { get; set; } = string.Empty;
    public string BackendBaseUrl { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public long Created { get; set; }
    public int? ContextLength { get; set; }
    public int? MaxCompletionTokens { get; set; }
    public string? Modality { get; set; }
    public List<string>? InputModalities { get; set; }
    public List<string>? OutputModalities { get; set; }
}
