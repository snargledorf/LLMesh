using LLMesh.Config;

namespace LLMesh.Discovery.Backends;

public interface ILocalBackend
{
    string Key { get; }
    int Priority { get; }

    bool CanHandle(BackendConfig backend);
    Task<BackendPollResult> PollAsync(BackendConfig backend, CancellationToken cancellationToken);
}
