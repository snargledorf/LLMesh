using System.Security.Principal;
using LLMesh.Config;

namespace LLMesh.Services;

public sealed class WindowsServiceManager(
    IProcessRunner processRunner,
    Func<bool>? isElevatedCheck = null) : IServiceManager
{
    private const int ServiceAlreadyRunningExitCode = 1056;
    private const int ServiceDoesNotExistExitCode = 1060;
    private const int ServiceNotActiveExitCode = 1062;
    private readonly Func<bool> _isElevated = isElevatedCheck ?? IsProcessElevated;

    public async Task<ServiceOperationResult> InstallAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to install the LLMesh Windows Service. Re-run in an elevated terminal.");

        await RestrictDirectoryToSystemAndAdminsAsync(Path.GetDirectoryName(options.ConfigPath), cancellationToken);
        await RestrictDirectoryToSystemAndAdminsAsync(options.StateDir, cancellationToken);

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
            ServiceOperationResult startResult = await StartAsync(options.ServiceName, cancellationToken);
            if (!startResult.Succeeded)
                return new ServiceOperationResult(false, $"Windows Service '{options.ServiceName}' was installed, but failed to start: {startResult.Message}");
        }

        return new ServiceOperationResult(true, $"Installed Windows Service '{options.ServiceName}' (starts at boot with automatic restart on failure).");
    }

    public async Task<ServiceOperationResult> UninstallAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to uninstall the LLMesh Windows Service. Re-run in an elevated terminal.");

        await processRunner.RunAsync("sc.exe", new[] { "stop", serviceName }, cancellationToken);

        ProcessResult deleteResult = await processRunner.RunAsync("sc.exe", new[] { "delete", serviceName }, cancellationToken);
        if (deleteResult.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to delete Windows Service '{serviceName}'", deleteResult));

        return new ServiceOperationResult(true, $"Uninstalled Windows Service '{serviceName}'.");
    }

    public async Task<ServiceOperationResult> StartAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to start the LLMesh Windows Service. Re-run in an elevated terminal.");

        ProcessResult result = await processRunner.RunAsync("sc.exe", new[] { "start", serviceName }, cancellationToken);
        if (result.ExitCode == ServiceAlreadyRunningExitCode)
            return new ServiceOperationResult(true, $"Windows Service '{serviceName}' is already running.");

        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to start Windows Service '{serviceName}'", result));

        return new ServiceOperationResult(true, $"Started Windows Service '{serviceName}'.");
    }

    public async Task<ServiceOperationResult> StopAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Administrator privileges are required to stop the LLMesh Windows Service. Re-run in an elevated terminal.");

        ProcessResult result = await processRunner.RunAsync("sc.exe", new[] { "stop", serviceName }, cancellationToken);
        if (result.ExitCode == ServiceNotActiveExitCode)
            return new ServiceOperationResult(true, $"Windows Service '{serviceName}' is already stopped.");

        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, FormatError($"Failed to stop Windows Service '{serviceName}'", result));

        return new ServiceOperationResult(true, $"Stopped Windows Service '{serviceName}'.");
    }

    public async Task<ServiceRuntimeStatus> GetStatusAsync(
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

        string? commandLine = null;
        ProcessResult qcResult = await processRunner.RunAsync("sc.exe", new[] { "qc", serviceName }, cancellationToken);
        if (qcResult.ExitCode == 0)
            commandLine = ParseField(qcResult.StandardOutput, "BINARY_PATH_NAME");

        int gatewayPort = ServiceCommandLineBuilder.ResolveGatewayPort(commandLine, ConfigStore.GetSystemConfigPath());

        return new ServiceRuntimeStatus
        {
            IsInstalled = true,
            IsRunning = isRunning,
            ServiceName = serviceName,
            BackendName = "Windows Service (SCM)",
            StateDescription = stateDescription,
            GatewayUrl = $"http://127.0.0.1:{gatewayPort}/v1"
        };
    }

    private async Task RestrictDirectoryToSystemAndAdminsAsync(string? directoryPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;

        Directory.CreateDirectory(directoryPath);
        await processRunner.RunAsync(
            "icacls.exe",
            new[]
            {
                directoryPath,
                "/inheritance:r",
                "/grant:r",
                "*S-1-5-18:(OI)(CI)F",
                "*S-1-5-32-544:(OI)(CI)F"
            },
            cancellationToken);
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
