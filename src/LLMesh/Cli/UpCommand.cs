using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Routing;
using LLMesh.Sidecar;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class UpCommand(IAnsiConsole console) : AsyncCommand<UpCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        UpCommandSettings settings,
        CancellationToken cancellationToken)
    {
        LLMeshConfig config = ConfigStore.Load(settings.ConfigPath);
        if (!string.IsNullOrWhiteSpace(settings.Hostname))
            config.Hostname = settings.Hostname;
        if (settings.GatewayPort.HasValue)
            config.GatewayPort = settings.GatewayPort.Value;
        if (!string.IsNullOrWhiteSpace(settings.MeshTag))
            config.MeshTag = settings.MeshTag;

        using ILoggerFactory loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.AddSimpleConsole(consoleOptions =>
            {
                consoleOptions.SingleLine = true;
                consoleOptions.TimestampFormat = "HH:mm:ss ";
            });
            logging.SetMinimumLevel(LogLevel.Information);
        });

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

        console.MarkupLine($"Starting LLMesh node [bold cyan]{Markup.Escape(config.Hostname)}[/]...");

        try
        {
            await inboundApp.StartAsync(cancellationToken);
            await gatewayApp.StartAsync(cancellationToken);

            sidecarManager.Start();
            console.MarkupLine("Waiting for [cyan]tsnet[/] sidecar to connect to Tailscale...");
            SidecarStatus sidecarStatus = await sidecarManager.WaitForReadyAsync(
                sidecarClient,
                openBrowser: !settings.NoBrowser,
                console,
                cancellationToken);

            console.MarkupLine(
                $"[green]Tailscale connected[/] ([bold]{Markup.Escape(sidecarStatus.SelfHostname)}[/] / {Markup.Escape(sidecarStatus.SelfTailscaleIp)}).");
            console.MarkupLine($"Local OpenAI gateway : [cyan]http://127.0.0.1:{config.GatewayPort}/v1[/]");
            console.MarkupLine($"Inbound mesh target  : [cyan]http://127.0.0.1:{config.MeshPort}[/]");
            console.MarkupLine($"Sidecar control/proxy: [cyan]http://127.0.0.1:{config.ControlPort}[/]");
            console.MarkupLine("Press [bold]Ctrl+C[/] to stop.");

            await discoveryService.StartAsync(cancellationToken);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled during startup.
        }
        catch (Exception ex)
        {
            console.MarkupLine($"[red]LLMesh error:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        finally
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await discoveryService.StopAsync(shutdownCts.Token);
            await gatewayApp.StopAsync(shutdownCts.Token);
            await inboundApp.StopAsync(shutdownCts.Token);
        }

        return 0;
    }
}
