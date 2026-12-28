using System.Diagnostics;
using System.Text.Json;
using LLMesh.Config;
using LLMesh.Hosting;
using LLMesh.Models.Dtos;
using LLMesh.Routing;
using LLMesh.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class UpCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<UpCommandSettings>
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

        if (!string.IsNullOrWhiteSpace(settings.StateDir))
        {
            config.StateDir = Path.GetFullPath(settings.StateDir);
        }
        else if (string.IsNullOrWhiteSpace(config.StateDir) && !string.IsNullOrWhiteSpace(settings.ConfigPath))
        {
            string? configDir = Path.GetDirectoryName(Path.GetFullPath(settings.ConfigPath));
            if (!string.IsNullOrWhiteSpace(configDir))
                config.StateDir = Path.Combine(configDir, "tsnet");
        }

        if (!settings.RunAsService && await IsGatewayAlreadyRunningAsync(config.GatewayPort, cancellationToken))
        {
            console.MarkupLine(
                $"[yellow]LLMesh is already running on[/] [bold]http://127.0.0.1:{config.GatewayPort}[/][yellow].[/]");
            console.MarkupLine("Run [bold]llmesh login[/] to sign in to Tailscale, [bold]llmesh status[/] to inspect, or [bold]llmesh down[/] / [bold]llmesh service stop[/] to stop it.");
            return 1;
        }

        if (settings.Daemon)
            return await StartDetachedDaemonAsync(settings, config, cancellationToken);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();

        if (!settings.RunAsService)
        {
            builder.Logging.AddSimpleConsole(consoleOptions =>
            {
                consoleOptions.SingleLine = true;
                consoleOptions.TimestampFormat = "HH:mm:ss ";
            });
        }

        if (!string.IsNullOrWhiteSpace(settings.LogFilePath))
            builder.Logging.AddProvider(new FileLoggerProvider(settings.LogFilePath));

        builder.Logging.SetMinimumLevel(LogLevel.Information);

        if (OperatingSystem.IsWindows())
        {
            builder.Services.AddWindowsService(options =>
            {
                options.ServiceName = "LLMesh";
            });
        }

        LLMeshWorkerService? worker = null;
        builder.Services.AddHostedService(provider =>
        {
            worker = new LLMeshWorkerService(
                config,
                openBrowser: !settings.NoBrowser && !settings.RunAsService,
                console: settings.RunAsService ? null : console,
                loggerFactory: provider.GetRequiredService<ILoggerFactory>(),
                logger: provider.GetRequiredService<ILogger<LLMeshWorkerService>>(),
                pidFilePath: settings.PidFilePath);
            return worker;
        });

        try
        {
            using IHost host = builder.Build();
            await host.RunAsync(cancellationToken);
            return worker?.HasFaulted == true ? 1 : 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            if (!settings.RunAsService)
                console.MarkupLine($"[red]LLMesh error:[/] {Markup.Escape(ex.Message)}");

            return 1;
        }
    }

    private async Task<int> StartDetachedDaemonAsync(
        UpCommandSettings settings,
        LLMeshConfig config,
        CancellationToken cancellationToken)
    {
        string configPath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? ConfigStore.GetDefaultConfigPath()
            : Path.GetFullPath(settings.ConfigPath);

        if (!File.Exists(configPath))
        {
            ConfigStore.Save(config, configPath);
            console.MarkupLine($"[green]Created starter configuration at[/] [bold]{Markup.Escape(configPath)}[/].");
        }

        string configDir = Path.GetDirectoryName(configPath) ?? ConfigStore.GetConfigDirectory();
        string stateDir = string.IsNullOrWhiteSpace(config.StateDir)
            ? Path.Combine(configDir, "tsnet")
            : Path.GetFullPath(config.StateDir);
        string logFilePath = string.IsNullOrWhiteSpace(settings.LogFilePath)
            ? Path.Combine(configDir, "llmesh.log")
            : Path.GetFullPath(settings.LogFilePath);
        string pidFilePath = string.IsNullOrWhiteSpace(settings.PidFilePath)
            ? Path.Combine(configDir, "llmesh.pid")
            : Path.GetFullPath(settings.PidFilePath);

        (string executable, string? prefixArg) = ServiceCommandLineBuilder.ResolveHostProcess();
        var options = new ServiceOptions
        {
            ExecutablePath = executable,
            HostArgumentsPrefix = prefixArg,
            ConfigPath = configPath,
            StateDir = stateDir,
            LogFilePath = logFilePath,
            Hostname = settings.Hostname,
            GatewayPort = settings.GatewayPort,
            MeshTag = settings.MeshTag
        };

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in ServiceCommandLineBuilder.BuildUpArgumentList(options))
            startInfo.ArgumentList.Add(arg);

        startInfo.ArgumentList.Add("--pid-file");
        startInfo.ArgumentList.Add(pidFilePath);

        using var process = Process.Start(startInfo);
        if (process == null)
        {
            console.MarkupLine($"[red]Failed to launch LLMesh daemon from[/] [bold]{Markup.Escape(executable)}[/].");
            return 1;
        }

        DaemonPidStore.WriteRecord(pidFilePath, new PidRecord
        {
            Pid = process.Id,
            StartTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks,
            ProcessName = process.ProcessName
        });

        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        if (process.HasExited)
        {
            console.MarkupLine($"[red]LLMesh daemon exited immediately (code {process.ExitCode}). Check[/] [bold]{Markup.Escape(logFilePath)}[/][red] for details.[/]");
            return 1;
        }

        console.MarkupLine($"[green]LLMesh user daemon started[/] (PID [bold]{process.Id}[/]).");
        console.MarkupLine($"Local OpenAI gateway : [cyan]http://127.0.0.1:{config.GatewayPort}/v1[/]");
        console.MarkupLine($"Log file             : [cyan]{Markup.Escape(logFilePath)}[/]");

        string? initialState = await ProbeInitialAuthStateAsync(config.GatewayPort, cancellationToken);
        if (string.Equals(initialState, "NeedsLogin", StringComparison.OrdinalIgnoreCase))
            console.MarkupLine("[yellow]Tailscale login required.[/] Run [bold]llmesh login[/] to sign in via your browser.");
        else
            console.MarkupLine("Run [bold]llmesh status[/] to inspect the mesh, [bold]llmesh login[/] if sign-in is needed, or [bold]llmesh down[/] to stop.");

        return 0;
    }

    private async Task<bool> IsGatewayAlreadyRunningAsync(int gatewayPort, CancellationToken cancellationToken)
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

    private async Task<string?> ProbeInitialAuthStateAsync(int gatewayPort, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(750));

                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{gatewayPort}/_llmesh/auth");
                request.Headers.Add(LLMeshHostBuilder.ActionHeader, "auth");

                using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
                    AuthStatusDto? dto = await JsonSerializer.DeserializeAsync<AuthStatusDto>(stream, cancellationToken: timeoutCts.Token);
                    if (dto != null && !string.Equals(dto.SelfState, "Starting", StringComparison.OrdinalIgnoreCase))
                        return dto.SelfState;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Sidecar is still starting.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
        }

        return null;
    }
}
