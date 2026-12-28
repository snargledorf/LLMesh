using LLMesh.Models;

namespace LLMesh.Sidecar;

public interface ISidecarClient
{
    Task<SidecarStatus> GetStatusAsync(CancellationToken cancellationToken);
    Task LogoutAsync(CancellationToken cancellationToken);
}
