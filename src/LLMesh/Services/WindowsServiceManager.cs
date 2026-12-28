using System.Security.Principal;
using System.Text;

namespace LLMesh.Services;

public sealed class WindowsServiceManager(
    IProcessRunner processRunner,
    Func<bool>? isElevatedCheck = null) : IServiceManager
{
    private const int ServiceDoesNotExistExitCode = 1060;
    private readonly Func<bool> _isElevated = isElevatedCheck ?? IsProcessElevated;

    public async Task<ServiceOperationResult> InstallAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        if (options.Scope == ServiceScope.System)
            return await InstallScmServiceAsync(options, startImmediately, cancellationToken);

        return await InstallScheduledTaskAsync(options, startImmediately, cancellationToken);
    }

    public async Task<ServiceOperationResult> UninstallAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == ServiceScope.System)
            return await UninstallScmServiceAsync(serviceName, cancellationToken);

        return await UninstallScheduledTaskAsync(serviceName, cancellationToken);
    }

    public async Task<ServiceOperationResult> StartAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == ServiceScope.System)
        {
            if (!_isElevated())
                return new ServiceOperationResult(false, "Administrator privileges are required to start a system Windows Service.");

            ProcessResult result = await processRunner.RunAsync("sc.exe", new[] { "start", serviceName }, cancellationToken);
            if (result.ExitCode != 0)
                return new ServiceOperationResult(false, FormatError($"Failed to start Windows Service '{serviceName}'", result));

            return new ServiceOperationResult(true, $"Started Windows Service '{serviceName}'.");
        }

        ProcessResult taskResult = await processRunner.RunAsync("schtasks.exe", new[] { "/Run", "/TN", serviceName }, cancellationToken);
        if (taskResult.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to start scheduled task '{serviceName}'", taskResult));

        return new ServiceOperationResult(true, $"Started scheduled task '{serviceName}'.");
    }

    public async Task<ServiceOperationResult> StopAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == ServiceScope.System)
        {
            if (!_isElevated())
                return new ServiceOperationResult(false, "Administrator privileges are required to stop a system Windows Service.");

            ProcessResult result = await processRunner.RunAsync("sc.exe", new[] { "stop", serviceName }, cancellationToken);
            if (result.ExitCode != 0)
                return new ServiceOperationResult(false, FormatError($"Failed to stop Windows Service '{serviceName}'", result));

            return new ServiceOperationResult(true, $"Stopped Windows Service '{serviceName}'.");
        }

        ProcessResult taskResult = await processRunner.RunAsync("schtasks.exe", new[] { "/End", "/TN", serviceName }, cancellationToken);
        if (taskResult.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to stop scheduled task '{serviceName}'", taskResult));

        return new ServiceOperationResult(true, $"Stopped scheduled task '{serviceName}'.");
    }

    public async Task<ServiceRuntimeStatus> GetStatusAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == ServiceScope.System)
            return await GetScmStatusAsync(serviceName, cancellationToken);

        return await GetScheduledTaskStatusAsync(serviceName, cancellationToken);
    }

    private async Task<ServiceOperationResult> InstallScheduledTaskAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        string xml = ServiceCommandLineBuilder.BuildWindowsScheduledTaskXml(options);
        string tempXmlPath = Path.Combine(Path.GetTempPath(), $"llmesh-task-{Guid.NewGuid():N}.xml");

        try
        {
            await File.WriteAllTextAsync(tempXmlPath, xml, Encoding.Unicode, cancellationToken);

            ProcessResult createResult = await processRunner.RunAsync(
                "schtasks.exe",
                new[] { "/Create", "/TN", options.ServiceName, "/XML", tempXmlPath, "/F" },
                cancellationToken);

            if (createResult.ExitCode != 0)
                return new ServiceOperationResult(false, FormatError($"Failed to create scheduled task '{options.ServiceName}'", createResult));
        }
        finally
        {
            if (File.Exists(tempXmlPath))
                File.Delete(tempXmlPath);
        }

        if (startImmediately)
        {
            ServiceOperationResult startResult = await StartAsync(options.ServiceName, ServiceScope.User, cancellationToken);
            if (!startResult.Succeeded)
                return new ServiceOperationResult(false, $"Scheduled task '{options.ServiceName}' was installed, but failed to start: {startResult.Message}");
        }

        return new ServiceOperationResult(true, $"Installed user background task '{options.ServiceName}' (runs at logon, no admin required).");
    }

    private async Task<ServiceOperationResult> UninstallScheduledTaskAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        await processRunner.RunAsync("schtasks.exe", new[] { "/End", "/TN", serviceName }, cancellationToken);

        ProcessResult deleteResult = await processRunner.RunAsync(
            "schtasks.exe",
            new[] { "/Delete", "/TN", serviceName, "/F" },
            cancellationToken);

        if (deleteResult.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to remove scheduled task '{serviceName}'", deleteResult));

        return new ServiceOperationResult(true, $"Uninstalled user background task '{serviceName}'.");
    }

    private async Task<ServiceRuntimeStatus> GetScheduledTaskStatusAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "schtasks.exe",
            new[] { "/Query", "/TN", serviceName, "/FO", "LIST", "/V" },
            cancellationToken);

        if (result.ExitCode != 0)
        {
            return new ServiceRuntimeStatus
            {
                IsInstalled = false,
                IsRunning = false,
                ServiceName = serviceName,
                Scope = ServiceScope.User,
                BackendName = "Windows Task Scheduler",
                StateDescription = "Not installed"
            };
        }

        string statusValue = ParseField(result.StandardOutput, "Status:");
        bool isRunning = string.Equals(statusValue, "Running", StringComparison.OrdinalIgnoreCase);

        return new ServiceRuntimeStatus
        {
            IsInstalled = true,
            IsRunning = isRunning,
            ServiceName = serviceName,
            Scope = ServiceScope.User,
            BackendName = "Windows Task Scheduler",
            StateDescription = string.IsNullOrWhiteSpace(statusValue) ? "Installed" : statusValue
        };
    }

    private async Task<ServiceOperationResult> InstallScmServiceAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to install a system Windows Service. Re-run in an elevated terminal, or omit --system for a user background task.");

        string binPath = ServiceCommandLineBuilder.BuildWindowsScmBinPath(options);
        ProcessResult queryResult = await processRunner.RunAsync("sc.exe", new[] { "query", options.ServiceName }, cancellationToken);

        if (queryResult.ExitCode == 0)
        {
            await processRunner.RunAsync("sc.exe", new[] { "stop", options.ServiceName }, cancellationToken);
            ProcessResult configResult = await processRunner.RunAsync(
                "sc.exe",
                new[] { "config", options.ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", "LLMesh Local LLM Mesh" },
                cancellationToken);

            if (configResult.ExitCode != 0)
                return new ServiceOperationResult(false, FormatError($"Failed to update Windows Service '{options.ServiceName}'", configResult));
        }
        else
        {
            ProcessResult createResult = await processRunner.RunAsync(
                "sc.exe",
                new[] { "create", options.ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", "LLMesh Local LLM Mesh" },
                cancellationToken);

            if (createResult.ExitCode != 0)
                return new ServiceOperationResult(false, FormatError($"Failed to create Windows Service '{options.ServiceName}'", createResult));
        }

        await processRunner.RunAsync(
            "sc.exe",
            new[] { "description", options.ServiceName, "Shares local LLM inference servers across a private Tailscale mesh." },
            cancellationToken);

        await processRunner.RunAsync(
            "sc.exe",
            new[] { "failure", options.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/30000" },
            cancellationToken);

        if (startImmediately)
        {
            ServiceOperationResult startResult = await StartAsync(options.ServiceName, ServiceScope.System, cancellationToken);
            if (!startResult.Succeeded)
                return new ServiceOperationResult(false, $"Windows Service '{options.ServiceName}' was installed, but failed to start: {startResult.Message}");
        }

        return new ServiceOperationResult(true, $"Installed system Windows Service '{options.ServiceName}'.");
    }

    private async Task<ServiceOperationResult> UninstallScmServiceAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to uninstall a system Windows Service.");

        await processRunner.RunAsync("sc.exe", new[] { "stop", serviceName }, cancellationToken);

        ProcessResult deleteResult = await processRunner.RunAsync("sc.exe", new[] { "delete", serviceName }, cancellationToken);
        if (deleteResult.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to delete Windows Service '{serviceName}'", deleteResult));

        return new ServiceOperationResult(true, $"Uninstalled system Windows Service '{serviceName}'.");
    }

    private async Task<ServiceRuntimeStatus> GetScmStatusAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync("sc.exe", new[] { "query", serviceName }, cancellationToken);
        if (result.ExitCode == ServiceDoesNotExistExitCode || result.ExitCode != 0)
        {
            return new ServiceRuntimeStatus
            {
                IsInstalled = false,
                IsRunning = false,
                ServiceName = serviceName,
                Scope = ServiceScope.System,
                BackendName = "Windows Service (SCM)",
                StateDescription = "Not installed"
            };
        }

        string stateLine = ParseField(result.StandardOutput, "STATE");
        bool isRunning = stateLine.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        string stateDescription = stateLine.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)
            ? "Running"
            : stateLine.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)
                ? "Stopped"
                : string.IsNullOrWhiteSpace(stateLine) ? "Installed" : stateLine;

        return new ServiceRuntimeStatus
        {
            IsInstalled = true,
            IsRunning = isRunning,
            ServiceName = serviceName,
            Scope = ServiceScope.System,
            BackendName = "Windows Service (SCM)",
            StateDescription = stateDescription
        };
    }

    private static string ParseField(string output, string prefix)
    {
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            int colonIndex = line.IndexOf(':');
            if (colonIndex >= 0 && colonIndex < line.Length - 1)
                return line[(colonIndex + 1)..].Trim();

            return line[prefix.Length..].Trim();
        }

        return string.Empty;
    }

    private static string FormatError(string summary, ProcessResult result)
    {
        string detail = !string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardError.Trim()
            : result.StandardOutput.Trim();

        if (string.IsNullOrWhiteSpace(detail))
            return $"{summary} (exit code {result.ExitCode}).";

        return $"{summary}: {detail}";
    }

    private static bool IsProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}
