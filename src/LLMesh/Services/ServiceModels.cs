namespace LLMesh.Services;

public enum ServiceScope
{
    User,
    System
}

public sealed class ServiceOptions
{
    public string ServiceName { get; set; } = "LLMesh";
    public ServiceScope Scope { get; set; } = ServiceScope.User;
    public string ExecutablePath { get; set; } = string.Empty;
    public string? HostArgumentsPrefix { get; set; }
    public string ConfigPath { get; set; } = string.Empty;
    public string StateDir { get; set; } = string.Empty;
    public string LogFilePath { get; set; } = string.Empty;
    public string? Hostname { get; set; }
    public int? GatewayPort { get; set; }
    public string? MeshTag { get; set; }
}

public sealed class ProcessResult(int exitCode, string standardOutput, string standardError)
{
    public int ExitCode { get; } = exitCode;
    public string StandardOutput { get; } = standardOutput;
    public string StandardError { get; } = standardError;
}

public sealed class ServiceOperationResult(bool succeeded, string message)
{
    public bool Succeeded { get; } = succeeded;
    public string Message { get; } = message;
}

public sealed class ServiceRuntimeStatus
{
    public bool IsInstalled { get; set; }
    public bool IsRunning { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public ServiceScope Scope { get; set; }
    public string StateDescription { get; set; } = string.Empty;
    public string BackendName { get; set; } = string.Empty;
    public string? Details { get; set; }
}
