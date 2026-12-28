using LLMesh.Discovery;
using LLMesh.Models;

namespace LLMesh.Tests;

public sealed class ModelCatalogTests
{
    [Fact]
    public void GetAggregatedModels_SingleHostPerModel_ExposesDefaultWithoutAliases()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "local-pc",
            IsLocal = true,
            IsOnline = true,
            ConnectionType = "local",
            LocalModels = new List<BackendModel>
            {
                new BackendModel { Id = "qwen2.5-coder", BackendName = "LM Studio", BackendBaseUrl = "http://127.0.0.1:1234/v1" }
            },
            ModelIds = new List<string> { "qwen2.5-coder" }
        });

        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "gpu-rig",
                IsLocal = false,
                IsOnline = true,
                ConnectionType = "direct",
                TargetBaseUrl = "http://100.64.0.2:11436",
                ModelIds = new List<string> { "llama3.3-70b" }
            }
        });

        IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();

        Assert.Equal(2, models.Count);
        Assert.Equal("llama3.3-70b", models[0].ExposedId);
        Assert.Equal("gpu-rig", models[0].Hostname);
        Assert.False(models[0].IsLocal);

        Assert.Equal("qwen2.5-coder", models[1].ExposedId);
        Assert.Equal("local-pc", models[1].Hostname);
        Assert.True(models[1].IsLocal);
    }

    [Fact]
    public void GetAggregatedModels_LocalAndRemoteCollision_PrefersLocalAndAddsAliases()
    {
        var catalog = new ModelCatalog("workstation");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "workstation",
            IsLocal = true,
            IsOnline = true,
            LocalModels = new List<BackendModel>
            {
                new BackendModel { Id = "llama3", BackendName = "Ollama", BackendBaseUrl = "http://127.0.0.1:11434/v1" }
            },
            ModelIds = new List<string> { "llama3" }
        });

        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "gpu-box",
                IsLocal = false,
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.5:11436",
                ModelIds = new List<string> { "llama3" }
            }
        });

        IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();

        Assert.Equal(3, models.Count);
        Assert.Equal("llama3", models[0].ExposedId);
        Assert.Equal("workstation", models[0].Hostname);
        Assert.True(models[0].IsLocal);

        Assert.Equal("llama3@workstation", models[1].ExposedId);
        Assert.Equal("llama3", models[1].UpstreamModelId);
        Assert.True(models[1].IsLocal);

        Assert.Equal("llama3@gpu-box", models[2].ExposedId);
        Assert.Equal("llama3", models[2].UpstreamModelId);
        Assert.False(models[2].IsLocal);
    }

    [Fact]
    public void GetAggregatedModels_TwoRemoteCollision_UsesAlphabeticalDefaultAndAliases()
    {
        var catalog = new ModelCatalog("laptop");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "zeta-gpu",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.9:11436",
                ModelIds = new List<string> { "deepseek-r1" }
            },
            new NodeStatus
            {
                Hostname = "alpha-gpu",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.3:11436",
                ModelIds = new List<string> { "deepseek-r1" }
            }
        });

        IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();

        Assert.Equal(3, models.Count);
        Assert.Equal("deepseek-r1", models[0].ExposedId);
        Assert.Equal("alpha-gpu", models[0].Hostname);
        Assert.Equal("deepseek-r1@alpha-gpu", models[1].ExposedId);
        Assert.Equal("deepseek-r1@zeta-gpu", models[2].ExposedId);
    }

    [Fact]
    public void ResolveModel_HandlesDefaultNamespacedNonCollidingAndUnknown()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "gpu-rig",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.4:11436",
                ModelIds = new List<string> { "mistral-small" }
            }
        });

        AggregatedModelEntry? directMatch = catalog.ResolveModel("mistral-small");
        AggregatedModelEntry? namespacedMatch = catalog.ResolveModel("mistral-small@gpu-rig");
        AggregatedModelEntry? missingMatch = catalog.ResolveModel("does-not-exist");

        Assert.NotNull(directMatch);
        Assert.Equal("gpu-rig", directMatch.Hostname);

        Assert.NotNull(namespacedMatch);
        Assert.Equal("mistral-small", namespacedMatch.UpstreamModelId);
        Assert.Equal("gpu-rig", namespacedMatch.Hostname);

        Assert.Null(missingMatch);
    }

    [Fact]
    public void ResolveLocalModel_IgnoresRemoteModels()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "local-pc",
            IsLocal = true,
            IsOnline = true,
            LocalModels = new List<BackendModel>
            {
                new BackendModel { Id = "local-model", BackendBaseUrl = "http://127.0.0.1:1234/v1" }
            },
            ModelIds = new List<string> { "local-model" }
        });
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "remote-pc",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.8:11436",
                ModelIds = new List<string> { "remote-only" }
            }
        });

        Assert.NotNull(catalog.ResolveLocalModel("local-model"));
        Assert.NotNull(catalog.ResolveLocalModel("local-model@local-pc"));
        Assert.Null(catalog.ResolveLocalModel("remote-only"));
    }

    [Fact]
    public void UpdateRemoteNodes_RemovesModelsWhenPeerGoesOffline()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "gpu-rig",
                IsOnline = true,
                TargetBaseUrl = "http://100.64.0.2:11436",
                ModelIds = new List<string> { "phi-4" }
            }
        });

        Assert.Single(catalog.GetAggregatedModels());

        catalog.UpdateRemoteNodes(Array.Empty<NodeStatus>());

        Assert.Empty(catalog.GetAggregatedModels());
        Assert.Null(catalog.ResolveModel("phi-4"));
    }
}
