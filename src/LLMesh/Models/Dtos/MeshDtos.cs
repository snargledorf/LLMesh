using System.Text.Json.Serialization;

namespace LLMesh.Models.Dtos;

public sealed class InboundNodeStatusDto
{
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("onlineBackends")]
    public List<string> OnlineBackends { get; set; } = new List<string>();

    [JsonPropertyName("models")]
    public List<string> Models { get; set; } = new List<string>();

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class MeshOverviewDto
{
    [JsonPropertyName("gatewayUrl")]
    public string GatewayUrl { get; set; } = string.Empty;

    [JsonPropertyName("gatewayPort")]
    public int GatewayPort { get; set; }

    [JsonPropertyName("nodes")]
    public List<MeshNodeSummaryDto> Nodes { get; set; } = new List<MeshNodeSummaryDto>();

    [JsonPropertyName("models")]
    public List<MeshModelSummaryDto> Models { get; set; } = new List<MeshModelSummaryDto>();
}

public sealed class MeshNodeSummaryDto
{
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("isLocal")]
    public bool IsLocal { get; set; }

    [JsonPropertyName("isOnline")]
    public bool IsOnline { get; set; }

    [JsonPropertyName("connectionType")]
    public string ConnectionType { get; set; } = string.Empty;

    [JsonPropertyName("relayRegion")]
    public string RelayRegion { get; set; } = string.Empty;

    [JsonPropertyName("onlineBackends")]
    public List<string> OnlineBackends { get; set; } = new List<string>();

    [JsonPropertyName("models")]
    public List<string> Models { get; set; } = new List<string>();
}

public sealed class MeshModelSummaryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("upstreamModelId")]
    public string UpstreamModelId { get; set; } = string.Empty;

    [JsonPropertyName("ownedBy")]
    public string OwnedBy { get; set; } = string.Empty;

    [JsonPropertyName("isLocal")]
    public bool IsLocal { get; set; }
}
