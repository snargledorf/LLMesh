namespace LLMesh.Models;

public sealed class RemoteModelMetadata
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long Created { get; set; }
    public int? ContextLength { get; set; }
    public int? MaxCompletionTokens { get; set; }
    public string? Modality { get; set; }
    public List<string>? InputModalities { get; set; }
    public List<string>? OutputModalities { get; set; }
}
