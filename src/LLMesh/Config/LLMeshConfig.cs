namespace LLMesh.Config;

public sealed class LLMeshConfig
{
    public string Hostname { get; set; } = Environment.MachineName;
    public int GatewayPort { get; set; } = 11435;
    public int MeshPort { get; set; } = 11436;
    public int ControlPort { get; set; } = 11437;
    public int PollIntervalSeconds { get; set; } = 30;
    public string? MeshTag { get; set; }
    public string? SidecarPath { get; set; }
    public string? StateDir { get; set; }
    public List<BackendConfig> Backends { get; set; } = new List<BackendConfig>();
}
