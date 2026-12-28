using LLMesh.Cli;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            AnsiConsole.MarkupLine("\n[yellow]Shutting down LLMesh...[/]");
            cts.Cancel();
        };

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        CommandApp app = LLMeshCommandApp.Create(AnsiConsole.Console, httpClient);
        return await app.RunAsync(args, cts.Token);
    }
}
