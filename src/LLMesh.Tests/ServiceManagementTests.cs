using System.Xml.Linq;
using LLMesh.Cli;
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
            ConfigPath = @"C:\Users\Test\AppData\Roaming\llmesh\config.json",
            StateDir = @"C:\Users\Test\AppData\Roaming\llmesh\tsnet",
            LogFilePath = @"C:\Users\Test\AppData\Roaming\llmesh\llmesh.log",
            Hostname = "gpu-rig",
            GatewayPort = 12435,
            MeshTag = "tag:llmesh"
        };

        string args = ServiceCommandLineBuilder.BuildUpArguments(options);

        Assert.StartsWith("\"C:\\Apps\\LLMesh\\LLMesh.dll\" up --no-browser --service", args);
        Assert.Contains("--config \"C:\\Users\\Test\\AppData\\Roaming\\llmesh\\config.json\"", args);
        Assert.Contains("--state-dir \"C:\\Users\\Test\\AppData\\Roaming\\llmesh\\tsnet\"", args);
        Assert.Contains("--log-file \"C:\\Users\\Test\\AppData\\Roaming\\llmesh\\llmesh.log\"", args);
        Assert.Contains("--hostname \"gpu-rig\"", args);
        Assert.Contains("--gateway-port 12435", args);
        Assert.Contains("--mesh-tag \"tag:llmesh\"", args);
    }

    [Fact]
    public void BuildWindowsScheduledTaskXml_GeneratesValidLeastPrivilegeHiddenTask()
    {
        var options = new ServiceOptions
        {
            ServiceName = "LLMesh",
            Scope = ServiceScope.User,
            ExecutablePath = @"C:\Tools\LLMesh\LLMesh.exe",
            ConfigPath = @"C:\Users\Test\AppData\Roaming\llmesh\config.json",
            StateDir = @"C:\Users\Test\AppData\Roaming\llmesh\tsnet",
            LogFilePath = @"C:\Users\Test\AppData\Roaming\llmesh\llmesh.log"
        };

        string xml = ServiceCommandLineBuilder.BuildWindowsScheduledTaskXml(options);
        XDocument doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("true", doc.Descendants(ns + "Hidden").Single().Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("LeastPrivilege", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal(@"C:\Tools\LLMesh\LLMesh.exe", doc.Descendants(ns + "Command").Single().Value);
        Assert.Contains("up --no-browser --service", doc.Descendants(ns + "Arguments").Single().Value);
    }

    [Fact]
    public void BuildSystemdUnitFile_UsesCorrectTargetForScope()
    {
        var userOptions = new ServiceOptions
        {
            ServiceName = "LLMesh",
            Scope = ServiceScope.User,
            ExecutablePath = "/opt/llmesh/LLMesh"
        };
        var systemOptions = new ServiceOptions
        {
            ServiceName = "LLMesh",
            Scope = ServiceScope.System,
            ExecutablePath = "/opt/llmesh/LLMesh"
        };

        string userUnit = ServiceCommandLineBuilder.BuildSystemdUnitFile(userOptions);
        string systemUnit = ServiceCommandLineBuilder.BuildSystemdUnitFile(systemOptions);

        Assert.Contains("WantedBy=default.target", userUnit);
        Assert.Contains("WantedBy=multi-user.target", systemUnit);
        Assert.Contains("Restart=on-failure", userUnit);
    }

    [Fact]
    public async Task WindowsServiceManager_UserScope_UsesScheduledTasks()
    {
        var runner = new FakeProcessRunner((file, args) =>
        {
            if (file == "schtasks.exe" && args.Contains("/Query"))
                return new ProcessResult(0, "TaskName: \\LLMesh\r\nStatus: Running\r\n", string.Empty);

            return new ProcessResult(0, "SUCCESS", string.Empty);
        });

        var manager = new WindowsServiceManager(runner, () => false);
        var options = new ServiceOptions
        {
            ServiceName = "LLMesh",
            Scope = ServiceScope.User,
            ExecutablePath = @"C:\Apps\LLMesh.exe",
            ConfigPath = @"C:\cfg\config.json",
            StateDir = @"C:\cfg\tsnet",
            LogFilePath = @"C:\cfg\llmesh.log"
        };

        ServiceOperationResult install = await manager.InstallAsync(options, startImmediately: true, CancellationToken.None);
        Assert.True(install.Succeeded);
        Assert.Contains(runner.Calls, c => c.FileName == "schtasks.exe" && c.Arguments.Contains("/Create"));
        Assert.Contains(runner.Calls, c => c.FileName == "schtasks.exe" && c.Arguments.Contains("/Run"));

        ServiceRuntimeStatus status = await manager.GetStatusAsync("LLMesh", ServiceScope.User, CancellationToken.None);
        Assert.True(status.IsInstalled);
        Assert.True(status.IsRunning);
        Assert.Equal("Running", status.StateDescription);

        ServiceOperationResult uninstall = await manager.UninstallAsync("LLMesh", ServiceScope.User, CancellationToken.None);
        Assert.True(uninstall.Succeeded);
        Assert.Contains(runner.Calls, c => c.FileName == "schtasks.exe" && c.Arguments.Contains("/End"));
        Assert.Contains(runner.Calls, c => c.FileName == "schtasks.exe" && c.Arguments.Contains("/Delete"));
    }

    [Fact]
    public async Task WindowsServiceManager_SystemScope_RequiresElevationAndUsesSc()
    {
        var unprivilegedRunner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var unprivilegedManager = new WindowsServiceManager(unprivilegedRunner, () => false);

        var options = new ServiceOptions
        {
            ServiceName = "LLMesh",
            Scope = ServiceScope.System,
            ExecutablePath = @"C:\Apps\LLMesh.exe"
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

        ServiceRuntimeStatus notInstalled = await elevatedManager.GetStatusAsync("LLMesh", ServiceScope.System, CancellationToken.None);
        Assert.False(notInstalled.IsInstalled);

        ServiceOperationResult installed = await elevatedManager.InstallAsync(options, startImmediately: true, CancellationToken.None);
        Assert.True(installed.Succeeded);
        Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "create");
        Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "failure");
        Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "start");

        ServiceOperationResult uninstalled = await elevatedManager.UninstallAsync("LLMesh", ServiceScope.System, CancellationToken.None);
        Assert.True(uninstalled.Succeeded);
        Assert.Contains(elevatedRunner.Calls, c => c.FileName == "sc.exe" && c.Arguments[0] == "delete");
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
    }

    private static IAnsiConsole CreateTestConsole(StringWriter writer)
    {
        return AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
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

    private sealed class FakeServiceManager : IServiceManager
    {
        public Task<ServiceOperationResult> InstallAsync(ServiceOptions options, bool startImmediately, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Installed"));
        }

        public Task<ServiceOperationResult> UninstallAsync(string serviceName, ServiceScope scope, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Uninstalled"));
        }

        public Task<ServiceOperationResult> StartAsync(string serviceName, ServiceScope scope, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Started"));
        }

        public Task<ServiceOperationResult> StopAsync(string serviceName, ServiceScope scope, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceOperationResult(true, "Stopped"));
        }

        public Task<ServiceRuntimeStatus> GetStatusAsync(string serviceName, ServiceScope scope, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ServiceRuntimeStatus
            {
                ServiceName = serviceName,
                Scope = scope,
                IsInstalled = true,
                IsRunning = true,
                BackendName = "Fake",
                StateDescription = "Running"
            });
        }
    }
}
