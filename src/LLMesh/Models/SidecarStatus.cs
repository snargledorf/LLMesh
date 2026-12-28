namespace LLMesh.Models;

public sealed class SidecarStatus
{
    public string SelfState { get; set; } = "Starting";
    public string AuthUrl { get; set; } = string.Empty;
    public string SelfHostname { get; set; } = string.Empty;
    public string SelfTailscaleIp { get; set; } = string.Empty;
    public List<MeshPeer> Peers { get; set; } = new List<MeshPeer>();
}
