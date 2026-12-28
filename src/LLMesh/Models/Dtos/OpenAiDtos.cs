using System.Text.Json.Serialization;

namespace LLMesh.Models.Dtos;

public sealed class OpenAiModelsResponseDto
{
    [JsonPropertyName("object")]
    public string Object { get; set; } = "list";

    [JsonPropertyName("data")]
    public List<OpenAiModelDto> Data { get; set; } = new List<OpenAiModelDto>();
}

public sealed class OpenAiModelDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("object")]
    public string Object { get; set; } = "model";

    [JsonPropertyName("created")]
    public long Created { get; set; }

    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("context_length")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextLength { get; set; }

    [JsonPropertyName("architecture")]
    public ModelArchitectureDto Architecture { get; set; } = new ModelArchitectureDto();

    [JsonPropertyName("pricing")]
    public ModelPricingDto Pricing { get; set; } = new ModelPricingDto();

    [JsonPropertyName("top_provider")]
    public ModelTopProviderDto TopProvider { get; set; } = new ModelTopProviderDto();

    [JsonPropertyName("per_request_limits")]
    public object? PerRequestLimits { get; set; }
}

public sealed class ModelArchitectureDto
{
    [JsonPropertyName("modality")]
    public string Modality { get; set; } = "text->text";

    [JsonPropertyName("input_modalities")]
    public List<string> InputModalities { get; set; } = new List<string> { "text" };

    [JsonPropertyName("output_modalities")]
    public List<string> OutputModalities { get; set; } = new List<string> { "text" };

    [JsonPropertyName("tokenizer")]
    public string Tokenizer { get; set; } = "Other";

    [JsonPropertyName("instruct_type")]
    public string? InstructType { get; set; }
}

public sealed class ModelPricingDto
{
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = "0";

    [JsonPropertyName("completion")]
    public string Completion { get; set; } = "0";

    [JsonPropertyName("request")]
    public string Request { get; set; } = "0";

    [JsonPropertyName("image")]
    public string Image { get; set; } = "0";
}

public sealed class ModelTopProviderDto
{
    [JsonPropertyName("context_length")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextLength { get; set; }

    [JsonPropertyName("max_completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxCompletionTokens { get; set; }

    [JsonPropertyName("is_moderated")]
    public bool IsModerated { get; set; }
}

public sealed class OpenAiErrorResponseDto
{
    [JsonPropertyName("error")]
    public OpenAiErrorDetailDto Error { get; set; } = new OpenAiErrorDetailDto();
}

public sealed class OpenAiErrorDetailDto
{
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;
}
