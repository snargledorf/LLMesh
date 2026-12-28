namespace LLMesh.Services;

public interface IServiceManager
{
    Task<ServiceOperationResult> InstallAsync(
        ServiceOptions options,
        bool startImmediately,
        CancellationToken cancellationToken);

    Task<ServiceOperationResult> UninstallAsync(
        string serviceName,
        CancellationToken cancellationToken);

    Task<ServiceOperationResult> StartAsync(
        string serviceName,
        CancellationToken cancellationToken);

    Task<ServiceOperationResult> StopAsync(
        string serviceName,
        CancellationToken cancellationToken);

    Task<ServiceRuntimeStatus> GetStatusAsync(
        string serviceName,
        CancellationToken cancellationToken);
}
