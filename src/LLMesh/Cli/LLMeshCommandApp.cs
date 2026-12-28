using LLMesh.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public static class LLMeshCommandApp
{
    public static CommandApp Create(
        IAnsiConsole? console = null,
        HttpClient? httpClient = null,
        IServiceManager? serviceManager = null)
    {
        IAnsiConsole effectiveConsole = console ?? AnsiConsole.Console;
        HttpClient effectiveHttpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        IServiceManager effectiveServiceManager = serviceManager ?? ServiceManagerFactory.Create(new ProcessRunner());

        var services = new ServiceCollection();
        services.AddSingleton(effectiveConsole);
        services.AddSingleton(effectiveHttpClient);
        services.AddSingleton(effectiveServiceManager);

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

            config.AddCommand<ServiceInstallCommand>("install")
                .WithDescription("Install LLMesh as a background service (alias for 'service install').")
                .WithExample("install")
                .WithExample("install", "--system");

            config.AddCommand<ServiceUninstallCommand>("uninstall")
                .WithDescription("Uninstall the LLMesh background service (alias for 'service uninstall').")
                .WithExample("uninstall")
                .WithExample("uninstall", "--system");

            config.AddBranch("service", service =>
            {
                service.SetDescription("Manage LLMesh as a user background task or system service.");

                service.AddCommand<ServiceInstallCommand>("install")
                    .WithDescription("Install and optionally start LLMesh as a background service.")
                    .WithExample("service", "install")
                    .WithExample("service", "install", "--system");

                service.AddCommand<ServiceUninstallCommand>("uninstall")
                    .WithDescription("Stop and remove the installed LLMesh background service.")
                    .WithExample("service", "uninstall");

                service.AddCommand<ServiceStartCommand>("start")
                    .WithDescription("Start the installed LLMesh background service.")
                    .WithExample("service", "start");

                service.AddCommand<ServiceStopCommand>("stop")
                    .WithDescription("Stop the running LLMesh background service.")
                    .WithExample("service", "stop");

                service.AddCommand<ServiceStatusCommand>("status")
                    .WithDescription("Check whether the LLMesh background service is installed and running.")
                    .WithExample("service", "status");
            });
        });

        return app;
    }
}
