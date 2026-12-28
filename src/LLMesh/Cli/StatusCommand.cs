using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models.Dtos;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class StatusCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<MeshCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        MeshCommandSettings settings,
        CancellationToken cancellationToken)
    {
        LLMeshConfig config = ConfigStore.Load(settings.ConfigPath);
        int gatewayPort = settings.GatewayPort ?? config.GatewayPort;
        string url = $"http://127.0.0.1:{gatewayPort}/_llmesh/mesh";

        MeshOverviewDto? overview = await FetchOverviewAsync(url, cancellationToken);
        if (overview == null)
            return 1;

        string gatewayUrl = !string.IsNullOrWhiteSpace(overview.GatewayUrl)
            ? overview.GatewayUrl
            : $"http://127.0.0.1:{gatewayPort}/v1";
        console.MarkupLine($"[bold]OpenAI API:[/] [cyan]{Markup.Escape(gatewayUrl)}[/]");

        if (overview.Nodes.Count == 0)
        {
            console.MarkupLine("[yellow]No mesh nodes discovered yet.[/]");
            return 0;
        }

        var table = new Table
        {
            Border = TableBorder.Rounded
        };
        table.AddColumn("Node");
        table.AddColumn("Status");
        table.AddColumn("Connection");
        table.AddColumn("Backends");
        table.AddColumn("Models");

        foreach (MeshNodeSummaryDto node in overview.Nodes)
        {
            string statusMarkup = node.IsLocal
                ? "[green]online (local)[/]"
                : node.IsOnline
                    ? "[green]online[/]"
                    : "[red]offline[/]";
            string connection = FormatConnection(node);
            string backends = node.OnlineBackends.Count > 0 ? string.Join(", ", node.OnlineBackends) : "-";
            string models = node.Models.Count > 0 ? string.Join(", ", node.Models) : "-";

            table.AddRow(
                Markup.Escape(node.Hostname),
                statusMarkup,
                Markup.Escape(connection),
                Markup.Escape(backends),
                Markup.Escape(models));
        }

        console.Write(table);
        return 0;
    }

    private async Task<MeshOverviewDto?> FetchOverviewAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            MeshOverviewDto? overview = await JsonSerializer.DeserializeAsync<MeshOverviewDto>(stream, cancellationToken: cancellationToken);
            if (overview == null)
                console.MarkupLine("[red]Received empty response from local LLMesh daemon.[/]");

            return overview;
        }
        catch (HttpRequestException)
        {
            console.MarkupLine($"[red]Could not reach local LLMesh daemon at[/] [bold]{Markup.Escape(url)}[/][red]. Is 'llmesh up' running?[/]");
            return null;
        }
    }

    private static string FormatConnection(MeshNodeSummaryDto node)
    {
        if (node.IsLocal)
            return "local";

        if (string.Equals(node.ConnectionType, "direct", StringComparison.OrdinalIgnoreCase))
            return "direct";

        if (!string.IsNullOrWhiteSpace(node.RelayRegion))
            return $"relay ({node.RelayRegion})";

        return "relay";
    }
}
