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
                .WithExample("up", "--daemon")
                .WithExample("up", "--no-browser", "--mesh-tag", "tag:llmesh");

            config.AddCommand<DownCommand>("down")
                .WithAlias("stop")
                .WithDescription("Stop a running LLMesh user daemon started with 'llmesh up --daemon'.")
                .WithExample("down");

            config.AddCommand<LoginCommand>("login")
                .WithDescription("Authenticate a running LLMesh daemon or system service with Tailscale.")
                .WithExample("login")
                .WithExample("login", "--no-browser");

            config.AddCommand<StatusCommand>("status")
                .WithDescription("Show discovered mesh nodes, connection types, and hosted models.")
                .WithExample("status");

            config.AddCommand<ModelsCommand>("models")
                .WithDescription("Show the aggregated model catalog across the entire mesh.")
                .WithExample("models");

            config.AddCommand<LogoutCommand>("logout")
                .WithDescription("Sign out of Tailscale and clear saved node state.")
                .WithExample("logout")
                .WithExample("logout", "--service")
                .WithExample("logout", "--local-only");

            config.AddCommand<ServiceInstallCommand>("install")
                .WithDescription("Install LLMesh as a system service (requires Administrator/sudo).")
                .WithExample("install");

            config.AddCommand<ServiceUninstallCommand>("uninstall")
                .WithDescription("Uninstall the LLMesh system service (requires Administrator/sudo).")
                .WithExample("uninstall");

            config.AddBranch("service", service =>
            {
                service.SetDescription("Manage LLMesh as a system service (Windows Service / systemd; requires Administrator/sudo).");

                service.AddCommand<ServiceInstallCommand>("install")
                    .WithDescription("Install and optionally start LLMesh as a system service with auto-restart.")
                    .WithExample("service", "install")
                    .WithExample("service", "install", "--no-start");

                service.AddCommand<ServiceUninstallCommand>("uninstall")
                    .WithDescription("Stop and remove the installed LLMesh system service.")
                    .WithExample("service", "uninstall");

                service.AddCommand<ServiceStartCommand>("start")
                    .WithDescription("Start the installed LLMesh system service.")
                    .WithExample("service", "start");

                service.AddCommand<ServiceStopCommand>("stop")
                    .WithDescription("Stop the running LLMesh system service.")
                    .WithExample("service", "stop");

                service.AddCommand<ServiceStatusCommand>("status")
                    .WithDescription("Check whether the LLMesh system service is installed and running.")
                    .WithExample("service", "status");
            });
        });

        return app;
    }
}
