using System.Text.Json.Serialization;

namespace LLMesh.Models.Dtos;

public sealed class AuthStatusDto
{
    [JsonPropertyName("selfState")]
    public string SelfState { get; set; } = "Starting";

    [JsonPropertyName("authUrl")]
    public string AuthUrl { get; set; } = string.Empty;

    [JsonPropertyName("selfHostname")]
    public string SelfHostname { get; set; } = string.Empty;

    [JsonPropertyName("selfTailscaleIp")]
    public string SelfTailscaleIp { get; set; } = string.Empty;
}
