using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LLMesh.Models;
using LLMesh.Models.Dtos;

namespace LLMesh.Discovery;

public sealed class PeerDiscoveryClient(
    HttpClient proxiedHttpClient,
    int meshPort,
    ILogger<PeerDiscoveryClient> logger)
{
    public async Task<List<NodeStatus>> PollPeersAsync(
        IReadOnlyList<MeshPeer> peers,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task<NodeStatus?>>(peers.Count);
        foreach (MeshPeer peer in peers)
        {
            if (!peer.IsOnline)
                continue;

            tasks.Add(ProbePeerAsync(peer, cancellationToken));
        }

        NodeStatus?[] results = await Task.WhenAll(tasks);

        var discovered = new List<NodeStatus>();
        foreach (NodeStatus? node in results)
        {
            if (node != null)
                discovered.Add(node);
        }

        return discovered;
    }

    private async Task<NodeStatus?> ProbePeerAsync(MeshPeer peer, CancellationToken cancellationToken)
    {
        string targetHost = !string.IsNullOrWhiteSpace(peer.TailscaleIp)
            ? peer.TailscaleIp
            : peer.DnsName;

        if (string.IsNullOrWhiteSpace(targetHost))
            return null;

        string formattedHost = FormatUriHost(targetHost);
        string targetBaseUrl = $"http://{formattedHost}:{meshPort}";
        string statusUrl = $"{targetBaseUrl}/_llmesh/status";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using HttpResponseMessage response = await proxiedHttpClient.GetAsync(statusUrl, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Peer {Host} ({Url}) returned HTTP {StatusCode} on /_llmesh/status", peer.Hostname, statusUrl, (int)response.StatusCode);
                return null;
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            InboundNodeStatusDto? dto = await JsonSerializer.DeserializeAsync<InboundNodeStatusDto>(
                stream,
                cancellationToken: timeoutCts.Token);

            if (dto == null)
                return null;

            // Always derive identity from Tailscale-authenticated peer metadata rather than untrusted payload fields.
            string authoritativeHostname = GetAuthoritativeHostname(peer);

            var remoteModels = new List<RemoteModelMetadata>();
            var modelIds = new List<string>(dto.Models);
            var seenIds = new HashSet<string>(dto.Models, StringComparer.OrdinalIgnoreCase);

            foreach (NodeModelMetadataDto detail in dto.ModelDetails)
            {
                if (string.IsNullOrWhiteSpace(detail.Id))
                    continue;

                remoteModels.Add(new RemoteModelMetadata
                {
                    Id = detail.Id,
                    Name = detail.Name,
                    Description = detail.Description,
                    Created = detail.Created,
                    ContextLength = detail.ContextLength,
                    MaxCompletionTokens = detail.MaxCompletionTokens,
                    Modality = detail.Modality,
                    InputModalities = detail.InputModalities != null ? new List<string>(detail.InputModalities) : null,
                    OutputModalities = detail.OutputModalities != null ? new List<string>(detail.OutputModalities) : null
                });

                if (seenIds.Add(detail.Id))
                    modelIds.Add(detail.Id);
            }

            return new NodeStatus
            {
                Hostname = authoritativeHostname,
                IsLocal = false,
                IsOnline = true,
                ConnectionType = peer.ConnectionType,
                RelayRegion = peer.RelayRegion,
                TargetBaseUrl = targetBaseUrl,
                OnlineBackends = new List<string>(dto.OnlineBackends),
                RemoteModels = remoteModels,
                ModelIds = modelIds,
                LastUpdated = dto.UpdatedAt == default ? DateTimeOffset.UtcNow : dto.UpdatedAt
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Peer {Host} ({Url}) is not reachable as an LLMesh node.", peer.Hostname, statusUrl);
            return null;
        }
    }

    private static string GetAuthoritativeHostname(MeshPeer peer)
    {
        if (!string.IsNullOrWhiteSpace(peer.DnsName))
        {
            string trimmed = peer.DnsName.Trim().TrimEnd('.');
            int dotIndex = trimmed.IndexOf('.');
            string label = dotIndex > 0 ? trimmed[..dotIndex] : trimmed;
            if (!string.IsNullOrWhiteSpace(label))
                return label;
        }

        if (!string.IsNullOrWhiteSpace(peer.Hostname))
            return peer.Hostname.Trim();

        return peer.TailscaleIp;
    }

    private static string FormatUriHost(string host)
    {
        string trimmed = host.Trim();
        if (IPAddress.TryParse(trimmed, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return $"[{ip}]";

        return trimmed;
    }
}
