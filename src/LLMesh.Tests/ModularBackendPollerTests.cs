using System.Text.Json;
using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Discovery.Backends;
using LLMesh.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMesh.Tests;

public sealed class ModularBackendPollerTests
{
    [Fact]
    public async Task LocalBackendPoller_RoutesToCustomILocalBackendWithoutModifyingPoller()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "shared-model", context_length = 32768 },
                    new { id = "openai-only", context_length = 16384 }
                }
            }));
        });
        await mockServer.StartAsync();

        var customBackend = new StubLocalBackend(
            key: "custom-plugin",
            priority: 10,
            canHandle: b => string.Equals(b.Type, "custom-plugin", StringComparison.OrdinalIgnoreCase),
            poll: (backend, _) => Task.FromResult(BackendPollResult.Success(backend.Name, new List<BackendModel>
            {
                new BackendModel
                {
                    Id = "shared-model",
                    BackendName = backend.Name,
                    ContextLength = 65536
                },
                new BackendModel
                {
                    Id = "plugin-only",
                    BackendName = backend.Name,
                    ContextLength = 131072
                }
            })));

        using var httpClient = new HttpClient();
        IReadOnlyList<ILocalBackend> providers = LocalBackendRegistry.CreateDefaultBackends(
            httpClient,
            NullLoggerFactory.Instance,
            additionalBackends: new[] { customBackend });
        var poller = new LocalBackendPoller(providers, NullLogger<LocalBackendPoller>.Instance);

        var configs = new List<BackendConfig>
        {
            new BackendConfig { Name = "CustomPlugin", Type = "custom-plugin", Enabled = true },
            new BackendConfig { Name = "OpenAI", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        };

        (List<string> online, List<BackendModel> models) = await poller.PollAsync(configs, CancellationToken.None);

        Assert.Equal(2, online.Count);
        Assert.Contains("CustomPlugin", online);
        Assert.Contains("OpenAI", online);
        Assert.Equal(3, models.Count);
        Assert.Equal(65536, models.Single(m => m.Id == "shared-model").ContextLength);
        Assert.Equal("CustomPlugin", models.Single(m => m.Id == "shared-model").BackendName);
        Assert.Equal(131072, models.Single(m => m.Id == "plugin-only").ContextLength);
        Assert.Equal(16384, models.Single(m => m.Id == "openai-only").ContextLength);
    }

    [Fact]
    public async Task OpenAiCompatibleBackend_RunsCustomIBackendMetadataEnricher()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/custom/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "custom-model" }
                }
            }));
        });
        await mockServer.StartAsync();

        string? observedBaseUrl = null;
        string? observedNativeRootUrl = null;
        var enricher = new StubMetadataEnricher(
            key: "acme-enricher",
            priority: 50,
            matchesType: t => string.Equals(t, "acme-enricher", StringComparison.OrdinalIgnoreCase),
            canEnrich: ctx => ctx.MatchesType("acme-enricher"),
            enrich: (ctx, _) =>
            {
                observedBaseUrl = ctx.BaseUrl;
                observedNativeRootUrl = ctx.NativeRootUrl;
                foreach (DiscoveredModelEntry entry in ctx.Models)
                {
                    entry.Model.ContextLength = 98304;
                    ModalityParser.Apply(entry.Model, ModalityParser.Build(new List<string> { "text", "image" }, new List<string> { "text" }));
                    entry.HasModality = true;
                }

                return Task.CompletedTask;
            });

        using var httpClient = new HttpClient();
        IReadOnlyList<ILocalBackend> providers = LocalBackendRegistry.CreateDefaultBackends(
            httpClient,
            NullLoggerFactory.Instance,
            additionalEnrichers: new[] { enricher });
        var poller = new LocalBackendPoller(providers, NullLogger<LocalBackendPoller>.Instance);

        string baseUrl = $"{GetServerUrl(mockServer)}/custom";
        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Acme", Type = "acme-enricher", BaseUrl = baseUrl, Enabled = true }
        }, CancellationToken.None);

        BackendModel model = Assert.Single(models);
        Assert.Equal(baseUrl, observedBaseUrl);
        Assert.Null(observedNativeRootUrl);
        Assert.Equal(98304, model.ContextLength);
        Assert.Equal("text+image->text", model.Modality);
    }

    [Fact]
    public async Task LocalBackendPoller_ExplicitTypeSkipsUnrelatedNativeProbes()
    {
        bool lmStudioHit = false;
        bool llamaCppHit = false;
        bool ollamaPsHit = false;
        bool ollamaShowHit = false;

        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "llama3:latest" }
                }
            }));

            app.MapGet("/api/v1/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/v0/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/props", () =>
            {
                llamaCppHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/ps", () =>
            {
                ollamaPsHit = true;
                return Results.Json(new { models = Array.Empty<object>() });
            });
            app.MapPost("/api/show", () =>
            {
                ollamaShowHit = true;
                return Results.Json(new
                {
                    capabilities = new[] { "completion" },
                    model_info = new Dictionary<string, object>
                    {
                        ["llama.context_length"] = 65536
                    }
                });
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "My Local Server",
                Type = "ollama",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        Assert.False(lmStudioHit);
        Assert.False(llamaCppHit);
        Assert.True(ollamaPsHit);
        Assert.True(ollamaShowHit);

        BackendModel model = Assert.Single(models);
        Assert.Equal(65536, model.ContextLength);
        Assert.Equal("text->text", model.Modality);
    }

    [Fact]
    public async Task LocalBackendPoller_UnknownExplicitTypeReturnsOfflineWithoutHttpProbes()
    {
        bool httpCalled = false;
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () =>
            {
                httpCalled = true;
                return Results.Json(new { data = Array.Empty<object>() });
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (List<string> online, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "MissingPlugin",
                Type = "unknown-plugin",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        Assert.False(httpCalled);
        Assert.Empty(online);
        Assert.Empty(models);
    }

    [Fact]
    public async Task LocalBackendPoller_IsolatesThrowingProviderAndPropagatesCancellation()
    {
        var throwingBackend = new StubLocalBackend(
            key: "broken",
            priority: 1,
            canHandle: b => string.Equals(b.Type, "broken", StringComparison.OrdinalIgnoreCase),
            poll: (_, _) => throw new InvalidOperationException("Boom"));

        var healthyBackend = new StubLocalBackend(
            key: "healthy",
            priority: 2,
            canHandle: b => string.Equals(b.Type, "healthy", StringComparison.OrdinalIgnoreCase),
            poll: (b, _) => Task.FromResult(BackendPollResult.Success(b.Name, new List<BackendModel>
            {
                new BackendModel { Id = "ok-model", BackendName = b.Name }
            })));

        var poller = new LocalBackendPoller(
            new ILocalBackend[] { throwingBackend, healthyBackend },
            NullLogger<LocalBackendPoller>.Instance);

        (List<string> online, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Broken", Type = "broken", Enabled = true },
            new BackendConfig { Name = "Healthy", Type = "healthy", Enabled = true }
        }, CancellationToken.None);

        Assert.Equal(new[] { "Healthy" }, online);
        Assert.Equal("ok-model", Assert.Single(models).Id);

        var cancellingBackend = new StubLocalBackend(
            key: "cancelling",
            priority: 1,
            canHandle: b => string.Equals(b.Type, "cancelling", StringComparison.OrdinalIgnoreCase),
            poll: (_, ct) => throw new OperationCanceledException(ct));

        var cancelPoller = new LocalBackendPoller(
            new ILocalBackend[] { cancellingBackend },
            NullLogger<LocalBackendPoller>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelPoller.PollAsync(new List<BackendConfig>
            {
                new BackendConfig { Name = "Cancelling", Type = "cancelling", Enabled = true }
            }, cts.Token));
    }

    [Fact]
    public void ConfigStore_BackendType_OmitsNullAndRoundTripsExplicitValue()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmesh-backend-type-{Guid.NewGuid():N}");
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            var config = new LLMeshConfig
            {
                Backends = new List<BackendConfig>
                {
                    new BackendConfig { Name = "Auto", BaseUrl = "http://127.0.0.1:1234/v1", Enabled = true },
                    new BackendConfig { Name = "Ollama", Type = "ollama", BaseUrl = "http://127.0.0.1:11434/v1", Enabled = true }
                }
            };

            ConfigStore.Save(config, configPath);
            string rawJson = File.ReadAllText(configPath);
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement backends = doc.RootElement.GetProperty("backends");

            Assert.False(backends[0].TryGetProperty("type", out _));
            Assert.Equal("ollama", backends[1].GetProperty("type").GetString());

            LLMeshConfig reloaded = ConfigStore.Load(configPath);
            Assert.Null(reloaded.Backends[0].Type);
            Assert.Equal("ollama", reloaded.Backends[1].Type);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalBackendPoller_ExtractsStrataModelsMetadataWithoutExtraProbes()
    {
        bool propsHit = false;
        bool lmStudioHit = false;
        bool ollamaHit = false;

        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "strata",
                        @object = "model",
                        created = 1735400000L,
                        owned_by = "strata",
                        status = new { value = "loaded" },
                        max_model_len = 131072,
                        context_length = 131072,
                        max_context_length = 131072,
                        limit = new { context = 131072, output = 32768 },
                        meta = new
                        {
                            n_ctx = 131072,
                            llamaswap = new { max_output_tokens = 32768 }
                        },
                        architecture = new
                        {
                            input_modalities = new[] { "text", "image" },
                            output_modalities = new[] { "text" }
                        },
                        aliases = new[] { "qwen3-coder" }
                    },
                    new
                    {
                        id = "qwen3-coder",
                        @object = "model",
                        created = 1735400000L,
                        owned_by = "strata",
                        alias_of = "strata",
                        context_length = 131072,
                        limit = new { context = 131072, output = 32768 },
                        meta = new
                        {
                            n_ctx = 131072,
                            llamaswap = new { max_output_tokens = 32768 }
                        },
                        architecture = new
                        {
                            input_modalities = new[] { "text", "image" },
                            output_modalities = new[] { "text" }
                        }
                    }
                }
            }));

            app.MapGet("/props", () =>
            {
                propsHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/v1/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/v0/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/ps", () =>
            {
                ollamaHit = true;
                return Results.NotFound();
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (List<string> online, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "Strata",
                Type = "strata",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        Assert.Equal(new[] { "Strata" }, online);
        Assert.False(propsHit);
        Assert.False(lmStudioHit);
        Assert.False(ollamaHit);
        Assert.Equal(2, models.Count);

        foreach (BackendModel model in models)
        {
            Assert.Equal(131072, model.ContextLength);
            Assert.Equal(32768, model.MaxCompletionTokens);
            Assert.Equal("text+image->text", model.Modality);
            Assert.Equal(new[] { "text", "image" }, model.InputModalities);
            Assert.Equal(new[] { "text" }, model.OutputModalities);
            Assert.Equal(1735400000L, model.Created);
        }
    }

    [Fact]
    public async Task LocalBackendPoller_ExtractsContextAndMaxOutputFromLimitAndLlamaSwapMeta()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "limit-only-model",
                        owned_by = "strata",
                        limit = new { context = 65536, output = 8192 },
                        architecture = new
                        {
                            input_modalities = new[] { "text" },
                            output_modalities = new[] { "text" }
                        }
                    },
                    new
                    {
                        id = "llamaswap-meta-model",
                        owned_by = "strata",
                        meta = new
                        {
                            n_ctx = 32768,
                            llamaswap = new { max_output_tokens = 4096 }
                        },
                        architecture = new
                        {
                            input_modalities = new[] { "text" },
                            output_modalities = new[] { "text" }
                        }
                    }
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "Strata",
                Type = "strata",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        BackendModel limitModel = models.Single(m => m.Id == "limit-only-model");
        Assert.Equal(65536, limitModel.ContextLength);
        Assert.Equal(8192, limitModel.MaxCompletionTokens);

        BackendModel llamaSwapModel = models.Single(m => m.Id == "llamaswap-meta-model");
        Assert.Equal(32768, llamaSwapModel.ContextLength);
        Assert.Equal(4096, llamaSwapModel.MaxCompletionTokens);
    }

    [Fact]
    public async Task LocalBackendPoller_StrataPropsEnrichesMissingMetadataAndSkipsImageGenModel()
    {
        bool lmStudioHit = false;
        bool ollamaHit = false;
        bool propsHit = false;

        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "strata-text",
                        owned_by = "strata"
                    },
                    new
                    {
                        id = "strata-image-gen",
                        owned_by = "strata",
                        architecture = new
                        {
                            input_modalities = new[] { "text" },
                            output_modalities = new[] { "image" }
                        }
                    }
                }
            }));

            app.MapGet("/props", () =>
            {
                propsHit = true;
                return Results.Json(new
                {
                    default_generation_settings = new
                    {
                        n_ctx = 131072,
                        @params = new
                        {
                            n_predict = 16384
                        }
                    },
                    modalities = new
                    {
                        vision = true
                    }
                });
            });
            app.MapGet("/api/v1/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/v0/models", () =>
            {
                lmStudioHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/ps", () =>
            {
                ollamaHit = true;
                return Results.NotFound();
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "Strata",
                Type = "strata",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        Assert.True(propsHit);
        Assert.False(lmStudioHit);
        Assert.False(ollamaHit);

        BackendModel textModel = models.Single(m => m.Id == "strata-text");
        Assert.Equal(131072, textModel.ContextLength);
        Assert.Equal(16384, textModel.MaxCompletionTokens);
        Assert.Equal("text+image->text", textModel.Modality);
        Assert.Equal(new[] { "text", "image" }, textModel.InputModalities);
        Assert.Equal(new[] { "text" }, textModel.OutputModalities);

        BackendModel imageModel = models.Single(m => m.Id == "strata-image-gen");
        Assert.Null(imageModel.ContextLength);
        Assert.Null(imageModel.MaxCompletionTokens);
        Assert.Equal("text->image", imageModel.Modality);
        Assert.Equal(new[] { "text" }, imageModel.InputModalities);
        Assert.Equal(new[] { "image" }, imageModel.OutputModalities);
    }

    [Fact]
    public async Task LocalBackendPoller_StrataPropsIgnoresUnlimitedNegativeNPredict()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "strata-unlimited",
                        owned_by = "strata"
                    }
                }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new
                {
                    n_ctx = 65536,
                    @params = new
                    {
                        n_predict = -1
                    }
                },
                modalities = new
                {
                    vision = false
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLoggerFactory.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig
            {
                Name = "Strata",
                Type = "strata",
                BaseUrl = $"{GetServerUrl(mockServer)}/v1",
                Enabled = true
            }
        }, CancellationToken.None);

        BackendModel model = Assert.Single(models);
        Assert.Equal(65536, model.ContextLength);
        Assert.Null(model.MaxCompletionTokens);
        Assert.Equal("text->text", model.Modality);
    }

    private static WebApplication CreateMockApp(Action<WebApplication> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        WebApplication app = builder.Build();
        configure(app);
        return app;
    }

    private static string GetServerUrl(WebApplication app)
    {
        return app.Urls.First();
    }

    private sealed class StubLocalBackend(
        string key,
        int priority,
        Func<BackendConfig, bool> canHandle,
        Func<BackendConfig, CancellationToken, Task<BackendPollResult>> poll) : ILocalBackend
    {
        public string Key => key;
        public int Priority => priority;

        public bool CanHandle(BackendConfig backend)
        {
            return canHandle(backend);
        }

        public Task<BackendPollResult> PollAsync(BackendConfig backend, CancellationToken cancellationToken)
        {
            return poll(backend, cancellationToken);
        }
    }

    private sealed class StubMetadataEnricher(
        string key,
        int priority,
        Func<string, bool> matchesType,
        Func<BackendEnrichmentContext, bool> canEnrich,
        Func<BackendEnrichmentContext, CancellationToken, Task> enrich) : IBackendMetadataEnricher
    {
        public string Key => key;
        public int Priority => priority;

        public bool MatchesType(string backendType)
        {
            return matchesType(backendType);
        }

        public bool CanEnrich(BackendEnrichmentContext context)
        {
            return canEnrich(context);
        }

        public Task EnrichAsync(BackendEnrichmentContext context, CancellationToken cancellationToken)
        {
            return enrich(context, cancellationToken);
        }
    }
}
