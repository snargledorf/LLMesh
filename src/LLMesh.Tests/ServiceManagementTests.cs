using LLMesh.Cli;
using LLMesh.Config;
using LLMesh.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class ServiceManagementTests
{
    [Fact]
    public void BuildUpArguments_IncludesDotNetPrefixAndOptionalFlags()
    {
        var options = new ServiceOptions
        {
            ExecutablePath = @"C:\Program Files\dotnet\dotnet.exe",
            HostArgumentsPrefix = @"C:\Apps\LLMesh\LLMesh.dll",
            ConfigPath = @"C:\ProgramData\LLMesh\config.json",
            StateDir = @"C:\ProgramData\LLMesh\tsnet",
            LogFilePath = @"C:\ProgramData\LLMesh\llmesh.log",
            Hostname = "gpu-rig",
            GatewayPort = 12435,
            MeshTag = "tag:llmesh"
        };

        string args = ServiceCommandLineBuilder.BuildUpArguments(options);

        Assert.StartsWith("\"C:\\Apps\\LLMesh\\LLMesh.dll\" up --no-browser --service", args);
        Assert.Contains("--config \"C:\\ProgramData\\LLMesh\\config.json\"", args);
        Assert.Contains("--state-dir \"C:\\ProgramData\\LLMesh\\tsnet\"", args);
        Assert.Contains("--log-file \"C:\\ProgramData\\LLMesh\\llmesh.log\"", args);
        Assert.Contains("--hostname \"gpu-rig\"", args);
        Assert.Contains("--gateway-port 12435", args);
        Assert.Contains("--mesh-tag \"tag:llmesh\"", args);
    }

    [Fact]
    public void BuildSystemdUnitFile_ConfiguresMultiUserAndAutoRestart()
    {
        var options = new ServiceOptions
        {
            ServiceName = "LLMesh",
            ExecutablePath = "/opt/llmesh/LLMesh"
        };

        string unit = ServiceCommandLineBuilder.BuildSystemdUnitFile(options);

        Assert.Contains("WantedBy=multi-user.target", unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.Contains("RestartSec=10", unit);
    }

    [Fact]
    public async Task WindowsServiceManager_RequiresElevationAndConfiguresAutoRestart()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-scm-{Guid.NewGuid():N}");
        try
        {
            var unprivilegedRunner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
            var unprivilegedManager = new WindowsServiceManager(unprivilegedRunner, () => false);

            var options = new ServiceOptions
            {
                ServiceName = "LLMesh",
                ExecutablePath = @"C:\Program Files\LLMesh\LLMesh.exe",
                ConfigPath = Path.Combine(tempDir, "config.json"),
                StateDir = Path.Combine(tempDir, "tsnet"),
                LogFilePath = Path.Combine(tempDir, "llmesh.log")
            };

            ServiceOperationResult denied = await unprivilegedManager.InstallAsync(options, startImmediately: true, CancellationToken.None);
            Assert.False(denied.Succeeded);
            Assert.Empty(unprivilegedRunner.Calls);

            var elevatedRunner = new FakeProcessRunner((file, args) =>
            {
                if (file == "sc.exe" && args[0] == "query")
                    return new ProcessResult(1060, string.Empty, "service does not exist");

                return new ProcessResult(0, "SUCCESS", string.Empty);
            });
            var elevatedManager = new WindowsServiceManager(elevatedRunner, () => true);

            ServiceRuntimeStatus notInstalled = await elevatedManager.GetStatusAsync("LLMesh", CancellationToken.None);
            Assert.False(notInstalled.IsInstalled);

            ServiceOperationResult installed = await elevatedManager.InstallAsync(options, startImmediately: true, CancellationToken.None);
            Assert.True(installed.Succeeded);
            Assert.Contains(elevatedRunner.Calls, c => c.FileName == "icacls.exe");
            Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "create");
            Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "failure");
            Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "start");

            ServiceOperationResult uninstalled = await elevatedManager.UninstallAsync("LLMesh", CancellationToken.None);
            Assert.True(uninstalled.Succeeded);
            Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "delete");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsServiceManager_TreatsAlreadyRunningAndAlreadyStoppedAsSuccess()
    {
        var runner = new FakeProcessRunner((file, args) =>
        {
            if (file == "sc.exe" && args[0] == "start")
                return new ProcessResult(1056, "An instance of the service is already running.", string.Empty);
            if (file == "sc.exe" && args[0] == "stop")
                return new ProcessResult(1062, "The service has not been started.", string.Empty);

            return new ProcessResult(0, "STATE              : 4  RUNNING", string.Empty);
        });
        var manager = new WindowsServiceManager(runner, () => true);

        Assert.True((await manager.StartAsync("LLMesh", CancellationToken.None)).Succeeded);
        Assert.True((await manager.StopAsync("LLMesh", CancellationToken.None)).Succeeded);

        ServiceRuntimeStatus status = await manager.GetStatusAsync("LLMesh", CancellationToken.None);
        Assert.True(status.IsInstalled);
        Assert.True(status.IsRunning);
        Assert.Equal("Running", status.StateDescription);
    }

    [Fact]
    public void CommandApp_RegistersServiceBranchAndAliases()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        var fakeServiceManager = new FakeServiceManager();
        CommandApp app = LLMeshCommandApp.Create(console, httpClient, fakeServiceManager);

        int rootExit = app.Run(new[] { "--help" });
        string rootOutput = writer.ToString();
        Assert.Equal(0, rootExit);
        Assert.Contains("service", rootOutput);
        Assert.Contains("install", rootOutput);
        Assert.Contains("uninstall", rootOutput);

        writer.GetStringBuilder().Clear();
        int branchExit = app.Run(new[] { "service", "--help" });
        string branchOutput = writer.ToString();
        Assert.Equal(0, branchExit);
        Assert.Contains("install", branchOutput);
        Assert.Contains("uninstall", branchOutput);
        Assert.Contains("start", branchOutput);
        Assert.Contains("stop", branchOutput);
        Assert.Contains("status", branchOutput);

        writer.GetStringBuilder().Clear();
        int statusExit = app.Run(new[] { "service", "status" });
        string statusOutput = writer.ToString();
        Assert.Equal(0, statusExit);
        Assert.Contains("LLMesh", statusOutput);
        Assert.Contains("Running", statusOutput);
        Assert.Contains("OpenAI API", statusOutput);
        Assert.Contains("http://127.0.0.1:12435/v1", statusOutput);
    }

    [Fact]
    public void ServiceStatusCommand_ShowsDashWhenNotInstalled()
    {
        using var writer = new StringWriter();
        IAnsiConsole console = CreateTestConsole(writer);
        using var httpClient = new HttpClient();
        var notInstalledManager = new FakeServiceManager(isInstalled: false, isRunning: false, gatewayUrl: null);
        CommandApp app = LLMeshCommandApp.Create(console, httpClient, notInstalledManager);

        int statusExit = app.Run(new[] { "service", "status" });
        string statusOutput = writer.ToString();

        Assert.Equal(0, statusExit);
        Assert.Contains("OpenAI API", statusOutput);
        Assert.Contains("Not installed", statusOutput);
        Assert.DoesNotContain("http://127.0.0.1:", statusOutput);
    }

    [Fact]
    public void ResolveGatewayPort_UsesOverrideConfigOrDefault()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-port-{Guid.NewGuid():N}");
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            LLMeshConfig config = ConfigStore.CreateStarterConfig();
            config.GatewayPort = 13435;
            ConfigStore.Save(config, configPath);

            int fromFlag = ServiceCommandLineBuilder.ResolveGatewayPort(
                $"\"C:\\Program Files\\LLMesh\\LLMesh.exe\" up --config \"{configPath}\" --gateway-port 12435");
            int fromConfig = ServiceCommandLineBuilder.ResolveGatewayPort(
                $"\"C:\\Program Files\\LLMesh\\LLMesh.exe\" up --config \"{configPath}\"");
            int fromDefault = ServiceCommandLineBuilder.ResolveGatewayPort(
                "\"C:\\Program Files\\LLMesh\\LLMesh.exe\" up",
                Path.Combine(tempDir, "missing.json"));

            Assert.Equal(12435, fromFlag);
            Assert.Equal(13435, fromConfig);
            Assert.Equal(11435, fromDefault);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsServiceManager_GetStatusAsync_ParsesGatewayUrlFromScQc()
    {
        var runner = new FakeProcessRunner((file, args) =>
        {
            if (file == "sc.exe" && args[0] == "query")
                return new ProcessResult(0, "STATE              : 4  RUNNING", string.Empty);
            if (file == "sc.exe" && args[0] == "qc")
                return new ProcessResult(0, "BINARY_PATH_NAME   : \"C:\\Program Files\\LLMesh\\LLMesh.exe\" up --no-browser --service --gateway-port 12435", string.Empty);

            return new ProcessResult(0, string.Empty, string.Empty);
        });
        var manager = new WindowsServiceManager(runner, () => true);

        ServiceRuntimeStatus status = await manager.GetStatusAsync("LLMesh", CancellationToken.None);

        Assert.True(status.IsInstalled);
        Assert.True(status.IsRunning);
        Assert.Equal("http://127.0.0.1:12435/v1", status.GatewayUrl);
    }

    private static IAnsiConsole CreateTestConsole(StringWriter writer)
    {
        return AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(writer)
        });
    }

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler) : IProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments)> Calls { get; } = new List<(string, IReadOnlyList<string>)>();

        public Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return Task.FromResult(handler(fileName, arguments));
        }
    }

    private sealed class FakeServiceManager(
        bool isInstalled = true,
        bool isRunning = true,
        string? gatewayUrl = "http://127.0.0.1:12435/v1") : IServiceManager
    {
        public Task<ServiceOperationResult> InstallAsync(ServiceOptions options, bool startImmediately, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Installed"));
        }

        public Task<ServiceOperationResult> UninstallAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Uninstalled"));
        }

        public Task<ServiceOperationResult> StartAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Started"));
        }

        public Task<ServiceOperationResult> StopAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Stopped"));
        }

        public Task<ServiceRuntimeStatus> GetStatusAsync(string serviceName, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceRuntimeStatus
            {
                ServiceName = serviceName,
                IsInstalled = isInstalled,
                IsRunning = isRunning,
                BackendName = "Fake",
                StateDescription = isRunning ? "Running" : isInstalled ? "Stopped" : "Not installed",
                GatewayUrl = gatewayUrl
            });
        }
    }
}
