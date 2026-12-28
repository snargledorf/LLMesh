using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public static class LLMeshCommandApp
{
    public static CommandApp Create(IAnsiConsole? console = null, HttpClient? httpClient = null)
    {
        IAnsiConsole effectiveConsole = console ?? AnsiConsole.Console;
        HttpClient effectiveHttpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var services = new ServiceCollection();
        services.AddSingleton(effectiveConsole);
        services.AddSingleton(effectiveHttpClient);

        var registrar = new TypeRegistrar(services);
        var app = new CommandApp(registrar);

        app.Configure(config =>
        {
            config.SetApplicationName("llmesh");
            config.ConfigureConsole(effectiveConsole);

            config.AddCommand<InitCommand>("init")
                .WithDescription("Create a starter config.json in %APPDATA%\\llmesh.")
                .WithExample("init")
                .WithExample("init", "--force", "--hostname", "gpu-rig");

            config.AddCommand<UpCommand>("up")
                .WithDescription("Start the tsnet sidecar, discovery, and local OpenAI-compatible /v1 gateway.")
                .WithExample("up")
                .WithExample("up", "--no-browser", "--mesh-tag", "tag:llmesh");

            config.AddCommand<StatusCommand>("status")
                .WithDescription("Show discovered mesh nodes, connection types, and hosted models.")
                .WithExample("status");

            config.AddCommand<ModelsCommand>("models")
                .WithDescription("Show the aggregated model catalog across the entire mesh.")
                .WithExample("models");
        });

        return app;
    }
}
