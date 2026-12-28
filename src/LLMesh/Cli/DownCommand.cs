using System.Diagnostics;
using LLMesh.Config;
using LLMesh.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class DownCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<MeshCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        MeshCommandSettings settings,
        CancellationToken cancellationToken)
    {
        LLMeshConfig config = ConfigStore.Load(settings.ConfigPath);
        int gatewayPort = settings.GatewayPort ?? config.GatewayPort;
        string configPath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? ConfigStore.GetDefaultConfigPath()
            : Path.GetFullPath(settings.ConfigPath);
        string configDir = Path.GetDirectoryName(configPath) ?? ConfigStore.GetConfigDirectory();
        string pidFilePath = Path.Combine(configDir, "llmesh.pid");

        if (DaemonPidStore.TryReadRunningProcess(pidFilePath, out Process? process) && process != null)
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
                {
                    // Process already exited.
                }
            }

            if (File.Exists(pidFilePath))
                File.Delete(pidFilePath);

            console.MarkupLine("[green]Stopped LLMesh user daemon.[/]");
            return 0;
        }

        if (File.Exists(pidFilePath))
            File.Delete(pidFilePath);

        bool gatewayReachable = await IsGatewayReachableAsync(gatewayPort, cancellationToken);
        if (gatewayReachable)
        {
            console.MarkupLine(
                "[yellow]LLMesh appears to be running as a system service (or foreground session), not a user daemon.[/]");
            console.MarkupLine("Use [bold]llmesh service stop[/] (Administrator/sudo) to stop the system service, or press Ctrl+C in the foreground terminal.");
            return 1;
        }

        console.MarkupLine("[yellow]No running LLMesh user daemon was found.[/]");
        return 0;
    }

    private async Task<bool> IsGatewayReachableAsync(int gatewayPort, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));

            using HttpResponseMessage response = await httpClient.GetAsync($"http://127.0.0.1:{gatewayPort}/health", timeoutCts.Token);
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
}
