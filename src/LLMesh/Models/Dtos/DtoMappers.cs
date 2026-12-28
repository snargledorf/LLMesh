namespace LLMesh.Models.Dtos;

public static class DtoMappers
{
    public static SidecarStatus ToDomain(SidecarPeersResponseDto dto)
    {
        var peers = new List<MeshPeer>(dto.Peers.Count);
        foreach (SidecarPeerDto peerDto in dto.Peers)
            peers.Add(ToDomain(peerDto));

        return new SidecarStatus
        {
            SelfState = string.IsNullOrWhiteSpace(dto.SelfState) ? "Starting" : dto.SelfState,
            AuthUrl = dto.AuthUrl ?? string.Empty,
            SelfHostname = dto.SelfHostname ?? string.Empty,
            SelfTailscaleIp = dto.SelfTailscaleIp ?? string.Empty,
            Peers = peers
        };
    }

    public static MeshPeer ToDomain(SidecarPeerDto dto)
    {
        return new MeshPeer
        {
            Hostname = dto.Hostname ?? string.Empty,
            DnsName = dto.DnsName ?? string.Empty,
            TailscaleIp = dto.TailscaleIp ?? string.Empty,
            IsOnline = dto.IsOnline,
            ConnectionType = string.IsNullOrWhiteSpace(dto.ConnectionType) ? "relay" : dto.ConnectionType,
            RelayRegion = dto.RelayRegion ?? string.Empty
        };
    }

    public static OpenAiModelsResponseDto ToOpenAiModelsResponse(IReadOnlyList<AggregatedModelEntry> entries)
    {
        var data = new List<OpenAiModelDto>(entries.Count);
        foreach (AggregatedModelEntry entry in entries)
        {
            data.Add(new OpenAiModelDto
            {
                Id = entry.ExposedId,
                Object = "model",
                Created = entry.Created,
                OwnedBy = entry.Hostname
            });
        }

        return new OpenAiModelsResponseDto
        {
            Object = "list",
            Data = data
        };
    }

    public static OpenAiModelsResponseDto ToOpenAiModelsResponse(NodeStatus localNode)
    {
        var data = new List<OpenAiModelDto>(localNode.LocalModels.Count);
        foreach (BackendModel model in localNode.LocalModels)
        {
            data.Add(new OpenAiModelDto
            {
                Id = model.Id,
                Object = "model",
                Created = model.Created,
                OwnedBy = localNode.Hostname
            });
        }

        return new OpenAiModelsResponseDto
        {
            Object = "list",
            Data = data
        };
    }

    public static InboundNodeStatusDto ToInboundStatusDto(NodeStatus localNode)
    {
        return new InboundNodeStatusDto
        {
            Hostname = localNode.Hostname,
            OnlineBackends = new List<string>(localNode.OnlineBackends),
            Models = new List<string>(localNode.ModelIds),
            UpdatedAt = localNode.LastUpdated
        };
    }

    public static MeshOverviewDto ToMeshOverviewDto(
        NodeStatus localNode,
        IReadOnlyList<NodeStatus> remoteNodes,
        IReadOnlyList<AggregatedModelEntry> models,
        string? gatewayUrl = null,
        int gatewayPort = 0)
    {
        var nodeSummaries = new List<MeshNodeSummaryDto>(1 + remoteNodes.Count)
        {
            ToNodeSummary(localNode)
        };

        foreach (NodeStatus remote in remoteNodes)
            nodeSummaries.Add(ToNodeSummary(remote));

        var modelSummaries = new List<MeshModelSummaryDto>(models.Count);
        foreach (AggregatedModelEntry entry in models)
        {
            modelSummaries.Add(new MeshModelSummaryDto
            {
                Id = entry.ExposedId,
                UpstreamModelId = entry.UpstreamModelId,
                OwnedBy = entry.Hostname,
                IsLocal = entry.IsLocal
            });
        }

        return new MeshOverviewDto
        {
            GatewayUrl = gatewayUrl ?? string.Empty,
            GatewayPort = gatewayPort,
            Nodes = nodeSummaries,
            Models = modelSummaries
        };
    }

    public static OpenAiErrorResponseDto CreateOpenAiError(string message, string type, string code)
    {
        return new OpenAiErrorResponseDto
        {
            Error = new OpenAiErrorDetailDto
            {
                Message = message,
                Type = type,
                Code = code
            }
        };
    }

    private static MeshNodeSummaryDto ToNodeSummary(NodeStatus node)
    {
        return new MeshNodeSummaryDto
        {
            Hostname = node.Hostname,
            IsLocal = node.IsLocal,
            IsOnline = node.IsOnline,
            ConnectionType = node.ConnectionType,
            RelayRegion = node.RelayRegion,
            OnlineBackends = new List<string>(node.OnlineBackends),
            Models = new List<string>(node.ModelIds)
        };
    }
}
