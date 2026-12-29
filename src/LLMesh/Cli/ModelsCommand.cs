using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models.Dtos;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class ModelsCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<MeshCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        MeshCommandSettings settings,
        CancellationToken cancellationToken)
    {
        LLMeshConfig config = ConfigStore.Load(settings.ConfigPath);
        int gatewayPort = settings.GatewayPort ?? config.GatewayPort;
        string url = $"http://127.0.0.1:{gatewayPort}/_llmesh/mesh";

        MeshOverviewDto? overview;
        try
        {
            using HttpResponseMessage response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            overview = await JsonSerializer.DeserializeAsync<MeshOverviewDto>(stream, cancellationToken: cancellationToken);
        }
        catch (HttpRequestException)
        {
            console.MarkupLine($"[red]Could not reach local LLMesh daemon at[/] [bold]{Markup.Escape(url)}[/][red]. Is 'llmesh up' running?[/]");
            return 1;
        }

        if (overview == null || overview.Models.Count == 0)
        {
            console.MarkupLine("[yellow]No models are currently available across the mesh.[/]");
            return 0;
        }

        var table = new Table
        {
            Border = TableBorder.Rounded
        };
        table.AddColumn("Model ID");
        table.AddColumn("Owned By");
        table.AddColumn("Route");
        table.AddColumn("Context");
        table.AddColumn("Max Output");
        table.AddColumn("Modality");
        table.AddColumn("Upstream ID");

        foreach (MeshModelSummaryDto model in overview.Models)
        {
            string routeMarkup = model.IsLocal ? "[green]local[/]" : "[cyan]remote[/]";
            string contextText = model.ContextLength.HasValue ? model.ContextLength.Value.ToString("N0") : "-";
            string maxOutputText = model.MaxCompletionTokens.HasValue ? model.MaxCompletionTokens.Value.ToString("N0") : "-";
            string modalityText = !string.IsNullOrWhiteSpace(model.Modality) ? model.Modality : "-";
            table.AddRow(
                Markup.Escape(model.Id),
                Markup.Escape(model.OwnedBy),
                routeMarkup,
                Markup.Escape(contextText),
                Markup.Escape(maxOutputText),
                Markup.Escape(modalityText),
                Markup.Escape(model.UpstreamModelId));
        }

        console.Write(table);
        return 0;
    }
}
