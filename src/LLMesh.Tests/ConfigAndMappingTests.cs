using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LLMesh.Cli;
using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;
using LLMesh.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class ConfigAndMappingTests
{
    [Fact]
    public void DtoMappers_MapsSidecarNeedsLoginAndPeers()
    {
        var dto = new SidecarPeersResponseDto
        {
            SelfState = "NeedsLogin",
            AuthUrl = "https://login.tailscale.com/a/test123",
            SelfHostname = "desktop-1",
            SelfTailscaleIp = "100.64.0.1",
            Peers = new List<SidecarPeerDto>
            {
                new SidecarPeerDto
                {
                    Hostname = "gpu-direct",
                    DnsName = "gpu-direct.tail.ts.net",
                    TailscaleIp = "100.64.0.2",
                    IsOnline = true,
                    ConnectionType = "direct",
                    RelayRegion = string.Empty
                },
                new SidecarPeerDto
                {
                    Hostname = "laptop-relayed",
                    DnsName = "laptop-relayed.tail.ts.net",
                    TailscaleIp = "100.64.0.3",
                    IsOnline = true,
                    ConnectionType = "relay",
                    RelayRegion = "nyc"
                }
            }
        };

        SidecarStatus status = DtoMappers.ToDomain(dto);

        Assert.Equal("NeedsLogin", status.SelfState);
        Assert.Equal("https://login.tailscale.com/a/test123", status.AuthUrl);
        Assert.Equal(2, status.Peers.Count);
        Assert.Equal("direct", status.Peers[0].ConnectionType);
        Assert.Equal("relay", status.Peers[1].ConnectionType);
        Assert.Equal("nyc", status.Peers[1].RelayRegion);
    }

    [Fact]
    public void ConfigStore_SaveAndLoad_RoundTripsStarterConfig()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-test-{Guid.NewGuid():N}");
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            LLMeshConfig starter = ConfigStore.CreateStarterConfig();
            starter.Hostname = "test-node";
            starter.MeshTag = "tag:llmesh";

            ConfigStore.Save(starter, configPath);
            LLMeshConfig loaded = ConfigStore.Load(configPath);

            Assert.Equal("test-node", loaded.Hostname);
            Assert.Equal("tag:llmesh", loaded.MeshTag);
            Assert.Equal(11435, loaded.GatewayPort);
            Assert.Equal(11436, loaded.MeshPort);
            Assert.Equal(11437, loaded.ControlPort);
            Assert.Equal(3, loaded.Backends.Count);
            Assert.Contains(loaded.Backends, b => b.Name == "LM Studio" && b.BaseUrl == "http://127.0.0.1:1234/v1");
            Assert.Contains(loaded.Backends, b => b.Name == "Ollama" && b.BaseUrl == "http://127.0.0.1:11434/v1");
            Assert.Contains(loaded.Backends, b => b.Name == "llama.cpp" && b.BaseUrl == "http://127.0.0.1:8080/v1");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CommandApp_Help_DisplaysAllCommands()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = app.Run(new[] { "--help" });
        string output = writer.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("init", output);
        Assert.Contains("up", output);
        Assert.Contains("status", output);
        Assert.Contains("models", output);
    }

    [Fact]
    public void CommandApp_InitCommand_CreatesStarterConfigAndRespectsForce()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-cli-{Guid.NewGuid():N}");
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            using var writer = new StringWriter();
            IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(writer)
            });
            using var httpClient = new HttpClient();
            CommandApp app = LLMeshCommandApp.Create(console, httpClient);

            int firstExit = app.Run(new[] { "init", "--config", configPath });
            Assert.Equal(0, firstExit);
            Assert.True(File.Exists(configPath));

            int duplicateExit = app.Run(new[] { "init", "--config", configPath });
            Assert.Equal(1, duplicateExit);

            int overwriteExit = app.Run(new[] { "init", "--config", configPath, "--force", "--hostname", "custom-node" });
            Assert.Equal(0, overwriteExit);

            LLMeshConfig loaded = ConfigStore.Load(configPath);
            Assert.Equal("custom-node", loaded.Hostname);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CommandApp_InvalidGatewayPort_ReturnsError()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = app.Run(new[] { "init", "--gateway-port", "99999" });

        Assert.NotEqual(0, exitCode);
    }

    [Fact]
    public async Task StatusCommand_DisplaysOpenAiApiUrlFromGatewayEndpoint()
    {
        int port = GetFreeLoopbackPort();
        var catalog = new ModelCatalog("local-node");
        using var directClient = new HttpClient();
        using var proxiedClient = new HttpClient();
        var proxyService = new StreamingProxyService(
            directClient,
            proxiedClient,
            NullLogger<StreamingProxyService>.Instance);

        await using WebApplication gateway = LLMeshHostBuilder.BuildGatewayApp(
            port,
            catalog,
            proxyService);
        await gateway.StartAsync();

        try
        {
            using var httpClient = new HttpClient();
            string rawJson = await httpClient.GetStringAsync($"http://127.0.0.1:{port}/_llmesh/mesh");
            MeshOverviewDto? overview = JsonSerializer.Deserialize<MeshOverviewDto>(rawJson);

            Assert.NotNull(overview);
            Assert.Equal(port, overview.GatewayPort);
            Assert.Equal($"http://127.0.0.1:{port}/v1", overview.GatewayUrl);

            using var writer = new StringWriter();
            IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(writer)
            });
            CommandApp app = LLMeshCommandApp.Create(console, httpClient);

            int exitCode = app.Run(new[] { "status", "--gateway-port", port.ToString() });
            string output = writer.ToString();

            Assert.Equal(0, exitCode);
            Assert.Contains($"OpenAI API: http://127.0.0.1:{port}/v1", output);
        }
        finally
        {
            await gateway.StopAsync();
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
