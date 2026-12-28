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
        string configPath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? ConfigStore.GetDefaultConfigPath()
            : Path.GetFullPath(settings.ConfigPath);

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

        string configDir = Path.GetDirectoryName(configPath) ?? ConfigStore.GetConfigDirectory();
        string stateDir = string.IsNullOrWhiteSpace(settings.StateDir)
            ? Path.Combine(configDir, "tsnet")
            : Path.GetFullPath(settings.StateDir);
        string logFilePath = Path.Combine(configDir, "llmesh.log");

        (string executable, string? prefixArg) = ServiceCommandLineBuilder.ResolveHostProcess();
        ServiceScope scope = settings.System ? ServiceScope.System : ServiceScope.User;

        var options = new ServiceOptions
        {
            ServiceName = settings.ServiceName,
            Scope = scope,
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

        var summary = new Table
        {
            Border = TableBorder.Rounded
        };
        summary.AddColumn("Setting");
        summary.AddColumn("Value");
        summary.AddRow("Service Name", Markup.Escape(options.ServiceName));
        summary.AddRow("Scope", options.Scope == ServiceScope.System ? "system" : "user");
        summary.AddRow("Config", Markup.Escape(options.ConfigPath));
        summary.AddRow("State Dir", Markup.Escape(options.StateDir));
        summary.AddRow("Log File", Markup.Escape(options.LogFilePath));
        console.Write(summary);

        bool hasSavedState = Directory.Exists(stateDir) && Directory.EnumerateFileSystemEntries(stateDir).Any();
        if (!hasSavedState)
        {
            console.MarkupLine(
                "[yellow]Note:[/] No saved Tailscale state was found yet. Run [bold]llmesh up[/] once interactively to sign in, or inspect the login URL in [cyan]" +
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
        ServiceScope scope = settings.System ? ServiceScope.System : ServiceScope.User;
        ServiceOperationResult result = await serviceManager.UninstallAsync(
            settings.ServiceName,
            scope,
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
        ServiceScope scope = settings.System ? ServiceScope.System : ServiceScope.User;
        ServiceOperationResult result = await serviceManager.StartAsync(
            settings.ServiceName,
            scope,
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
        ServiceScope scope = settings.System ? ServiceScope.System : ServiceScope.User;
        ServiceOperationResult result = await serviceManager.StopAsync(
            settings.ServiceName,
            scope,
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
        ServiceScope scope = settings.System ? ServiceScope.System : ServiceScope.User;
        ServiceRuntimeStatus status = await serviceManager.GetStatusAsync(
            settings.ServiceName,
            scope,
            cancellationToken);

        var table = new Table
        {
            Border = TableBorder.Rounded
        };
        table.AddColumn("Service Name");
        table.AddColumn("Scope");
        table.AddColumn("Backend");
        table.AddColumn("Installed");
        table.AddColumn("State");

        string installedMarkup = status.IsInstalled ? "[green]yes[/]" : "[dim]no[/]";
        string stateMarkup = status.IsRunning
            ? $"[green]{Markup.Escape(status.StateDescription)}[/]"
            : status.IsInstalled
                ? $"[yellow]{Markup.Escape(status.StateDescription)}[/]"
                : $"[dim]{Markup.Escape(status.StateDescription)}[/]";

        table.AddRow(
            Markup.Escape(status.ServiceName),
            status.Scope == ServiceScope.System ? "system" : "user",
            Markup.Escape(status.BackendName),
            installedMarkup,
            stateMarkup);

        console.Write(table);
        return 0;
    }
}
