using LLMesh.Config;

namespace LLMesh.Services;

public sealed class LinuxSystemdServiceManager(
    IProcessRunner processRunner,
    Func<bool>? isElevatedCheck = null) : IServiceManager
{
    private readonly Func<bool> _isElevated = isElevatedCheck ?? (() => Environment.IsPrivilegedProcess);

    public async Task<ServiceOperationResult> InstallAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Root/sudo privileges are required to install the LLMesh systemd service.");

        string unitPath = GetUnitFilePath(options.ServiceName);
        string? directory = Path.GetDirectoryName(unitPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string unitContent = ServiceCommandLineBuilder.BuildSystemdUnitFile(options);
        await File.WriteAllTextAsync(unitPath, unitContent, cancellationToken);

        string unitName = GetUnitName(options.ServiceName);
        await processRunner.RunAsync("systemctl", new[] { "daemon-reload" }, cancellationToken);

        string[] enableArgs = startImmediately
            ? new[] { "enable", "--now", unitName }
            : new[] { "enable", unitName };

        ProcessResult enableResult = await processRunner.RunAsync("systemctl", enableArgs, cancellationToken);
        if (enableResult.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to enable systemd unit '{unitName}': {enableResult.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Installed systemd service '{unitName}' (starts at boot with automatic restart on failure).");
    }

    public async Task<ServiceOperationResult> UninstallAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Root/sudo privileges are required to uninstall the LLMesh systemd service.");

        string unitName = GetUnitName(serviceName);
        await processRunner.RunAsync("systemctl", new[] { "disable", "--now", unitName }, cancellationToken);

        string unitPath = GetUnitFilePath(serviceName);
        if (File.Exists(unitPath))
            File.Delete(unitPath);

        await processRunner.RunAsync("systemctl", new[] { "daemon-reload" }, cancellationToken);
        return new ServiceOperationResult(true, $"Uninstalled systemd service '{unitName}'.");
    }

    public async Task<ServiceOperationResult> StartAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Root/sudo privileges are required to start the LLMesh systemd service.");

        string unitName = GetUnitName(serviceName);
        ProcessResult result = await processRunner.RunAsync("systemctl", new[] { "start", unitName }, cancellationToken);
        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to start systemd service '{unitName}': {result.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Started systemd service '{unitName}'.");
    }

    public async Task<ServiceOperationResult> StopAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!_isElevated())
            return new ServiceOperationResult(false, "Root/sudo privileges are required to stop the LLMesh systemd service.");

        string unitName = GetUnitName(serviceName);
        ProcessResult result = await processRunner.RunAsync("systemctl", new[] { "stop", unitName }, cancellationToken);
        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to stop systemd service '{unitName}': {result.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Stopped systemd service '{unitName}'.");
    }

    public async Task<ServiceRuntimeStatus> GetStatusAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        string unitPath = GetUnitFilePath(serviceName);
        string unitName = GetUnitName(serviceName);

        if (!File.Exists(unitPath))
        {
            return new ServiceRuntimeStatus
            {
                IsInstalled = false,
                IsRunning = false,
                ServiceName = serviceName,
                BackendName = "systemd",
                StateDescription = "Not installed"
            };
        }

        ProcessResult activeResult = await processRunner.RunAsync("systemctl", new[] { "is-active", unitName }, cancellationToken);
        string state = activeResult.StandardOutput.Trim();
        bool isRunning = string.Equals(state, "active", StringComparison.OrdinalIgnoreCase);

        string? execStart = null;
        try
        {
            foreach (string line in await File.ReadAllLinesAsync(unitPath, cancellationToken))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("ExecStart=", StringComparison.OrdinalIgnoreCase))
                {
                    execStart = trimmed["ExecStart=".Length..].Trim();
                    break;
                }
            }
        }
        catch (Exception)
        {
            // Ignore unreadable unit file and fall back to default config/port.
        }

        int gatewayPort = ServiceCommandLineBuilder.ResolveGatewayPort(execStart, ConfigStore.GetSystemConfigPath());

        return new ServiceRuntimeStatus
        {
            IsInstalled = true,
            IsRunning = isRunning,
            ServiceName = serviceName,
            BackendName = "systemd",
            StateDescription = string.IsNullOrWhiteSpace(state) ? "installed" : state,
            GatewayUrl = $"http://127.0.0.1:{gatewayPort}/v1"
        };
    }

    private static string GetUnitName(string serviceName)
    {
        return $"{serviceName.ToLowerInvariant()}.service";
    }

    private static string GetUnitFilePath(string serviceName)
    {
        return Path.Combine("/etc/systemd/system", GetUnitName(serviceName));
    }
}
