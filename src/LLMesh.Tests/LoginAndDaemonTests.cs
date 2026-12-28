using System.Net;
using System.Text.Json;
using LLMesh.Cli;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;
using LLMesh.Routing;
using LLMesh.Services;
using LLMesh.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class LoginAndDaemonTests
{
    [Fact]
    public async Task Gateway_AuthAndLoginEndpoints_RequireActionHeaderAndValidateAuthUrl()
    {
        var catalog = new ModelCatalog("local-pc");
        var fakeSidecar = new FakeAuthSidecarClient
        {
            Status = new SidecarStatus
            {
                SelfState = "NeedsLogin",
                AuthUrl = "https://evil.example/a/bad"
            }
        };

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

        // Missing X-LLMesh-Action header -> 403.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{baseUrl}/_llmesh/auth")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"{baseUrl}/_llmesh/login", null)).StatusCode);

        // Invalid authUrl must be sanitized to empty string.
        using var authReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/_llmesh/auth");
        authReq.Headers.Add(LLMeshHostBuilder.ActionHeader, "auth");
        using HttpResponseMessage authResp = await client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        AuthStatusDto? dto = JsonSerializer.Deserialize<AuthStatusDto>(await authResp.Content.ReadAsStringAsync());
        Assert.NotNull(dto);
        Assert.Equal("NeedsLogin", dto.SelfState);
        Assert.Equal(string.Empty, dto.AuthUrl);

        // POST /_llmesh/login with action header triggers StartLoginInteractiveAsync.
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/_llmesh/login");
        loginReq.Headers.Add(LLMeshHostBuilder.ActionHeader, "login");
        using HttpResponseMessage loginResp = await client.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        Assert.True(fakeSidecar.LoginTriggered);
    }

    [Fact]
    public async Task LoginCommand_PollsAuthTriggersInteractiveLoginAndCompletesWhenRunning()
    {
        var catalog = new ModelCatalog("local-pc");
        int pollCount = 0;
        var fakeSidecar = new FakeAuthSidecarClient
        {
            StatusFactory = () =>
            {
                pollCount++;
                if (pollCount == 1)
                    return new SidecarStatus { SelfState = "NeedsLogin", AuthUrl = string.Empty };
                if (pollCount == 2)
                    return new SidecarStatus { SelfState = "NeedsLogin", AuthUrl = "https://login.tailscale.com/a/abc123" };

                return new SidecarStatus
                {
                    SelfState = "Running",
                    SelfHostname = "desktop-1",
                    SelfTailscaleIp = "100.64.0.10"
                };
            }
        };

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

        int exitCode = await app.RunAsync(new[] { "login", "--no-browser", "--gateway-port", port.ToString() });
        string output = writer.ToString();

        Assert.Equal(0, exitCode);
        Assert.True(fakeSidecar.LoginTriggered);
        Assert.Contains("https://login.tailscale.com/a/abc123", output);
        Assert.Contains("Tailscale connected", output);
    }

    [Fact]
    public async Task LoginCommand_AlreadyRunning_ExitsZeroImmediately()
    {
        var catalog = new ModelCatalog("local-pc");
        var fakeSidecar = new FakeAuthSidecarClient
        {
            Status = new SidecarStatus
            {
                SelfState = "Running",
                SelfHostname = "desktop-1",
                SelfTailscaleIp = "100.64.0.10"
            }
        };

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

        int exitCode = await app.RunAsync(new[] { "login", "--no-browser", "--gateway-port", port.ToString() });

        Assert.Equal(0, exitCode);
        Assert.False(fakeSidecar.LoginTriggered);
        Assert.Contains("Already signed in", writer.ToString());
    }

    [Fact]
    public async Task LoginCommand_NoDaemonRunning_ReturnsError()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = await app.RunAsync(new[] { "login", "--no-browser", "--gateway-port", "1" });

        Assert.Equal(1, exitCode);
        Assert.Contains("Start LLMesh first", writer.ToString());
    }

    [Fact]
    public void DaemonPidStore_TracksCurrentProcessAndCleansUp()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-pid-{Guid.NewGuid():N}");
        string pidFile = Path.Combine(tempDir, "llmesh.pid");
        try
        {
            DaemonPidStore.WriteCurrentProcess(pidFile);
            Assert.True(File.Exists(pidFile));

            bool alive = DaemonPidStore.TryReadRunningProcess(pidFile, out System.Diagnostics.Process? proc);
            Assert.True(alive);
            Assert.NotNull(proc);
            using (proc)
                Assert.Equal(Environment.ProcessId, proc.Id);

            DaemonPidStore.DeleteIfOwnedByCurrentProcess(pidFile);
            Assert.False(File.Exists(pidFile));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CommandApp_Help_DisplaysLoginAndDownCommands()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient);

        int exitCode = app.Run(new[] { "--help" });
        string output = writer.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("login", output);
        Assert.Contains("down", output);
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

    private sealed class FakeAuthSidecarClient : ISidecarClient
    {
        public SidecarStatus Status { get; set; } = new SidecarStatus { SelfState = "Running" };
        public Func<SidecarStatus>? StatusFactory { get; set; }
        public bool LoginTriggered { get; private set; }

        public Task<SidecarStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(StatusFactory != null ? StatusFactory() : Status);
        }

        public Task StartLoginInteractiveAsync(CancellationToken cancellationToken)
        {
            LoginTriggered = true;
            return Task.CompletedTask;
        }

        public Task LogoutAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
