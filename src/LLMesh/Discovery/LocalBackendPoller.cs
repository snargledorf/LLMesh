using LLMesh.Config;
using LLMesh.Discovery.Backends;
using LLMesh.Models;

namespace LLMesh.Discovery;

public sealed class LocalBackendPoller(
    IEnumerable<ILocalBackend> backendProviders,
    ILogger<LocalBackendPoller> logger)
{
    private readonly List<ILocalBackend> _backendProviders = backendProviders
        .OrderBy(p => p.Priority)
        .ToList();

    public LocalBackendPoller(HttpClient httpClient, ILoggerFactory loggerFactory)
        : this(
            LocalBackendRegistry.CreateDefaultBackends(httpClient, loggerFactory),
            loggerFactory.CreateLogger<LocalBackendPoller>())
    {
    }

    public LocalBackendPoller(HttpClient httpClient, ILogger<LocalBackendPoller> logger)
        : this(
            LocalBackendRegistry.CreateDefaultBackends(httpClient, logger),
            logger)
    {
    }

    public async Task<(List<string> OnlineBackends, List<BackendModel> Models)> PollAsync(
        IReadOnlyList<BackendConfig> backends,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task<BackendPollResult>>(backends.Count);
        foreach (BackendConfig backend in backends)
        {
            if (!backend.Enabled)
                continue;

            if (string.IsNullOrWhiteSpace(backend.BaseUrl) && string.IsNullOrWhiteSpace(backend.Type))
                continue;

            tasks.Add(PollSingleBackendAsync(backend, cancellationToken));
        }

        BackendPollResult[] results = await Task.WhenAll(tasks);

        var onlineBackends = new List<string>();
        var models = new List<BackendModel>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (BackendPollResult result in results)
        {
            if (!result.Online)
                continue;

            onlineBackends.Add(result.Name);
            foreach (BackendModel model in result.Models)
            {
                if (seenIds.Add(model.Id))
                    models.Add(model);
            }
        }

        return (onlineBackends, models);
    }

    private ILocalBackend? ResolveProvider(BackendConfig backend)
    {
        if (!string.IsNullOrWhiteSpace(backend.Type))
        {
            string requestedType = backend.Type.Trim();
            foreach (ILocalBackend provider in _backendProviders)
            {
                if (string.Equals(provider.Key, requestedType, StringComparison.OrdinalIgnoreCase))
                    return provider;
            }
        }

        foreach (ILocalBackend provider in _backendProviders)
        {
            if (provider.CanHandle(backend))
                return provider;
        }

        return null;
    }

    private async Task<BackendPollResult> PollSingleBackendAsync(
        BackendConfig backend,
        CancellationToken cancellationToken)
    {
        ILocalBackend? provider = ResolveProvider(backend);
        if (provider == null)
        {
            logger.LogDebug(
                "No backend provider registered for {Name} (type: {Type}).",
                backend.Name,
                backend.Type ?? "auto");
            return BackendPollResult.Offline(backend.Name);
        }

        try
        {
            return await provider.PollAsync(backend, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Backend provider {ProviderKey} failed while polling {Name}.",
                provider.Key,
                backend.Name);
            return BackendPollResult.Offline(backend.Name);
        }
    }
}
