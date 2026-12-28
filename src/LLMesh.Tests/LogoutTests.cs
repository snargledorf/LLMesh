using System.Net;
using LLMesh.Cli;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Routing;
using LLMesh.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class LogoutTests
{
    [Fact]
    public async Task Gateway_LogoutEndpoint_RequiresActionHeaderAndClearsRemoteNodes()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "gpu-rig",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.2:11436",
                ModelIds = new List<string> { "llama3" }
            }
        });

        var fakeSidecar = new FakeSidecarClient();
        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(
            0,
            catalog,
            proxyService,
            LogLevel.Warning,
            fakeSidecar);
        await gatewayApp.StartAsync();
        string baseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();

        // Without X-LLMesh-Action header -> 403.
        using HttpResponseMessage forbidden = await client.PostAsync($"{baseUrl}/_llmesh/logout", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.False(fakeSidecar.LogoutCalled);
        Assert.Single(catalog.GetRemoteNodes());

        // With X-LLMesh-Action: logout -> 200 and remote nodes cleared.
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/_llmesh/logout");
        req.Headers.Add(LLMeshHostBuilder.ActionHeader, "logout");
        using HttpResponseMessage ok = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(fakeSidecar.LogoutCalled);
        Assert.Empty(catalog.GetRemoteNodes());
    }

    [Fact]
    public async Task LogoutCommand_ViaRunningGateway_SignsOutSuccessfully()
    {
        var catalog = new ModelCatalog("local-pc");
        var fakeSidecar = new FakeSidecarClient();
        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(
            0,
            catalog,
            proxyService,
            LogLevel.Warning,
            fakeSidecar);
        await gatewayApp.StartAsync();
        int port = new Uri(GetServerUrl(gatewayApp)).Port;

        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = await app.RunAsync(new[] { "logout", "--gateway-port", port.ToString() });
        Assert.Equal(0, exitCode);
        Assert.True(fakeSidecar.LogoutCalled);
        Assert.Contains("Signed out of Tailscale", writer.ToString());
    }

    [Fact]
    public async Task LogoutCommand_LocalOnly_ClearsStateDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-logout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "tailscaled.state"), "state");
        string subDir = Path.Combine(tempDir, "certs");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "key.pem"), "key");

        try
        {
            using var writer = new StringWriter();
            IAnsiConsole console = CreateTestConsole(writer);
            using var httpClient = new HttpClient();
            CommandApp app = LLMeshCommandApp.Create(console, httpClient);

            int exitCode = await app.RunAsync(new[] { "logout", "--local-only", "--state-dir", tempDir });
            Assert.Equal(0, exitCode);
            Assert.True(Directory.Exists(tempDir));
            Assert.Empty(Directory.EnumerateFileSystemEntries(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LogoutCommand_EmptyStateDir_ExitsZeroGracefully()
    {
        string missingDir = Path.Combine(Path.GetTempPath(), $"llmesh-missing-{Guid.NewGuid():N}");
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = await app.RunAsync(new[] { "logout", "--local-only", "--state-dir", missingDir });
        Assert.Equal(0, exitCode);
        Assert.Contains("Already signed out", writer.ToString());
    }

    [Fact]
    public void CommandApp_Help_DisplaysLogoutCommand()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = app.Run(new[] { "--help" });
        Assert.Equal(0, exitCode);
        Assert.Contains("logout", writer.ToString());
    }

    private static IAnsiConsole CreateTestConsole(StringWriter writer)
    {
        return AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(writer)
        });
    }

    private static string GetServerUrl(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature? addressesFeature = server.Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addressesFeature);
        return addressesFeature.Addresses.First().TrimEnd('/');
    }

    private sealed class FakeSidecarClient : ISidecarClient
    {
        public bool LogoutCalled { get; private set; }

        public Task<SidecarStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new SidecarStatus { SelfState = "Running" });
        }

        public Task StartLoginInteractiveAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task LogoutAsync(CancellationToken cancellationToken)
        {
            LogoutCalled = true;
            return Task.CompletedTask;
        }
    }
}
