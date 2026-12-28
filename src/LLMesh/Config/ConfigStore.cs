using System.Text.Json;

namespace LLMesh.Config;

public static class ConfigStore
{
    private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string GetConfigDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("LLMESH_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "llmesh");
    }

    public static string GetDefaultConfigPath()
    {
        return Path.Combine(GetConfigDirectory(), "config.json");
    }

    public static string GetDefaultStateDirectory()
    {
        return Path.Combine(GetConfigDirectory(), "tsnet");
    }

    public static LLMeshConfig Load(string? path = null)
    {
        string resolvedPath = string.IsNullOrWhiteSpace(path) ? GetDefaultConfigPath() : path;
        if (!File.Exists(resolvedPath))
            return CreateStarterConfig();

        string json = File.ReadAllText(resolvedPath);
        LLMeshConfig? config = JsonSerializer.Deserialize<LLMeshConfig>(json, ReadOptions);
        if (config == null)
            throw new InvalidOperationException($"Failed to parse configuration file at '{resolvedPath}'.");

        if (string.IsNullOrWhiteSpace(config.Hostname))
            config.Hostname = Environment.MachineName;

        return config;
    }

    public static void Save(LLMeshConfig config, string? path = null)
    {
        string resolvedPath = string.IsNullOrWhiteSpace(path) ? GetDefaultConfigPath() : path;
        string? directory = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(config, WriteOptions);
        File.WriteAllText(resolvedPath, json);
    }

    public static LLMeshConfig CreateStarterConfig()
    {
        return new LLMeshConfig
        {
            Hostname = Environment.MachineName,
            GatewayPort = 11435,
            MeshPort = 11436,
            ControlPort = 11437,
            PollIntervalSeconds = 30,
            MeshTag = null,
            SidecarPath = null,
            StateDir = null,
            Backends = new List<BackendConfig>
            {
                new BackendConfig
                {
                    Name = "LM Studio",
                    BaseUrl = "http://127.0.0.1:1234/v1",
                    Enabled = true
                },
                new BackendConfig
                {
                    Name = "Ollama",
                    BaseUrl = "http://127.0.0.1:11434/v1",
                    Enabled = true
                },
                new BackendConfig
                {
                    Name = "llama.cpp",
                    BaseUrl = "http://127.0.0.1:8080/v1",
                    Enabled = true
                }
            }
        };
    }
}
