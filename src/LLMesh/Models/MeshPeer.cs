namespace LLMesh.Models;

public sealed class MeshPeer
{
    public string Hostname { get; set; } = string.Empty;
    public string DnsName { get; set; } = string.Empty;
    public string TailscaleIp { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public string ConnectionType { get; set; } = "relay";
    public string RelayRegion { get; set; } = string.Empty;
}
