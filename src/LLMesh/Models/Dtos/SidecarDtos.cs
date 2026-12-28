using System.Text.Json.Serialization;

namespace LLMesh.Models.Dtos;

public sealed class SidecarPeersResponseDto
{
    [JsonPropertyName("selfState")]
    public string SelfState { get; set; } = "Starting";

    [JsonPropertyName("authUrl")]
    public string AuthUrl { get; set; } = string.Empty;

    [JsonPropertyName("selfHostname")]
    public string SelfHostname { get; set; } = string.Empty;

    [JsonPropertyName("selfTailscaleIp")]
    public string SelfTailscaleIp { get; set; } = string.Empty;

    [JsonPropertyName("peers")]
    public List<SidecarPeerDto> Peers { get; set; } = new List<SidecarPeerDto>();
}

public sealed class SidecarPeerDto
{
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("dnsName")]
    public string DnsName { get; set; } = string.Empty;

    [JsonPropertyName("tailscaleIp")]
    public string TailscaleIp { get; set; } = string.Empty;

    [JsonPropertyName("isOnline")]
    public bool IsOnline { get; set; }

    [JsonPropertyName("connectionType")]
    public string ConnectionType { get; set; } = "relay";

    [JsonPropertyName("relayRegion")]
    public string RelayRegion { get; set; } = string.Empty;
}
