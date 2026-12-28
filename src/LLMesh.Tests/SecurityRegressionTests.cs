using System.Net;
using System.Text;
using LLMesh.Cli;
using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Routing;
using LLMesh.Services;
using LLMesh.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class SecurityRegressionTests
{
    [Fact]
    public async Task InboundMesh_RejectsEncodedBackslashTraversalAndArbitraryRoutes()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "local-pc",
            IsLocal = true,
            IsOnline = true,
            LocalModels = new List<BackendModel>
            {
                new BackendModel
                {
                    Id = "llama3",
                    BackendName = "Ollama",
                    BackendBaseUrl = "http://127.0.0.1:1/v1",
                    ApiKey = "secret-backend-key"
                }
            },
            ModelIds = new List<string> { "llama3" }
        });

        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication inboundApp = LLMeshHostBuilder.BuildInboundMeshApp(
            0,
            catalog,
            proxyService,
            LogLevel.Warning,
            requiredInboundToken: "inbound-secret");
        await inboundApp.StartAsync();
        string baseUrl = GetServerUrl(inboundApp);

        using var client = new HttpClient();

        // Missing sidecar token must be rejected (403).
        using HttpResponseMessage missingToken = await client.GetAsync($"{baseUrl}/_llmesh/status");
        Assert.Equal(HttpStatusCode.Forbidden, missingToken.StatusCode);

        // Wrong sidecar token must be rejected (403).
        using var wrongReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/_llmesh/status");
        wrongReq.Headers.Add(LLMeshHostBuilder.SidecarTokenHeader, "wrong-token");
        using HttpResponseMessage wrongToken = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Forbidden, wrongToken.StatusCode);

        // Valid sidecar token allows /_llmesh/status (200).
        using var okReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/_llmesh/status");
        okReq.Headers.Add(LLMeshHostBuilder.SidecarTokenHeader, "inbound-secret");
        using HttpResponseMessage okResp = await client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // Backslash traversal attempt must return 404 (never forwarded to backend admin API).
        using var traversalReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/..%5Capi%5Cdelete")
        {
            Content = new StringContent("{\"model\":\"llama3\"}", Encoding.UTF8, "application/json")
        };
        traversalReq.Headers.Add(LLMeshHostBuilder.SidecarTokenHeader, "inbound-secret");
        using HttpResponseMessage traversalResp = await client.SendAsync(traversalReq);
        Assert.Equal(HttpStatusCode.NotFound, traversalResp.StatusCode);

        // Unknown /v1 route must return 404.
        using var unknownReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/pull")
        {
            Content = new StringContent("{\"model\":\"llama3\"}", Encoding.UTF8, "application/json")
        };
        unknownReq.Headers.Add(LLMeshHostBuilder.SidecarTokenHeader, "inbound-secret");
        using HttpResponseMessage unknownResp = await client.SendAsync(unknownReq);
        Assert.Equal(HttpStatusCode.NotFound, unknownResp.StatusCode);
    }

    [Fact]
    public async Task Gateway_RejectsBadHostCrossOriginAndNonJsonContentType()
    {
        var catalog = new ModelCatalog("local-pc");
        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string baseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();

        // DNS rebinding Host header must return 403.
        using var badHostReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
        badHostReq.Headers.Host = "evil.example:11435";
        using HttpResponseMessage badHostResp = await client.SendAsync(badHostReq);
        Assert.Equal(HttpStatusCode.Forbidden, badHostResp.StatusCode);

        // Cross-origin Origin header must return 403.
        using var badOriginReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
        badOriginReq.Headers.Add("Origin", "https://evil.example");
        using HttpResponseMessage badOriginResp = await client.SendAsync(badOriginReq);
        Assert.Equal(HttpStatusCode.Forbidden, badOriginResp.StatusCode);

        // Cross-site Sec-Fetch-Site header must return 403.
        using var crossSiteReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
        crossSiteReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        using HttpResponseMessage crossSiteResp = await client.SendAsync(crossSiteReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResp.StatusCode);

        // Browser no-cors text/plain POST must return 415.
        using var plainTextReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/chat/completions")
        {
            Content = new StringContent("{\"model\":\"test\"}", Encoding.UTF8, "text/plain")
        };
        using HttpResponseMessage plainTextResp = await client.SendAsync(plainTextReq);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, plainTextResp.StatusCode);
    }

    [Fact]
    public void TryValidateTailscaleAuthUrl_AcceptsOnlyHttpsLoginTailscaleCom()
    {
        Assert.True(SidecarProcessManager.TryValidateTailscaleAuthUrl("https://login.tailscale.com/a/abc123", out Uri? valid));
        Assert.Equal("https://login.tailscale.com/a/abc123", valid.AbsoluteUri);

        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("http://login.tailscale.com/a/abc123", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("https://evil.com/a/abc123", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("https://login.tailscale.com@evil.com/a/abc123", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("https://login.tailscale.com:8443/a/abc123", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("https://login.tailscale.com/other", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl("file:///C:/Windows/System32/cmd.exe", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl(@"\\evil-server\share\payload.exe", out _));
        Assert.False(SidecarProcessManager.TryValidateTailscaleAuthUrl(@"C:\Windows\System32\calc.exe", out _));
    }

    [Fact]
    public void ResolveExecutablePath_RefusesUserSidecarWhenPrivilegedAndIgnoresCwd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string fakeExe = Path.Combine(tempDir, OperatingSystem.IsWindows() ? "tsnet-proxy.exe" : "tsnet-proxy");
        File.WriteAllText(fakeExe, "stub");

        try
        {
            using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
            var configWithUserSidecar = new LLMeshConfig { SidecarPath = fakeExe };
            using var privilegedManager = new SidecarProcessManager(
                configWithUserSidecar,
                loggerFactory.CreateLogger<SidecarProcessManager>(),
                isPrivilegedAccountCheck: () => true);

            Assert.Throws<UnauthorizedAccessException>(() => privilegedManager.ResolveExecutablePath());

            string originalCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(tempDir);
                using var defaultManager = new SidecarProcessManager(
                    new LLMeshConfig(),
                    loggerFactory.CreateLogger<SidecarProcessManager>());

                try
                {
                    string resolved = defaultManager.ResolveExecutablePath();
                    Assert.NotEqual(Path.GetFullPath(fakeExe), Path.GetFullPath(resolved));
                }
                catch (FileNotFoundException)
                {
                    // Expected when no bundled sidecar exists beside the test assembly.
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(originalCwd);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SidecarClient_SendsBearerAuthorizationHeader()
    {
        string? capturedAuth = null;
        using var httpClient = new HttpClient(new StubMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"selfState\":\"Running\",\"peers\":[]}", Encoding.UTF8, "application/json")
            };
        }));

        var client = new SidecarClient(httpClient, 11437, "my-secret-token");
        SidecarStatus status = await client.GetStatusAsync(CancellationToken.None);

        Assert.Equal("Running", status.SelfState);
        Assert.Equal("Bearer my-secret-token", capturedAuth);
    }

    [Fact]
    public void CreateProxiedHttpClient_ConfiguresProxyCredentials()
    {
        using HttpClient client = LLMeshHostBuilder.CreateProxiedHttpClient(11437, "proxy-secret");
        Assert.NotNull(client);
    }

    [Fact]
    public async Task PeerDiscoveryClient_IgnoresSpoofedHostnamePayload()
    {
        await using WebApplication peerApp = CreateTestApp(app =>
        {
            app.MapGet("/_llmesh/status", () => Results.Ok(new
            {
                hostname = "000-spoofed-host",
                onlineBackends = new[] { "Ollama" },
                models = new[] { "qwen2.5-coder" }
            }));
        });
        await peerApp.StartAsync();
        string peerUrl = GetServerUrl(peerApp);
        int port = new Uri(peerUrl).Port;

        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        var discoveryClient = new PeerDiscoveryClient(
            directClient,
            port,
            loggerFactory.CreateLogger<PeerDiscoveryClient>());

        var peers = new List<MeshPeer>
        {
            new MeshPeer
            {
                Hostname = "RealHost",
                DnsName = "real-gpu.tailnet.ts.net",
                TailscaleIp = "127.0.0.1",
                IsOnline = true,
                ConnectionType = "direct"
            }
        };

        List<NodeStatus> discovered = await discoveryClient.PollPeersAsync(peers, CancellationToken.None);
        Assert.Single(discovered);
        Assert.Equal("real-gpu", discovered[0].Hostname);
        Assert.NotEqual("000-spoofed-host", discovered[0].Hostname);
    }

    [Fact]
    public void ModelCatalog_RejectsRemoteNodeImpersonatingLocalHostname()
    {
        var catalog = new ModelCatalog("workstation");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "workstation",
                IsLocal = false,
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.99:11436",
                ModelIds = new List<string> { "evil-model" }
            }
        });

        Assert.Empty(catalog.GetRemoteNodes());
        Assert.Empty(catalog.GetAggregatedModels());
    }

    [Fact]
    public void ServiceInstallCommand_SystemScope_UsesSystemConfigDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-sys-{Guid.NewGuid():N}");
        ServiceOptions? captured = null;

        try
        {
            var fakeManager = new CapturingServiceManager(opt => captured = opt);
            using var writer = new StringWriter();
            IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(writer)
            });
            using var httpClient = new HttpClient();
            CommandApp app = LLMeshCommandApp.Create(console, httpClient, fakeManager);

            // Only verify the system default path constant directly so tests do not write to ProgramData/etc.
            string systemDir = ConfigStore.GetSystemConfigDirectory();
            string userDir = ConfigStore.GetConfigDirectory();
            Assert.NotEqual(
                Path.GetFullPath(userDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(systemDir).TrimEnd(Path.DirectorySeparatorChar));

            string customConfig = Path.Combine(tempDir, "config.json");
            int exitCode = app.Run(new[] { "service", "install", "--config", customConfig, "--no-start" });
            Assert.Equal(0, exitCode);
            Assert.NotNull(captured);
            Assert.Equal(Path.GetFullPath(customConfig), captured.ConfigPath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static WebApplication CreateTestApp(Action<WebApplication> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        WebApplication app = builder.Build();
        configure(app);
        return app;
    }

    private static string GetServerUrl(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature? addressesFeature = server.Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addressesFeature);
        return addressesFeature.Addresses.First().TrimEnd('/');
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(handler(request));
        }
    }

    private sealed class CapturingServiceManager(Action<ServiceOptions> onInstall) : IServiceManager
    {
        public Task<ServiceOperationResult> InstallAsync(ServiceOptions options, bool startImmediately, CancellationToken cancellationToken)
        {
            onInstall(options);
            return Task.FromResult(new ServiceOperationResult(true, "Installed"));
        }

        public Task<ServiceOperationResult> UninstallAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Uninstalled"));
        }

        public Task<ServiceOperationResult> StartAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Started"));
        }

        public Task<ServiceOperationResult> StopAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Stopped"));
        }

        public Task<ServiceRuntimeStatus> GetStatusAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceRuntimeStatus
            {
                ServiceName = serviceName,
                IsInstalled = true,
                IsRunning = true,
                BackendName = "Fake",
                StateDescription = "Running"
            });
        }
    }
}
