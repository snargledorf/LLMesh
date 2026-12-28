using LLMesh.Models;

namespace LLMesh.Discovery;

public sealed class ModelCatalog(string localHostname)
{
    private readonly Lock _sync = new Lock();
    private NodeStatus _localNode = new NodeStatus
    {
        Hostname = localHostname,
        IsLocal = true,
        IsOnline = true,
        ConnectionType = "local"
    };
    private List<NodeStatus> _remoteNodes = new List<NodeStatus>();

    public void UpdateLocalNode(NodeStatus localNode)
    {
        lock (_sync)
            _localNode = CloneNode(localNode);
    }

    public void UpdateRemoteNodes(IReadOnlyList<NodeStatus> remoteNodes)
    {
        lock (_sync)
        {
            var updated = new List<NodeStatus>(remoteNodes.Count);
            foreach (NodeStatus node in remoteNodes)
            {
                if (string.Equals(node.Hostname, _localNode.Hostname, StringComparison.OrdinalIgnoreCase))
                    continue;

                updated.Add(CloneNode(node));
            }

            _remoteNodes = updated
                .OrderBy(n => n.Hostname, StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n.TargetBaseUrl, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public NodeStatus GetLocalNode()
    {
        lock (_sync)
            return CloneNode(_localNode);
    }

    public IReadOnlyList<NodeStatus> GetRemoteNodes()
    {
        lock (_sync)
        {
            var copy = new List<NodeStatus>(_remoteNodes.Count);
            foreach (NodeStatus node in _remoteNodes)
                copy.Add(CloneNode(node));

            return copy;
        }
    }

    public IReadOnlyList<AggregatedModelEntry> GetAggregatedModels()
    {
        lock (_sync)
            return BuildAggregatedEntriesUnlocked();
    }

    public AggregatedModelEntry? ResolveModel(string requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
            return null;

        lock (_sync)
        {
            List<AggregatedModelEntry> entries = BuildAggregatedEntriesUnlocked();
            foreach (AggregatedModelEntry entry in entries)
            {
                if (string.Equals(entry.ExposedId, requestedModel, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }

            int atIndex = requestedModel.LastIndexOf('@');
            if (atIndex > 0 && atIndex < requestedModel.Length - 1)
            {
                string rawModelId = requestedModel[..atIndex];
                string targetHostname = requestedModel[(atIndex + 1)..];
                return ResolveSpecificNodeModelUnlocked(rawModelId, targetHostname);
            }

            return null;
        }
    }

    public BackendModel? ResolveLocalModel(string requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
            return null;

        lock (_sync)
        {
            string lookupId = requestedModel;
            string suffix = $"@{_localNode.Hostname}";
            if (lookupId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                lookupId = lookupId[..^suffix.Length];

            foreach (BackendModel model in _localNode.LocalModels)
            {
                if (string.Equals(model.Id, lookupId, StringComparison.OrdinalIgnoreCase))
                    return model;
            }

            return null;
        }
    }

    private List<AggregatedModelEntry> BuildAggregatedEntriesUnlocked()
    {
        var allProviders = new Dictionary<string, List<NodeModelSource>>(StringComparer.OrdinalIgnoreCase);

        foreach (BackendModel localModel in _localNode.LocalModels)
        {
            AddSource(allProviders, localModel.Id, new NodeModelSource
            {
                ModelId = localModel.Id,
                Name = localModel.Name,
                Description = localModel.Description,
                Hostname = _localNode.Hostname,
                IsLocal = true,
                BackendBaseUrl = localModel.BackendBaseUrl,
                BackendApiKey = localModel.ApiKey,
                Created = localModel.Created,
                ContextLength = localModel.ContextLength,
                MaxCompletionTokens = localModel.MaxCompletionTokens,
                Modality = localModel.Modality,
                InputModalities = localModel.InputModalities != null ? new List<string>(localModel.InputModalities) : null,
                OutputModalities = localModel.OutputModalities != null ? new List<string>(localModel.OutputModalities) : null
            });
        }

        foreach (NodeStatus remote in _remoteNodes)
        {
            if (!remote.IsOnline)
                continue;

            Dictionary<string, RemoteModelMetadata> remoteMetaById = BuildRemoteMetadataLookup(remote);

            foreach (string modelId in remote.ModelIds)
            {
                remoteMetaById.TryGetValue(modelId, out RemoteModelMetadata? meta);
                AddSource(allProviders, modelId, new NodeModelSource
                {
                    ModelId = modelId,
                    Name = meta?.Name,
                    Description = meta?.Description,
                    Hostname = remote.Hostname,
                    IsLocal = false,
                    RemoteNodeBaseUrl = remote.TargetBaseUrl,
                    Created = meta?.Created ?? 0,
                    ContextLength = meta?.ContextLength,
                    MaxCompletionTokens = meta?.MaxCompletionTokens,
                    Modality = meta?.Modality,
                    InputModalities = meta?.InputModalities != null ? new List<string>(meta.InputModalities) : null,
                    OutputModalities = meta?.OutputModalities != null ? new List<string>(meta.OutputModalities) : null
                });
            }
        }

        var entries = new List<AggregatedModelEntry>();
        List<string> orderedModelIds = allProviders.Keys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string modelId in orderedModelIds)
        {
            List<NodeModelSource> providers = allProviders[modelId]
                .OrderByDescending(p => p.IsLocal)
                .ThenBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase)
                .ToList();

            NodeModelSource defaultProvider = providers[0];
            entries.Add(CreateEntry(defaultProvider.ModelId, defaultProvider));

            if (providers.Count > 1)
            {
                foreach (NodeModelSource provider in providers)
                {
                    string namespacedId = $"{provider.ModelId}@{provider.Hostname}";
                    entries.Add(CreateEntry(namespacedId, provider));
                }
            }
        }

        return entries;
    }

    private AggregatedModelEntry? ResolveSpecificNodeModelUnlocked(string rawModelId, string targetHostname)
    {
        if (string.Equals(_localNode.Hostname, targetHostname, StringComparison.OrdinalIgnoreCase))
        {
            foreach (BackendModel model in _localNode.LocalModels)
            {
                if (string.Equals(model.Id, rawModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return new AggregatedModelEntry
                    {
                        ExposedId = $"{model.Id}@{_localNode.Hostname}",
                        UpstreamModelId = model.Id,
                        Name = model.Name,
                        Description = model.Description,
                        Hostname = _localNode.Hostname,
                        IsLocal = true,
                        BackendBaseUrl = model.BackendBaseUrl,
                        BackendApiKey = model.ApiKey,
                        Created = model.Created,
                        ContextLength = model.ContextLength,
                        MaxCompletionTokens = model.MaxCompletionTokens,
                        Modality = model.Modality,
                        InputModalities = model.InputModalities != null ? new List<string>(model.InputModalities) : null,
                        OutputModalities = model.OutputModalities != null ? new List<string>(model.OutputModalities) : null
                    };
                }
            }
        }

        foreach (NodeStatus remote in _remoteNodes)
        {
            if (!remote.IsOnline || !string.Equals(remote.Hostname, targetHostname, StringComparison.OrdinalIgnoreCase))
                continue;

            Dictionary<string, RemoteModelMetadata> remoteMetaById = BuildRemoteMetadataLookup(remote);

            foreach (string modelId in remote.ModelIds)
            {
                if (string.Equals(modelId, rawModelId, StringComparison.OrdinalIgnoreCase))
                {
                    remoteMetaById.TryGetValue(modelId, out RemoteModelMetadata? meta);
                    return new AggregatedModelEntry
                    {
                        ExposedId = $"{modelId}@{remote.Hostname}",
                        UpstreamModelId = modelId,
                        Name = meta?.Name,
                        Description = meta?.Description,
                        Hostname = remote.Hostname,
                        IsLocal = false,
                        RemoteNodeBaseUrl = remote.TargetBaseUrl,
                        Created = meta?.Created ?? 0,
                        ContextLength = meta?.ContextLength,
                        MaxCompletionTokens = meta?.MaxCompletionTokens,
                        Modality = meta?.Modality,
                        InputModalities = meta?.InputModalities != null ? new List<string>(meta.InputModalities) : null,
                        OutputModalities = meta?.OutputModalities != null ? new List<string>(meta.OutputModalities) : null
                    };
                }
            }
        }

        return null;
    }

    private static void AddSource(
        Dictionary<string, List<NodeModelSource>> map,
        string modelId,
        NodeModelSource source)
    {
        if (!map.TryGetValue(modelId, out List<NodeModelSource>? list))
        {
            list = new List<NodeModelSource>();
            map[modelId] = list;
        }

        bool duplicateSource = list.Any(p =>
            p.IsLocal == source.IsLocal &&
            string.Equals(p.Hostname, source.Hostname, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.RemoteNodeBaseUrl, source.RemoteNodeBaseUrl, StringComparison.OrdinalIgnoreCase));

        if (!duplicateSource)
            list.Add(source);
    }

    private static AggregatedModelEntry CreateEntry(string exposedId, NodeModelSource source)
    {
        return new AggregatedModelEntry
        {
            ExposedId = exposedId,
            UpstreamModelId = source.ModelId,
            Name = source.Name,
            Description = source.Description,
            Hostname = source.Hostname,
            IsLocal = source.IsLocal,
            BackendBaseUrl = source.BackendBaseUrl,
            BackendApiKey = source.BackendApiKey,
            RemoteNodeBaseUrl = source.RemoteNodeBaseUrl,
            Created = source.Created,
            ContextLength = source.ContextLength,
            MaxCompletionTokens = source.MaxCompletionTokens,
            Modality = source.Modality,
            InputModalities = source.InputModalities != null ? new List<string>(source.InputModalities) : null,
            OutputModalities = source.OutputModalities != null ? new List<string>(source.OutputModalities) : null
        };
    }

    private static Dictionary<string, RemoteModelMetadata> BuildRemoteMetadataLookup(NodeStatus remote)
    {
        var lookup = new Dictionary<string, RemoteModelMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (RemoteModelMetadata meta in remote.RemoteModels)
        {
            if (!string.IsNullOrWhiteSpace(meta.Id) && !lookup.ContainsKey(meta.Id))
                lookup[meta.Id] = meta;
        }

        return lookup;
    }

    private static NodeStatus CloneNode(NodeStatus node)
    {
        return new NodeStatus
        {
            Hostname = node.Hostname,
            IsLocal = node.IsLocal,
            IsOnline = node.IsOnline,
            ConnectionType = node.ConnectionType,
            RelayRegion = node.RelayRegion,
            TargetBaseUrl = node.TargetBaseUrl,
            OnlineBackends = new List<string>(node.OnlineBackends),
            LocalModels = node.LocalModels.Select(m => new BackendModel
            {
                Id = m.Id,
                Name = m.Name,
                Description = m.Description,
                BackendName = m.BackendName,
                BackendBaseUrl = m.BackendBaseUrl,
                ApiKey = m.ApiKey,
                Created = m.Created,
                ContextLength = m.ContextLength,
                MaxCompletionTokens = m.MaxCompletionTokens,
                Modality = m.Modality,
                InputModalities = m.InputModalities != null ? new List<string>(m.InputModalities) : null,
                OutputModalities = m.OutputModalities != null ? new List<string>(m.OutputModalities) : null
            }).ToList(),
            RemoteModels = node.RemoteModels.Select(m => new RemoteModelMetadata
            {
                Id = m.Id,
                Name = m.Name,
                Description = m.Description,
                Created = m.Created,
                ContextLength = m.ContextLength,
                MaxCompletionTokens = m.MaxCompletionTokens,
                Modality = m.Modality,
                InputModalities = m.InputModalities != null ? new List<string>(m.InputModalities) : null,
                OutputModalities = m.OutputModalities != null ? new List<string>(m.OutputModalities) : null
            }).ToList(),
            ModelIds = new List<string>(node.ModelIds),
            LastUpdated = node.LastUpdated
        };
    }

    private sealed class NodeModelSource
    {
        public string ModelId { get; set; } = string.Empty;
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string Hostname { get; set; } = string.Empty;
        public bool IsLocal { get; set; }
        public string BackendBaseUrl { get; set; } = string.Empty;
        public string? BackendApiKey { get; set; }
        public string RemoteNodeBaseUrl { get; set; } = string.Empty;
        public long Created { get; set; }
        public int? ContextLength { get; set; }
        public int? MaxCompletionTokens { get; set; }
        public string? Modality { get; set; }
        public List<string>? InputModalities { get; set; }
        public List<string>? OutputModalities { get; set; }
    }
}
