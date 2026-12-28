using LLMesh.Config;
using LLMesh.Routing;
using LLMesh.Sidecar;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class LogoutCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<LogoutCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        LogoutCommandSettings settings,
        CancellationToken cancellationToken)
    {
        string? effectiveConfigPath = settings.ConfigPath;
        if (string.IsNullOrWhiteSpace(effectiveConfigPath) && settings.Service)
            effectiveConfigPath = ConfigStore.GetSystemConfigPath();

        LLMeshConfig config = ConfigStore.Load(effectiveConfigPath);
        int gatewayPort = settings.GatewayPort ?? config.GatewayPort;
        string stateDir = ResolveStateDirectory(settings, config);

        if (!settings.LocalOnly)
        {
            bool liveLogoutSucceeded = await TryLiveGatewayLogoutAsync(gatewayPort, cancellationToken);
            if (liveLogoutSucceeded)
            {
                console.MarkupLine("[green]Signed out of Tailscale via the running LLMesh daemon.[/]");
                console.MarkupLine("The next time LLMesh starts, you will be prompted to sign in again.");
                return 0;
            }
        }

        if (!Directory.Exists(stateDir) || !Directory.EnumerateFileSystemEntries(stateDir).Any())
        {
            console.MarkupLine($"[yellow]Already signed out[/] (no Tailscale state found at [bold]{Markup.Escape(stateDir)}[/]).");
            return 0;
        }

        if (!settings.LocalOnly)
        {
            using ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
            await using var sidecarManager = new SidecarProcessManager(
                config,
                loggerFactory.CreateLogger<SidecarProcessManager>());

            bool remoteRevoked = await sidecarManager.RunOneShotLogoutAsync(stateDir, cancellationToken);
            if (!remoteRevoked)
                console.MarkupLine("[yellow]Note:[/] Could not contact Tailscale to revoke the node key remotely. Clearing local state only.");
        }

        try
        {
            ClearDirectoryContents(stateDir);
        }
        catch (UnauthorizedAccessException)
        {
            console.MarkupLine($"[red]Access denied while clearing[/] [bold]{Markup.Escape(stateDir)}[/][red]. Re-run in an elevated terminal (Administrator/sudo).[/]");
            return 1;
        }
        catch (IOException ex)
        {
            console.MarkupLine($"[red]Could not clear Tailscale state at[/] [bold]{Markup.Escape(stateDir)}[/][red]: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        console.MarkupLine($"[green]Signed out of Tailscale and cleared local state at[/] [bold]{Markup.Escape(stateDir)}[/].");
        console.MarkupLine("The next time LLMesh starts, you will be prompted to sign in again.");
        return 0;
    }

    private async Task<bool> TryLiveGatewayLogoutAsync(int gatewayPort, CancellationToken cancellationToken)
    {
        string url = $"http://127.0.0.1:{gatewayPort}/_llmesh/logout";
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add(LLMeshHostBuilder.ActionHeader, "logout");

            using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ResolveStateDirectory(LogoutCommandSettings settings, LLMeshConfig config)
    {
        if (!string.IsNullOrWhiteSpace(settings.StateDir))
            return Path.GetFullPath(settings.StateDir);

        if (settings.Service)
            return ConfigStore.GetSystemStateDirectory();

        if (!string.IsNullOrWhiteSpace(config.StateDir))
            return Path.GetFullPath(config.StateDir);

        if (!string.IsNullOrWhiteSpace(settings.ConfigPath))
        {
            string? configDir = Path.GetDirectoryName(Path.GetFullPath(settings.ConfigPath));
            if (!string.IsNullOrWhiteSpace(configDir))
                return Path.Combine(configDir, "tsnet");
        }

        return ConfigStore.GetDefaultStateDirectory();
    }

    private static void ClearDirectoryContents(string directoryPath)
    {
        foreach (string file in Directory.EnumerateFiles(directoryPath))
            File.Delete(file);

        foreach (string subdir in Directory.EnumerateDirectories(directoryPath))
            Directory.Delete(subdir, recursive: true);
    }
}
