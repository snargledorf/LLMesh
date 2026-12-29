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
            bool isNamespaced = !string.Equals(entry.ExposedId, entry.UpstreamModelId, StringComparison.OrdinalIgnoreCase);
            string displayName = !string.IsNullOrWhiteSpace(entry.Name)
                ? (isNamespaced ? $"{entry.Name} ({entry.Hostname})" : entry.Name)
                : entry.ExposedId;
            string description = !string.IsNullOrWhiteSpace(entry.Description)
                ? entry.Description
                : $"Hosted on {entry.Hostname}";

            data.Add(new OpenAiModelDto
            {
                Id = entry.ExposedId,
                Name = displayName,
                Object = "model",
                Created = entry.Created,
                OwnedBy = entry.Hostname,
                Description = description,
                ContextLength = entry.ContextLength,
                Architecture = BuildArchitectureDto(entry.InputModalities, entry.OutputModalities, entry.Modality),
                Pricing = new ModelPricingDto(),
                TopProvider = new ModelTopProviderDto
                {
                    ContextLength = entry.ContextLength,
                    MaxCompletionTokens = entry.MaxCompletionTokens,
                    IsModerated = false
                },
                PerRequestLimits = null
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
            string displayName = !string.IsNullOrWhiteSpace(model.Name) ? model.Name : model.Id;
            string description = !string.IsNullOrWhiteSpace(model.Description)
                ? model.Description
                : $"Hosted on {localNode.Hostname}";

            data.Add(new OpenAiModelDto
            {
                Id = model.Id,
                Name = displayName,
                Object = "model",
                Created = model.Created,
                OwnedBy = localNode.Hostname,
                Description = description,
                ContextLength = model.ContextLength,
                Architecture = BuildArchitectureDto(model.InputModalities, model.OutputModalities, model.Modality),
                Pricing = new ModelPricingDto(),
                TopProvider = new ModelTopProviderDto
                {
                    ContextLength = model.ContextLength,
                    MaxCompletionTokens = model.MaxCompletionTokens,
                    IsModerated = false
                },
                PerRequestLimits = null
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
        var details = new List<NodeModelMetadataDto>(localNode.LocalModels.Count);
        foreach (BackendModel model in localNode.LocalModels)
        {
            details.Add(new NodeModelMetadataDto
            {
                Id = model.Id,
                Name = model.Name,
                Description = model.Description,
                Created = model.Created,
                ContextLength = model.ContextLength,
                MaxCompletionTokens = model.MaxCompletionTokens,
                Modality = model.Modality,
                InputModalities = model.InputModalities != null ? new List<string>(model.InputModalities) : null,
                OutputModalities = model.OutputModalities != null ? new List<string>(model.OutputModalities) : null
            });
        }

        return new InboundNodeStatusDto
        {
            Hostname = localNode.Hostname,
            OnlineBackends = new List<string>(localNode.OnlineBackends),
            Models = new List<string>(localNode.ModelIds),
            ModelDetails = details,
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
                IsLocal = entry.IsLocal,
                ContextLength = entry.ContextLength,
                MaxCompletionTokens = entry.MaxCompletionTokens,
                Modality = FormatModality(entry.InputModalities, entry.OutputModalities, entry.Modality),
                InputModalities = entry.InputModalities != null ? new List<string>(entry.InputModalities) : null,
                OutputModalities = entry.OutputModalities != null ? new List<string>(entry.OutputModalities) : null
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

    private static ModelArchitectureDto BuildArchitectureDto(
        List<string>? inputModalities,
        List<string>? outputModalities,
        string? modality)
    {
        List<string> inputs = inputModalities is { Count: > 0 }
            ? new List<string>(inputModalities)
            : new List<string> { "text" };
        List<string> outputs = outputModalities is { Count: > 0 }
            ? new List<string>(outputModalities)
            : new List<string> { "text" };
        string resolvedModality = !string.IsNullOrWhiteSpace(modality)
            ? modality
            : $"{string.Join('+', inputs)}->{string.Join('+', outputs)}";

        return new ModelArchitectureDto
        {
            Modality = resolvedModality,
            InputModalities = inputs,
            OutputModalities = outputs
        };
    }

    private static string? FormatModality(
        List<string>? inputModalities,
        List<string>? outputModalities,
        string? modality)
    {
        if (!string.IsNullOrWhiteSpace(modality))
            return modality;

        if (inputModalities is not { Count: > 0 } && outputModalities is not { Count: > 0 })
            return null;

        List<string> inputs = inputModalities is { Count: > 0 }
            ? inputModalities
            : new List<string> { "text" };
        List<string> outputs = outputModalities is { Count: > 0 }
            ? outputModalities
            : new List<string> { "text" };

        return $"{string.Join('+', inputs)}->{string.Join('+', outputs)}";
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
