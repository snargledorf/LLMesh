using LLMesh.Config;
using LLMesh.Hosting;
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
                logger: provider.GetRequiredService<ILogger<LLMeshWorkerService>>());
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
}
