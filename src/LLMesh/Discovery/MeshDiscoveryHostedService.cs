using LLMesh.Config;
using LLMesh.Models;
using LLMesh.Sidecar;

namespace LLMesh.Discovery;

public sealed class MeshDiscoveryHostedService(
    LLMeshConfig config,
    ModelCatalog catalog,
    LocalBackendPoller localBackendPoller,
    ISidecarClient sidecarClient,
    PeerDiscoveryClient peerDiscoveryClient,
    ILogger<MeshDiscoveryHostedService> logger) : BackgroundService
{
    private int _lastRemotePeerCount = -1;
    private int _lastTailnetPeerCount = -1;
    public async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            (List<string> onlineBackends, List<BackendModel> localModels) =
                await localBackendPoller.PollAsync(config.Backends, cancellationToken);

            var localStatus = new NodeStatus
            {
                Hostname = config.Hostname,
                IsLocal = true,
                IsOnline = true,
                ConnectionType = "local",
                OnlineBackends = onlineBackends,
                LocalModels = localModels,
                ModelIds = localModels.Select(m => m.Id).ToList(),
                LastUpdated = DateTimeOffset.UtcNow
            };
            catalog.UpdateLocalNode(localStatus);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error while polling local backends.");
        }

        try
        {
            SidecarStatus sidecarStatus = await sidecarClient.GetStatusAsync(cancellationToken);
            if (!string.Equals(sidecarStatus.SelfState, "Running", StringComparison.OrdinalIgnoreCase))
            {
                catalog.UpdateRemoteNodes(Array.Empty<NodeStatus>());
                return;
            }

            List<NodeStatus> remoteNodes =
                await peerDiscoveryClient.PollPeersAsync(sidecarStatus.Peers, cancellationToken);
            catalog.UpdateRemoteNodes(remoteNodes);

            int tailnetOnlineCount = sidecarStatus.Peers.Count(p => p.IsOnline);
            if (remoteNodes.Count != _lastRemotePeerCount || tailnetOnlineCount != _lastTailnetPeerCount)
            {
                _lastRemotePeerCount = remoteNodes.Count;
                _lastTailnetPeerCount = tailnetOnlineCount;
                logger.LogInformation(
                    "Mesh discovery: {RemoteCount} LLMesh peer(s) online (out of {TailnetCount} online tailnet peer(s)).",
                    remoteNodes.Count,
                    tailnetOnlineCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error while discovering remote mesh peers.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RefreshOnceAsync(stoppingToken);

        int intervalSeconds = Math.Max(5, config.PollIntervalSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RefreshOnceAsync(stoppingToken);
    }
}
