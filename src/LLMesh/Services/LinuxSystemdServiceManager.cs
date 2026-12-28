namespace LLMesh.Services;

public sealed class LinuxSystemdServiceManager(IProcessRunner processRunner) : IServiceManager
{
    public async Task<ServiceOperationResult> InstallAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken)
    {
        string unitPath = GetUnitFilePath(options.ServiceName, options.Scope);
        string? directory = Path.GetDirectoryName(unitPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string unitContent = ServiceCommandLineBuilder.BuildSystemdUnitFile(options);
        await File.WriteAllTextAsync(unitPath, unitContent, cancellationToken);

        string unitName = GetUnitName(options.ServiceName);
        await RunSystemctlAsync(options.Scope, new[] { "daemon-reload" }, cancellationToken);

        string[] enableArgs = startImmediately
            ? new[] { "enable", "--now", unitName }
            : new[] { "enable", unitName };

        ProcessResult enableResult = await RunSystemctlAsync(options.Scope, enableArgs, cancellationToken);
        if (enableResult.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to enable systemd unit '{unitName}': {enableResult.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Installed systemd unit '{unitName}' ({options.Scope}).");
    }

    public async Task<ServiceOperationResult> UninstallAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        string unitName = GetUnitName(serviceName);
        await RunSystemctlAsync(scope, new[] { "disable", "--now", unitName }, cancellationToken);

        string unitPath = GetUnitFilePath(serviceName, scope);
        if (File.Exists(unitPath))
            File.Delete(unitPath);

        await RunSystemctlAsync(scope, new[] { "daemon-reload" }, cancellationToken);
        return new ServiceOperationResult(true, $"Uninstalled systemd unit '{unitName}' ({scope}).");
    }

    public async Task<ServiceOperationResult> StartAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        string unitName = GetUnitName(serviceName);
        ProcessResult result = await RunSystemctlAsync(scope, new[] { "start", unitName }, cancellationToken);
        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to start systemd unit '{unitName}': {result.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Started systemd unit '{unitName}'.");
    }

    public async Task<ServiceOperationResult> StopAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        string unitName = GetUnitName(serviceName);
        ProcessResult result = await RunSystemctlAsync(scope, new[] { "stop", unitName }, cancellationToken);
        if (result.ExitCode != 0)
            return new ServiceOperationResult(false, $"Failed to stop systemd unit '{unitName}': {result.StandardError.Trim()}");

        return new ServiceOperationResult(true, $"Stopped systemd unit '{unitName}'.");
    }

    public async Task<ServiceRuntimeStatus> GetStatusAsync(
        string serviceName,
        ServiceScope scope,
        CancellationToken cancellationToken)
    {
        string unitPath = GetUnitFilePath(serviceName, scope);
        string unitName = GetUnitName(serviceName);
        bool exists = File.Exists(unitPath);

        if (!exists)
        {
            return new ServiceRuntimeStatus
            {
                IsInstalled = false,
                IsRunning = false,
                ServiceName = serviceName,
                Scope = scope,
                BackendName = scope == ServiceScope.System ? "systemd (system)" : "systemd (user)",
                StateDescription = "Not installed"
            };
        }

        ProcessResult activeResult = await RunSystemctlAsync(scope, new[] { "is-active", unitName }, cancellationToken);
        string state = activeResult.StandardOutput.Trim();
        bool isRunning = string.Equals(state, "active", StringComparison.OrdinalIgnoreCase);

        return new ServiceRuntimeStatus
        {
            IsInstalled = true,
            IsRunning = isRunning,
            ServiceName = serviceName,
            Scope = scope,
            BackendName = scope == ServiceScope.System ? "systemd (system)" : "systemd (user)",
            StateDescription = string.IsNullOrWhiteSpace(state) ? "installed" : state
        };
    }

    private Task<ProcessResult> RunSystemctlAsync(
        ServiceScope scope,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        var fullArgs = new List<string>();
        if (scope == ServiceScope.User)
            fullArgs.Add("--user");

        fullArgs.AddRange(args);
        return processRunner.RunAsync("systemctl", fullArgs, cancellationToken);
    }

    private static string GetUnitName(string serviceName)
    {
        return $"{serviceName.ToLowerInvariant()}.service";
    }

    private static string GetUnitFilePath(string serviceName, ServiceScope scope)
    {
        string unitName = GetUnitName(serviceName);
        if (scope == ServiceScope.System)
            return Path.Combine("/etc/systemd/system", unitName);

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "systemd", "user", unitName);
    }
}
