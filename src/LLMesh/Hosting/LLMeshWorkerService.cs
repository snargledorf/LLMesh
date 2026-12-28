using System.Security.Cryptography;
using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Discovery.Backends;
using LLMesh.Models;
using LLMesh.Routing;
using LLMesh.Services;
using LLMesh.Sidecar;
using Spectre.Console;

namespace LLMesh.Hosting;

public sealed class LLMeshWorkerService(
    LLMeshConfig config,
    bool openBrowser,
    IAnsiConsole? console,
    ILoggerFactory loggerFactory,
    ILogger<LLMeshWorkerService> logger,
    string? pidFilePath = null) : BackgroundService
{
    public bool HasFaulted { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!string.IsNullOrWhiteSpace(pidFilePath))
            DaemonPidStore.WriteCurrentProcess(pidFilePath);
        string controlToken = RandomNumberGenerator.GetHexString(64);
        string inboundToken = RandomNumberGenerator.GetHexString(64);

        using HttpClient directHttpClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using HttpClient proxiedHttpClient = LLMeshHostBuilder.CreateProxiedHttpClient(config.ControlPort, controlToken);
        var sidecarClient = new SidecarClient(directHttpClient, config.ControlPort, controlToken);
        await using var sidecarManager = new SidecarProcessManager(
            config,
            loggerFactory.CreateLogger<SidecarProcessManager>(),
            controlToken,
            inboundToken);

        var catalog = new ModelCatalog(config.Hostname);
        var proxyService = new StreamingProxyService(
            directHttpClient,
            proxiedHttpClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        IReadOnlyList<ILocalBackend> localBackends = LocalBackendRegistry.CreateDefaultBackends(
            directHttpClient,
            loggerFactory);
        var localPoller = new LocalBackendPoller(
            localBackends,
            loggerFactory.CreateLogger<LocalBackendPoller>());
        var peerClient = new PeerDiscoveryClient(
            proxiedHttpClient,
            config.MeshPort,
            loggerFactory.CreateLogger<PeerDiscoveryClient>());
        using var discoveryService = new MeshDiscoveryHostedService(
            config,
            catalog,
            localPoller,
            sidecarClient,
            peerClient,
            loggerFactory.CreateLogger<MeshDiscoveryHostedService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(
            config.GatewayPort,
            catalog,
            proxyService,
            sidecarClient: sidecarClient,
            capturedAuthUrlProvider: sidecarManager.GetCapturedAuthUrl);
        await using WebApplication inboundApp = LLMeshHostBuilder.BuildInboundMeshApp(
            config.MeshPort,
            catalog,
            proxyService,
            requiredInboundToken: inboundToken);

        if (console != null)
            console.MarkupLine($"Starting LLMesh node [bold cyan]{Markup.Escape(config.Hostname)}[/]...");
        else
            logger.LogInformation("Starting LLMesh node {Hostname} in service mode...", config.Hostname);

        try
        {
            await inboundApp.StartAsync(stoppingToken);
            await gatewayApp.StartAsync(stoppingToken);

            sidecarManager.Start();
            if (console != null)
                console.MarkupLine("Waiting for [cyan]tsnet[/] sidecar to connect to Tailscale...");
            else
                logger.LogInformation("Waiting for tsnet sidecar to connect to Tailscale...");

            SidecarStatus sidecarStatus = await sidecarManager.WaitForReadyAsync(
                sidecarClient,
                openBrowser,
                console,
                stoppingToken);

            if (console != null)
            {
                console.MarkupLine(
                    $"[green]Tailscale connected[/] ([bold]{Markup.Escape(sidecarStatus.SelfHostname)}[/] / {Markup.Escape(sidecarStatus.SelfTailscaleIp)}).");
                console.MarkupLine($"Local OpenAI gateway : [cyan]http://127.0.0.1:{config.GatewayPort}/v1[/]");
                console.MarkupLine($"Inbound mesh target  : [cyan]http://127.0.0.1:{config.MeshPort}[/]");
                console.MarkupLine($"Sidecar control/proxy: [cyan]http://127.0.0.1:{config.ControlPort}[/]");
                console.MarkupLine("Press [bold]Ctrl+C[/] to stop.");
            }
            else
            {
                logger.LogInformation(
                    "Tailscale connected ({SelfHostname} / {SelfIp}). Gateway: http://127.0.0.1:{GatewayPort}/v1, Mesh: http://127.0.0.1:{MeshPort}, Control: http://127.0.0.1:{ControlPort}",
                    sidecarStatus.SelfHostname,
                    sidecarStatus.SelfTailscaleIp,
                    config.GatewayPort,
                    config.MeshPort,
                    config.ControlPort);
            }

            await discoveryService.StartAsync(stoppingToken);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled during startup or shutdown.
        }
        catch (Exception ex)
        {
            HasFaulted = true;
            logger.LogCritical(ex, "LLMesh node {Hostname} encountered a fatal error.", config.Hostname);
            throw;
        }
        finally
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await discoveryService.StopAsync(shutdownCts.Token);
            await gatewayApp.StopAsync(shutdownCts.Token);
            await inboundApp.StopAsync(shutdownCts.Token);
            if (!string.IsNullOrWhiteSpace(pidFilePath))
                DaemonPidStore.DeleteIfOwnedByCurrentProcess(pidFilePath);
            logger.LogInformation("LLMesh node {Hostname} stopped.", config.Hostname);
        }
    }
}
