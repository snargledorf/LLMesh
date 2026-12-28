using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Routing;
using LLMesh.Sidecar;
using Spectre.Console;

namespace LLMesh.Hosting;

public sealed class LLMeshWorkerService(
    LLMeshConfig config,
    bool openBrowser,
    IAnsiConsole? console,
    ILoggerFactory loggerFactory,
    ILogger<LLMeshWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using HttpClient directHttpClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using HttpClient proxiedHttpClient = LLMeshHostBuilder.CreateProxiedHttpClient(config.ControlPort);
        var sidecarClient = new SidecarClient(directHttpClient, config.ControlPort);
        await using var sidecarManager = new SidecarProcessManager(
            config,
            loggerFactory.CreateLogger<SidecarProcessManager>());

        var catalog = new ModelCatalog(config.Hostname);
        var proxyService = new StreamingProxyService(
            directHttpClient,
            proxiedHttpClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        var localPoller = new LocalBackendPoller(
            directHttpClient,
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
            proxyService);
        await using WebApplication inboundApp = LLMeshHostBuilder.BuildInboundMeshApp(
            config.MeshPort,
            catalog,
            proxyService);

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
        finally
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await discoveryService.StopAsync(shutdownCts.Token);
            await gatewayApp.StopAsync(shutdownCts.Token);
            await inboundApp.StopAsync(shutdownCts.Token);
            logger.LogInformation("LLMesh node {Hostname} stopped.", config.Hostname);
        }
    }
}
