using LLMesh.Config;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class InitCommand(IAnsiConsole console) : Command<InitCommandSettings>
{
    public override int Execute(CommandContext context, InitCommandSettings settings, CancellationToken cancellationToken)
    {
        string configPath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? ConfigStore.GetDefaultConfigPath()
            : Path.GetFullPath(settings.ConfigPath);

        if (File.Exists(configPath) && !settings.Force)
        {
            console.MarkupLine($"[red]Configuration already exists at[/] [bold]{Markup.Escape(configPath)}[/][red]. Use --force to overwrite.[/]");
            return 1;
        }

        LLMeshConfig starter = ConfigStore.CreateStarterConfig();
        if (!string.IsNullOrWhiteSpace(settings.Hostname))
            starter.Hostname = settings.Hostname;
        if (settings.GatewayPort.HasValue)
            starter.GatewayPort = settings.GatewayPort.Value;
        if (!string.IsNullOrWhiteSpace(settings.MeshTag))
            starter.MeshTag = settings.MeshTag;

        ConfigStore.Save(starter, configPath);
        console.MarkupLine($"[green]Created starter configuration at[/] [bold]{Markup.Escape(configPath)}[/].");
        console.MarkupLine("Edit the [cyan]backends[/] array to match your local inference servers, then run [bold]llmesh up[/].");
        return 0;
    }
}
