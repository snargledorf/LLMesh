using LLMesh.Config;
using LLMesh.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class ServiceInstallCommand(IServiceManager serviceManager, IAnsiConsole console)
    : AsyncCommand<ServiceInstallSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        ServiceInstallSettings settings,
        CancellationToken cancellationToken)
    {
        string configPath = !string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? Path.GetFullPath(settings.ConfigPath)
            : ConfigStore.GetSystemConfigPath();

        if (!File.Exists(configPath))
        {
            LLMeshConfig starter = ConfigStore.CreateStarterConfig();
            if (!string.IsNullOrWhiteSpace(settings.Hostname))
                starter.Hostname = settings.Hostname;
            if (settings.GatewayPort.HasValue)
                starter.GatewayPort = settings.GatewayPort.Value;
            if (!string.IsNullOrWhiteSpace(settings.MeshTag))
                starter.MeshTag = settings.MeshTag;

            ConfigStore.Save(starter, configPath);
            console.MarkupLine($"[green]Created starter configuration at[/] [bold]{Markup.Escape(configPath)}[/].");
        }

        string configDir = Path.GetDirectoryName(configPath) ?? ConfigStore.GetSystemConfigDirectory();
        string stateDir = !string.IsNullOrWhiteSpace(settings.StateDir)
            ? Path.GetFullPath(settings.StateDir)
            : string.IsNullOrWhiteSpace(settings.ConfigPath)
                ? ConfigStore.GetSystemStateDirectory()
                : Path.Combine(configDir, "tsnet");
        string logFilePath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? ConfigStore.GetSystemLogFilePath()
            : Path.Combine(configDir, "llmesh.log");

        (string executable, string? prefixArg) = ServiceCommandLineBuilder.ResolveHostProcess();

        var options = new ServiceOptions
        {
            ServiceName = settings.ServiceName,
            ExecutablePath = executable,
            HostArgumentsPrefix = prefixArg,
            ConfigPath = configPath,
            StateDir = stateDir,
            LogFilePath = logFilePath,
            Hostname = settings.Hostname,
            GatewayPort = settings.GatewayPort,
            MeshTag = settings.MeshTag
        };

        ServiceOperationResult result = await serviceManager.InstallAsync(
            options,
            startImmediately: !settings.NoStart,
            cancellationToken);

        if (!result.Succeeded)
        {
            console.MarkupLine($"[red]{Markup.Escape(result.Message)}[/]");
            return 1;
        }

        console.MarkupLine($"[green]{Markup.Escape(result.Message)}[/]");

        int effectiveGatewayPort = options.GatewayPort ?? ConfigStore.Load(configPath).GatewayPort;

        var summary = new Table
        {
            Border = TableBorder.Rounded
        };
        summary.AddColumn("Setting");
        summary.AddColumn("Value");
        summary.AddRow("Service Name", Markup.Escape(options.ServiceName));
        summary.AddRow("OpenAI API", $"[cyan]http://127.0.0.1:{effectiveGatewayPort}/v1[/]");
        summary.AddRow("Config", Markup.Escape(options.ConfigPath));
        summary.AddRow("State Dir", Markup.Escape(options.StateDir));
        summary.AddRow("Log File", Markup.Escape(options.LogFilePath));
        console.Write(summary);

        bool hasSavedState = Directory.Exists(stateDir) && Directory.EnumerateFileSystemEntries(stateDir).Any();
        if (!hasSavedState)
        {
            console.MarkupLine(
                "[yellow]Note:[/] No saved Tailscale state was found yet. Run [bold]llmesh up --config \"" +
                Markup.Escape(configPath) +
                "\"[/] once interactively to sign in, or inspect the login URL in [cyan]" +
                Markup.Escape(logFilePath) +
                "[/].");
        }

        return 0;
    }
}

public sealed class ServiceUninstallCommand(IServiceManager serviceManager, IAnsiConsole console)
    : AsyncCommand<ServiceBaseSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        ServiceBaseSettings settings,
        CancellationToken cancellationToken)
    {
        ServiceOperationResult result = await serviceManager.UninstallAsync(
            settings.ServiceName,
            cancellationToken);

        if (!result.Succeeded)
        {
            console.MarkupLine($"[red]{Markup.Escape(result.Message)}[/]");
            return 1;
        }

        console.MarkupLine($"[green]{Markup.Escape(result.Message)}[/]");
        return 0;
    }
}

public sealed class ServiceStartCommand(IServiceManager serviceManager, IAnsiConsole console)
    : AsyncCommand<ServiceBaseSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        ServiceBaseSettings settings,
        CancellationToken cancellationToken)
    {
        ServiceOperationResult result = await serviceManager.StartAsync(
            settings.ServiceName,
            cancellationToken);

        if (!result.Succeeded)
        {
            console.MarkupLine($"[red]{Markup.Escape(result.Message)}[/]");
            return 1;
        }

        console.MarkupLine($"[green]{Markup.Escape(result.Message)}[/]");
        return 0;
    }
}

public sealed class ServiceStopCommand(IServiceManager serviceManager, IAnsiConsole console)
    : AsyncCommand<ServiceBaseSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        ServiceBaseSettings settings,
        CancellationToken cancellationToken)
    {
        ServiceOperationResult result = await serviceManager.StopAsync(
            settings.ServiceName,
            cancellationToken);

        if (!result.Succeeded)
        {
            console.MarkupLine($"[red]{Markup.Escape(result.Message)}[/]");
            return 1;
        }

        console.MarkupLine($"[green]{Markup.Escape(result.Message)}[/]");
        return 0;
    }
}

public sealed class ServiceStatusCommand(IServiceManager serviceManager, IAnsiConsole console)
    : AsyncCommand<ServiceBaseSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        ServiceBaseSettings settings,
        CancellationToken cancellationToken)
    {
        ServiceRuntimeStatus status = await serviceManager.GetStatusAsync(
            settings.ServiceName,
            cancellationToken);

        var table = new Table
        {
            Border = TableBorder.Rounded
        };
        table.AddColumn("Service Name");
        table.AddColumn("Backend");
        table.AddColumn("Installed");
        table.AddColumn("State");
        table.AddColumn("OpenAI API");

        string installedMarkup = status.IsInstalled ? "[green]yes[/]" : "[dim]no[/]";
        string stateMarkup = status.IsRunning
            ? $"[green]{Markup.Escape(status.StateDescription)}[/]"
            : status.IsInstalled
                ? $"[yellow]{Markup.Escape(status.StateDescription)}[/]"
                : $"[dim]{Markup.Escape(status.StateDescription)}[/]";

        string apiMarkup;
        if (!status.IsInstalled)
        {
            apiMarkup = "[dim]-[/]";
        }
        else
        {
            string gatewayUrl = !string.IsNullOrWhiteSpace(status.GatewayUrl)
                ? status.GatewayUrl
                : $"http://127.0.0.1:{ServiceCommandLineBuilder.ResolveGatewayPort(null, ConfigStore.GetSystemConfigPath())}/v1";
            apiMarkup = status.IsRunning
                ? $"[cyan]{Markup.Escape(gatewayUrl)}[/]"
                : $"[dim]{Markup.Escape(gatewayUrl)}[/]";
        }

        table.AddRow(
            Markup.Escape(status.ServiceName),
            Markup.Escape(status.BackendName),
            installedMarkup,
            stateMarkup,
            apiMarkup);

        console.Write(table);
        return 0;
    }
}
