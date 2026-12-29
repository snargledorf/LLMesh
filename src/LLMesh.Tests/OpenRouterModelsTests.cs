using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LLMesh.Cli;
using LLMesh.Config;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Tests;

public sealed class OpenRouterModelsTests
{
    [Fact]
    public async Task LocalBackendPoller_ExtractsContextLengthFromOpenRouterVllmAndLlamaCpp()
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
                        id = "openai/gpt-4o",
                        name = "OpenAI: GPT-4o",
                        description = "Flagship multimodal model",
                        created = 1715360000L,
                        context_length = 128000,
                        top_provider = new
                        {
                            context_length = 128000,
                            max_completion_tokens = 16384
                        }
                    },
                    new
                    {
                        id = "nested-ctx-model",
                        top_provider = new
                        {
                            context_length = 65536,
                            max_completion_tokens = 4096
                        }
                    },
                    new
                    {
                        id = "vllm-model",
                        max_model_len = 32768
                    },
                    new
                    {
                        id = "llama-ctx-model",
                        owned_by = "llamacpp",
                        meta = new
                        {
                            n_ctx = 8192,
                            n_ctx_train = 131072
                        }
                    },
                    new
                    {
                        id = "llama-train-only",
                        owned_by = "llamacpp",
                        meta = new
                        {
                            n_ctx_train = 131072
                        }
                    }
                }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new
                {
                    n_ctx = 16384
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);
        var backends = new List<BackendConfig>
        {
            new BackendConfig { Name = "Multi", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        };

        (List<string> online, List<BackendModel> models) = await poller.PollAsync(backends, CancellationToken.None);

        Assert.Single(online);
        Assert.Equal(5, models.Count);

        BackendModel gpt4o = models.Single(m => m.Id == "openai/gpt-4o");
        Assert.Equal("OpenAI: GPT-4o", gpt4o.Name);
        Assert.Equal("Flagship multimodal model", gpt4o.Description);
        Assert.Equal(1715360000L, gpt4o.Created);
        Assert.Equal(128000, gpt4o.ContextLength);
        Assert.Equal(16384, gpt4o.MaxCompletionTokens);

        BackendModel nested = models.Single(m => m.Id == "nested-ctx-model");
        Assert.Equal(65536, nested.ContextLength);
        Assert.Equal(4096, nested.MaxCompletionTokens);

        BackendModel vllm = models.Single(m => m.Id == "vllm-model");
        Assert.Equal(32768, vllm.ContextLength);

        BackendModel llamaActive = models.Single(m => m.Id == "llama-ctx-model");
        Assert.Equal(8192, llamaActive.ContextLength);

        BackendModel llamaTrainOnly = models.Single(m => m.Id == "llama-train-only");
        Assert.Equal(16384, llamaTrainOnly.ContextLength);
    }

    [Fact]
    public async Task LocalBackendPoller_EnrichesFromLmStudioNativeEndpoint()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "qwen3-loaded", @object = "model" },
                    new { id = "qwen3-unloaded", @object = "model" }
                }
            }));

            app.MapGet("/api/v0/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "qwen3-loaded",
                        max_context_length = 262144,
                        loaded_context_length = 81920
                    },
                    new
                    {
                        id = "qwen3-unloaded",
                        max_context_length = 131072
                    }
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);
        var backends = new List<BackendConfig>
        {
            new BackendConfig { Name = "LM Studio", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        };

        (_, List<BackendModel> models) = await poller.PollAsync(backends, CancellationToken.None);

        Assert.Equal(81920, models.Single(m => m.Id == "qwen3-loaded").ContextLength);
        Assert.Equal(131072, models.Single(m => m.Id == "qwen3-unloaded").ContextLength);
    }

    [Fact]
    public async Task LocalBackendPoller_EnrichesFromOllamaPsAndShowEndpoints()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "loaded-model:latest", owned_by = "library" },
                    new { id = "num-ctx-model:latest", owned_by = "library" },
                    new { id = "info-model:latest", owned_by = "library" }
                }
            }));

            app.MapGet("/api/ps", () => Results.Json(new
            {
                models = new object[]
                {
                    new
                    {
                        name = "loaded-model:latest",
                        model = "loaded-model:latest",
                        context_length = 4096
                    }
                }
            }));

            app.MapPost("/api/show", async (HttpContext ctx) =>
            {
                using JsonDocument body = await JsonDocument.ParseAsync(ctx.Request.Body);
                string modelName = body.RootElement.GetProperty("model").GetString() ?? string.Empty;

                if (modelName == "num-ctx-model:latest")
                {
                    return Results.Json(new
                    {
                        parameters = "temperature 0.7\nnum_ctx 12288",
                        model_info = new Dictionary<string, object>
                        {
                            ["llama.context_length"] = 131072
                        }
                    });
                }

                return Results.Json(new
                {
                    parameters = "temperature 0.7",
                    model_info = new Dictionary<string, object>
                    {
                        ["gemma4.context_length"] = 131072
                    }
                });
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);
        var backends = new List<BackendConfig>
        {
            new BackendConfig { Name = "Ollama", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        };

        (_, List<BackendModel> models) = await poller.PollAsync(backends, CancellationToken.None);

        Assert.Equal(4096, models.Single(m => m.Id == "loaded-model:latest").ContextLength);
        Assert.Equal(12288, models.Single(m => m.Id == "num-ctx-model:latest").ContextLength);
        Assert.Equal(131072, models.Single(m => m.Id == "info-model:latest").ContextLength);
    }

    [Fact]
    public async Task LocalBackendPoller_SkipsNativeProbesForApiV1Endpoints()
    {
        bool nativeProbeHit = false;
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/api/v1/models", () => Results.Json(new
            {
                data = new object[]
                {
                    new { id = "remote-unknown-ctx" }
                }
            }));

            app.MapGet("/api/api/v0/models", () =>
            {
                nativeProbeHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/api/ps", () =>
            {
                nativeProbeHit = true;
                return Results.NotFound();
            });
            app.MapGet("/api/props", () =>
            {
                nativeProbeHit = true;
                return Results.NotFound();
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);
        var backends = new List<BackendConfig>
        {
            new BackendConfig { Name = "OpenRouter", BaseUrl = $"{GetServerUrl(mockServer)}/api/v1", Enabled = true }
        };

        (_, List<BackendModel> models) = await poller.PollAsync(backends, CancellationToken.None);

        Assert.False(nativeProbeHit);
        Assert.Single(models);
        Assert.Null(models[0].ContextLength);
    }

    [Fact]
    public async Task GatewayModelsEndpoint_ReturnsOpenRouterFormatAndOmitsUnknownContextLength()
    {
        var catalog = new ModelCatalog("workstation");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "workstation",
            IsLocal = true,
            IsOnline = true,
            LocalModels = new List<BackendModel>
            {
                new BackendModel
                {
                    Id = "known-ctx",
                    Name = "Known Context Model",
                    Description = "Model with full metadata",
                    BackendName = "LM Studio",
                    BackendBaseUrl = "http://127.0.0.1:1234/v1",
                    Created = 1715360000L,
                    ContextLength = 128000,
                    MaxCompletionTokens = 8192,
                    Modality = "text+image->text",
                    InputModalities = new List<string> { "text", "image" },
                    OutputModalities = new List<string> { "text" }
                },
                new BackendModel
                {
                    Id = "unknown-ctx",
                    BackendName = "Custom",
                    BackendBaseUrl = "http://127.0.0.1:9000/v1"
                }
            },
            ModelIds = new List<string> { "known-ctx", "unknown-ctx" }
        });

        using var directClient = new HttpClient();
        using var proxiedClient = new HttpClient();
        var proxyService = new StreamingProxyService(
            directClient,
            proxiedClient,
            NullLogger<StreamingProxyService>.Instance);

        await using WebApplication gateway = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gateway.StartAsync();

        string json = await directClient.GetStringAsync($"{GetServerUrl(gateway)}/v1/models");
        using JsonDocument doc = JsonDocument.Parse(json);

        Assert.Equal("list", doc.RootElement.GetProperty("object").GetString());
        JsonElement data = doc.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetArrayLength());

        JsonElement known = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "known-ctx");
        Assert.Equal("Known Context Model", known.GetProperty("name").GetString());
        Assert.Equal("model", known.GetProperty("object").GetString());
        Assert.Equal(1715360000L, known.GetProperty("created").GetInt64());
        Assert.Equal("workstation", known.GetProperty("owned_by").GetString());
        Assert.Equal("Model with full metadata", known.GetProperty("description").GetString());
        Assert.Equal(128000, known.GetProperty("context_length").GetInt32());
        Assert.Equal("text+image->text", known.GetProperty("architecture").GetProperty("modality").GetString());
        Assert.Equal(new[] { "text", "image" }, known.GetProperty("architecture").GetProperty("input_modalities").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(new[] { "text" }, known.GetProperty("architecture").GetProperty("output_modalities").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("0", known.GetProperty("pricing").GetProperty("prompt").GetString());
        Assert.Equal(128000, known.GetProperty("top_provider").GetProperty("context_length").GetInt32());
        Assert.Equal(8192, known.GetProperty("top_provider").GetProperty("max_completion_tokens").GetInt32());
        Assert.False(known.GetProperty("top_provider").GetProperty("is_moderated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, known.GetProperty("per_request_limits").ValueKind);

        JsonElement unknown = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "unknown-ctx");
        Assert.Equal("unknown-ctx", unknown.GetProperty("name").GetString());
        Assert.Equal("Hosted on workstation", unknown.GetProperty("description").GetString());
        Assert.Equal("text->text", unknown.GetProperty("architecture").GetProperty("modality").GetString());
        Assert.Equal(new[] { "text" }, unknown.GetProperty("architecture").GetProperty("input_modalities").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(new[] { "text" }, unknown.GetProperty("architecture").GetProperty("output_modalities").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(unknown.TryGetProperty("context_length", out _));
        Assert.False(unknown.GetProperty("top_provider").TryGetProperty("context_length", out _));
        Assert.False(unknown.GetProperty("top_provider").TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public async Task PeerDiscoveryAndGateway_PropagateRemoteMetadataAndSupportLegacyPeers()
    {
        var remoteCatalog = new ModelCatalog("gpu-rig");
        remoteCatalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "gpu-rig",
            IsLocal = true,
            IsOnline = true,
            OnlineBackends = new List<string> { "Ollama" },
            LocalModels = new List<BackendModel>
            {
                new BackendModel
                {
                    Id = "qwen3-coder",
                    Name = "Qwen3 Coder",
                    Description = "Remote coding model",
                    Created = 1720000000L,
                    ContextLength = 65536,
                    MaxCompletionTokens = 8192,
                    Modality = "text+image->text",
                    InputModalities = new List<string> { "text", "image" },
                    OutputModalities = new List<string> { "text" },
                    BackendName = "Ollama",
                    BackendBaseUrl = "http://127.0.0.1:11434/v1"
                }
            },
            ModelIds = new List<string> { "qwen3-coder" }
        });

        using var directClient = new HttpClient();
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            NullLogger<StreamingProxyService>.Instance);

        await using WebApplication remoteInbound = LLMeshHostBuilder.BuildInboundMeshApp(0, remoteCatalog, proxyService, LogLevel.Warning);
        await remoteInbound.StartAsync();
        int remotePort = new Uri(GetServerUrl(remoteInbound)).Port;

        await using WebApplication legacyPeer = CreateMockApp(app =>
        {
            app.MapGet("/_llmesh/status", () => Results.Json(new
            {
                hostname = "legacy-box",
                onlineBackends = new[] { "Legacy" },
                models = new[] { "legacy-model" }
            }));
        });
        await legacyPeer.StartAsync();
        int legacyPort = new Uri(GetServerUrl(legacyPeer)).Port;

        var discoveryRemote = new PeerDiscoveryClient(directClient, remotePort, NullLogger<PeerDiscoveryClient>.Instance);
        var discoveryLegacy = new PeerDiscoveryClient(directClient, legacyPort, NullLogger<PeerDiscoveryClient>.Instance);

        List<NodeStatus> discoveredRemote = await discoveryRemote.PollPeersAsync(new List<MeshPeer>
        {
            new MeshPeer { Hostname = "gpu-rig", DnsName = "gpu-rig.tail.ts.net", TailscaleIp = "127.0.0.1", IsOnline = true }
        }, CancellationToken.None);

        List<NodeStatus> discoveredLegacy = await discoveryLegacy.PollPeersAsync(new List<MeshPeer>
        {
            new MeshPeer { Hostname = "legacy-box", DnsName = "legacy-box.tail.ts.net", TailscaleIp = "127.0.0.1", IsOnline = true }
        }, CancellationToken.None);

        var localCatalog = new ModelCatalog("local-pc");
        localCatalog.UpdateRemoteNodes(discoveredRemote.Concat(discoveredLegacy).ToList());

        int gatewayPort = GetFreeLoopbackPort();
        await using WebApplication gateway = LLMeshHostBuilder.BuildGatewayApp(gatewayPort, localCatalog, proxyService, LogLevel.Warning);
        await gateway.StartAsync();

        string json = await directClient.GetStringAsync($"http://127.0.0.1:{gatewayPort}/v1/models");
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement data = doc.RootElement.GetProperty("data");

        JsonElement remoteModel = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "qwen3-coder");
        Assert.Equal("Qwen3 Coder", remoteModel.GetProperty("name").GetString());
        Assert.Equal("Remote coding model", remoteModel.GetProperty("description").GetString());
        Assert.Equal(1720000000L, remoteModel.GetProperty("created").GetInt64());
        Assert.Equal(65536, remoteModel.GetProperty("context_length").GetInt32());
        Assert.Equal(8192, remoteModel.GetProperty("top_provider").GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("text+image->text", remoteModel.GetProperty("architecture").GetProperty("modality").GetString());
        Assert.Equal(new[] { "text", "image" }, remoteModel.GetProperty("architecture").GetProperty("input_modalities").EnumerateArray().Select(e => e.GetString()).ToArray());

        JsonElement legacyModel = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "legacy-model");
        Assert.Equal("legacy-model", legacyModel.GetProperty("name").GetString());
        Assert.False(legacyModel.TryGetProperty("context_length", out _));
        Assert.Equal("text->text", legacyModel.GetProperty("architecture").GetProperty("modality").GetString());

        using var writer = new StringWriter();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 140;
        CommandApp cliApp = LLMeshCommandApp.Create(console, directClient);
        int exitCode = cliApp.Run(new[] { "models", "--gateway-port", gatewayPort.ToString() });
        string cliOutput = writer.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("Context", cliOutput);
        Assert.Contains("65,536", cliOutput);
        Assert.Contains("Max Output", cliOutput);
        Assert.Contains("8,192", cliOutput);
        Assert.Contains("Modality", cliOutput);
        Assert.Contains("text+image->text", cliOutput);

        string meshJson = await directClient.GetStringAsync($"http://127.0.0.1:{gatewayPort}/_llmesh/mesh");
        using JsonDocument meshDoc = JsonDocument.Parse(meshJson);
        JsonElement meshModels = meshDoc.RootElement.GetProperty("models");
        JsonElement meshRemote = meshModels.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "qwen3-coder");
        Assert.Equal(8192, meshRemote.GetProperty("max_completion_tokens").GetInt32());
        JsonElement meshLegacy = meshModels.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "legacy-model");
        Assert.False(meshLegacy.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public async Task LocalBackendPoller_ExtractsModalitiesFromModelsEndpoint()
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
                        id = "openrouter-arch",
                        context_length = 128000,
                        architecture = new
                        {
                            modality = "text+image->text",
                            input_modalities = new[] { "text", "image" },
                            output_modalities = new[] { "text" }
                        }
                    },
                    new
                    {
                        id = "modality-string-only",
                        context_length = 32768,
                        modality = "text+image+audio->text"
                    },
                    new
                    {
                        id = "flags-object",
                        context_length = 16384,
                        modalities = new
                        {
                            vision = true,
                            audio = true
                        }
                    },
                    new
                    {
                        id = "type-vlm",
                        context_length = 32768,
                        type = "vlm"
                    },
                    new
                    {
                        id = "type-embed",
                        context_length = 8192,
                        type = "embeddings"
                    }
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);
        var backends = new List<BackendConfig>
        {
            new BackendConfig { Name = "Direct", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        };

        (_, List<BackendModel> models) = await poller.PollAsync(backends, CancellationToken.None);

        BackendModel arch = models.Single(m => m.Id == "openrouter-arch");
        Assert.Equal("text+image->text", arch.Modality);
        Assert.Equal(new[] { "text", "image" }, arch.InputModalities);
        Assert.Equal(new[] { "text" }, arch.OutputModalities);

        BackendModel stringOnly = models.Single(m => m.Id == "modality-string-only");
        Assert.Equal("text+image+audio->text", stringOnly.Modality);
        Assert.Equal(new[] { "text", "image", "audio" }, stringOnly.InputModalities);
        Assert.Equal(new[] { "text" }, stringOnly.OutputModalities);

        BackendModel flags = models.Single(m => m.Id == "flags-object");
        Assert.Equal("text+image+audio->text", flags.Modality);
        Assert.Equal(new[] { "text", "image", "audio" }, flags.InputModalities);

        BackendModel vlm = models.Single(m => m.Id == "type-vlm");
        Assert.Equal("text+image->text", vlm.Modality);
        Assert.Equal(new[] { "text", "image" }, vlm.InputModalities);

        BackendModel embed = models.Single(m => m.Id == "type-embed");
        Assert.Equal("text->embeddings", embed.Modality);
        Assert.Equal(new[] { "embeddings" }, embed.OutputModalities);
    }

    [Fact]
    public async Task LocalBackendPoller_PrefersLmStudioV1ApiAndFallsBackToV0()
    {
        await using WebApplication v1PreferredServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "qwen/qwen3.5-9b" },
                    new { id = "qwen/qwen3.5-9b:2" },
                    new { id = "unloaded-vision" },
                    new { id = "text-only" },
                    new { id = "embed-model" },
                    new { id = "vlm-tool-only-caps" }
                }
            }));

            // Real LM Studio v0 often omits vision capability and reports type="llm".
            app.MapGet("/api/v0/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "qwen/qwen3.5-9b", type = "llm", loaded_context_length = 2048 },
                    new { id = "text-only", type = "llm", max_context_length = 16384 }
                }
            }));

            app.MapGet("/api/v1/models", () => Results.Json(new
            {
                models = new object[]
                {
                    new
                    {
                        type = "llm",
                        key = "qwen/qwen3.5-9b",
                        display_name = "Qwen3.5 9B",
                        max_context_length = 262144,
                        capabilities = new { vision = true, trained_for_tool_use = true },
                        loaded_instances = new object[]
                        {
                            new
                            {
                                id = "qwen/qwen3.5-9b",
                                config = new { context_length = 4096 }
                            },
                            new
                            {
                                id = "qwen/qwen3.5-9b:2",
                                config = new { context_length = 32768 }
                            }
                        }
                    },
                    new
                    {
                        type = "llm",
                        key = "unloaded-vision",
                        max_context_length = 131072,
                        capabilities = new { vision = true },
                        loaded_instances = Array.Empty<object>()
                    },
                    new
                    {
                        type = "llm",
                        key = "text-only",
                        max_context_length = 65536,
                        capabilities = new { vision = false }
                    },
                    new
                    {
                        type = "embedding",
                        key = "embed-model",
                        max_context_length = 8192
                    },
                    new
                    {
                        type = "vlm",
                        key = "vlm-tool-only-caps",
                        max_context_length = 32768,
                        capabilities = new { trained_for_tool_use = true }
                    }
                }
            }));
        });
        await v1PreferredServer.StartAsync();

        await using WebApplication v0FallbackServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "vision-model" },
                    new { id = "text-model" },
                    new { id = "embed-model" }
                }
            }));

            app.MapGet("/api/v1/models", () => Results.NotFound());
            app.MapGet("/api/v0/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "vision-model", type = "vlm", loaded_context_length = 32768 },
                    new { id = "text-model", type = "llm", loaded_context_length = 65536 },
                    new { id = "embed-model", type = "embeddings", max_context_length = 8192 }
                }
            }));
        });
        await v0FallbackServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> v1Models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "LM Studio V1", BaseUrl = $"{GetServerUrl(v1PreferredServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        BackendModel primary = v1Models.Single(m => m.Id == "qwen/qwen3.5-9b");
        Assert.Equal(4096, primary.ContextLength);
        Assert.Equal("text+image->text", primary.Modality);
        Assert.Equal(new[] { "text", "image" }, primary.InputModalities);
        Assert.Equal("Qwen3.5 9B", primary.Name);

        BackendModel secondary = v1Models.Single(m => m.Id == "qwen/qwen3.5-9b:2");
        Assert.Equal(32768, secondary.ContextLength);
        Assert.Equal("text+image->text", secondary.Modality);
        Assert.Equal("Qwen3.5 9B", secondary.Name);

        BackendModel unloaded = v1Models.Single(m => m.Id == "unloaded-vision");
        Assert.Equal(131072, unloaded.ContextLength);
        Assert.Equal("text+image->text", unloaded.Modality);

        BackendModel textOnly = v1Models.Single(m => m.Id == "text-only");
        Assert.Equal(65536, textOnly.ContextLength);
        Assert.Equal("text->text", textOnly.Modality);

        BackendModel embed = v1Models.Single(m => m.Id == "embed-model");
        Assert.Equal(8192, embed.ContextLength);
        Assert.Equal("text->embeddings", embed.Modality);

        BackendModel vlmToolOnlyCaps = v1Models.Single(m => m.Id == "vlm-tool-only-caps");
        Assert.Equal(32768, vlmToolOnlyCaps.ContextLength);
        Assert.Equal("text+image->text", vlmToolOnlyCaps.Modality);

        (_, List<BackendModel> v0Models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "LM Studio V0", BaseUrl = $"{GetServerUrl(v0FallbackServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        Assert.Equal("text+image->text", v0Models.Single(m => m.Id == "vision-model").Modality);
        Assert.Equal(32768, v0Models.Single(m => m.Id == "vision-model").ContextLength);
        Assert.Equal("text->text", v0Models.Single(m => m.Id == "text-model").Modality);
        Assert.Equal("text->embeddings", v0Models.Single(m => m.Id == "embed-model").Modality);
    }

    [Fact]
    public async Task LocalBackendPoller_EnrichesLlamaCppPropsModalitiesEvenWhenContextKnown()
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
                        id = "gemma-mm",
                        owned_by = "llamacpp",
                        meta = new { n_ctx = 16384 }
                    }
                }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new { n_ctx = 16384 },
                modalities = new { vision = true, audio = true }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "llama.cpp", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        BackendModel model = Assert.Single(models);
        Assert.Equal(16384, model.ContextLength);
        Assert.Equal("text+image+audio->text", model.Modality);
        Assert.Equal(new[] { "text", "image", "audio" }, model.InputModalities);
    }

    [Fact]
    public async Task LocalBackendPoller_OllamaPsAndShowPreserveActiveContextAndAddModality()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "loaded-vision:latest", owned_by = "library" },
                    new { id = "info-vision:latest", owned_by = "library" }
                }
            }));

            app.MapGet("/api/ps", () => Results.Json(new
            {
                models = new object[]
                {
                    new
                    {
                        name = "loaded-vision:latest",
                        model = "loaded-vision:latest",
                        context_length = 4096
                    }
                }
            }));

            app.MapPost("/api/show", async (HttpContext ctx) =>
            {
                using JsonDocument body = await JsonDocument.ParseAsync(ctx.Request.Body);
                string modelName = body.RootElement.GetProperty("model").GetString() ?? string.Empty;

                if (modelName == "loaded-vision:latest")
                {
                    return Results.Json(new
                    {
                        capabilities = new[] { "completion", "vision" },
                        model_info = new Dictionary<string, object>
                        {
                            ["gemma4.context_length"] = 131072
                        }
                    });
                }

                return Results.Json(new
                {
                    model_info = new Dictionary<string, object>
                    {
                        ["qwen.context_length"] = 65536,
                        ["qwen.vision.patch_size"] = 14
                    }
                });
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Ollama", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        BackendModel loadedVision = models.Single(m => m.Id == "loaded-vision:latest");
        Assert.Equal(4096, loadedVision.ContextLength);
        Assert.Equal("text+image->text", loadedVision.Modality);
        Assert.Equal(new[] { "text", "image" }, loadedVision.InputModalities);

        BackendModel infoVision = models.Single(m => m.Id == "info-vision:latest");
        Assert.Equal(65536, infoVision.ContextLength);
        Assert.Equal("text+image->text", infoVision.Modality);
        Assert.Equal(new[] { "text", "image" }, infoVision.InputModalities);
    }

    [Fact]
    public async Task LocalBackendPoller_ExtractsMaxCompletionTokensFromAdditionalFieldsAndFallsThroughTopProvider()
    {
        await using WebApplication mockServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "max-output-tokens", max_output_tokens = 16384 },
                    new { id = "output-token-limit", output_token_limit = 8192 },
                    new { id = "output-token-limit-camel", outputTokenLimit = 4096 },
                    new
                    {
                        id = "top-provider-null-fallthrough",
                        top_provider = new { context_length = 128000, max_completion_tokens = (int?)null },
                        limit = new { output = 12288 }
                    },
                    new
                    {
                        id = "top-provider-missing-fallthrough",
                        top_provider = new { context_length = 64000 },
                        per_request_limits = new { completion_tokens = 6144 }
                    },
                    new { id = "n-predict-direct", n_predict = 2048 },
                    new { id = "meta-n-predict", meta = new { n_predict = 1024 } },
                    new { id = "meta-max-output", meta = new { max_output_tokens = 3072 } },
                    new { id = "zero-output", max_output_tokens = 0 },
                    new { id = "negative-output", n_predict = -1 }
                }
            }));
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Custom", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        Assert.Equal(16384, models.Single(m => m.Id == "max-output-tokens").MaxCompletionTokens);
        Assert.Equal(8192, models.Single(m => m.Id == "output-token-limit").MaxCompletionTokens);
        Assert.Equal(4096, models.Single(m => m.Id == "output-token-limit-camel").MaxCompletionTokens);
        Assert.Equal(12288, models.Single(m => m.Id == "top-provider-null-fallthrough").MaxCompletionTokens);
        Assert.Equal(6144, models.Single(m => m.Id == "top-provider-missing-fallthrough").MaxCompletionTokens);
        Assert.Equal(2048, models.Single(m => m.Id == "n-predict-direct").MaxCompletionTokens);
        Assert.Equal(1024, models.Single(m => m.Id == "meta-n-predict").MaxCompletionTokens);
        Assert.Equal(3072, models.Single(m => m.Id == "meta-max-output").MaxCompletionTokens);
        Assert.Null(models.Single(m => m.Id == "zero-output").MaxCompletionTokens);
        Assert.Null(models.Single(m => m.Id == "negative-output").MaxCompletionTokens);
    }

    [Fact]
    public async Task LocalBackendPoller_LlamaCppPropsEnrichesNPredictEvenWhenContextAndModalityKnown()
    {
        await using WebApplication paramsServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "llama-known-ctx-mod",
                        owned_by = "llamacpp",
                        meta = new { n_ctx = 16384 },
                        architecture = new
                        {
                            modality = "text->text",
                            input_modalities = new[] { "text" },
                            output_modalities = new[] { "text" }
                        }
                    }
                }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new
                {
                    n_ctx = 16384,
                    @params = new { n_predict = 4096 }
                }
            }));
        });
        await paramsServer.StartAsync();

        await using WebApplication directFallbackServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[] { new { id = "llama-direct-npredict", owned_by = "llamacpp" } }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new
                {
                    n_ctx = 8192,
                    n_predict = 2048
                }
            }));
        });
        await directFallbackServer.StartAsync();

        await using WebApplication unlimitedServer = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[] { new { id = "llama-unlimited", owned_by = "llamacpp" } }
            }));

            app.MapGet("/props", () => Results.Json(new
            {
                default_generation_settings = new
                {
                    n_ctx = 8192,
                    @params = new { n_predict = -1 }
                }
            }));
        });
        await unlimitedServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> paramsModels) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "llama.cpp", BaseUrl = $"{GetServerUrl(paramsServer)}/v1", Enabled = true }
        }, CancellationToken.None);
        Assert.Equal(4096, Assert.Single(paramsModels).MaxCompletionTokens);

        (_, List<BackendModel> fallbackModels) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "llama.cpp", BaseUrl = $"{GetServerUrl(directFallbackServer)}/v1", Enabled = true }
        }, CancellationToken.None);
        Assert.Equal(2048, Assert.Single(fallbackModels).MaxCompletionTokens);

        (_, List<BackendModel> unlimitedModels) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "llama.cpp", BaseUrl = $"{GetServerUrl(unlimitedServer)}/v1", Enabled = true }
        }, CancellationToken.None);
        Assert.Null(Assert.Single(unlimitedModels).MaxCompletionTokens);
    }

    [Fact]
    public async Task LocalBackendPoller_OllamaShowEnrichesNumPredictAndIgnoresUnlimited()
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
                        id = "known-ctx-mod:latest",
                        owned_by = "library",
                        context_length = 8192,
                        architecture = new
                        {
                            modality = "text->text",
                            input_modalities = new[] { "text" },
                            output_modalities = new[] { "text" }
                        }
                    },
                    new { id = "loaded-predict:latest", owned_by = "library" },
                    new { id = "unlimited-neg1:latest", owned_by = "library" },
                    new { id = "unlimited-neg2:latest", owned_by = "library" }
                }
            }));

            app.MapGet("/api/ps", () => Results.Json(new
            {
                models = new object[]
                {
                    new { name = "loaded-predict:latest", model = "loaded-predict:latest", context_length = 4096 }
                }
            }));

            app.MapPost("/api/show", async (HttpContext ctx) =>
            {
                using JsonDocument body = await JsonDocument.ParseAsync(ctx.Request.Body);
                string modelName = body.RootElement.GetProperty("model").GetString() ?? string.Empty;

                return modelName switch
                {
                    "known-ctx-mod:latest" => Results.Json(new
                    {
                        parameters = "temperature 0.7\nnum_predict 4096",
                        capabilities = new[] { "completion" }
                    }),
                    "loaded-predict:latest" => Results.Json(new
                    {
                        parameters = "num_ctx 32768\nnum_predict 2048",
                        capabilities = new[] { "completion" }
                    }),
                    "unlimited-neg1:latest" => Results.Json(new
                    {
                        parameters = "num_predict -1",
                        capabilities = new[] { "completion" }
                    }),
                    _ => Results.Json(new
                    {
                        parameters = "num_predict -2",
                        capabilities = new[] { "completion" }
                    })
                };
            });
        });
        await mockServer.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Ollama", BaseUrl = $"{GetServerUrl(mockServer)}/v1", Enabled = true }
        }, CancellationToken.None);

        BackendModel knownCtxMod = models.Single(m => m.Id == "known-ctx-mod:latest");
        Assert.Equal(8192, knownCtxMod.ContextLength);
        Assert.Equal(4096, knownCtxMod.MaxCompletionTokens);

        BackendModel loadedPredict = models.Single(m => m.Id == "loaded-predict:latest");
        Assert.Equal(4096, loadedPredict.ContextLength);
        Assert.Equal(2048, loadedPredict.MaxCompletionTokens);

        Assert.Null(models.Single(m => m.Id == "unlimited-neg1:latest").MaxCompletionTokens);
        Assert.Null(models.Single(m => m.Id == "unlimited-neg2:latest").MaxCompletionTokens);
    }

    [Fact]
    public async Task LocalBackendPoller_LmStudioEnrichesMaxCompletionTokensFromV1AndV0()
    {
        await using WebApplication v1Server = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new
                    {
                        id = "qwen/qwen3-8b",
                        context_length = 32768,
                        architecture = new { modality = "text->text", input_modalities = new[] { "text" }, output_modalities = new[] { "text" } }
                    },
                    new { id = "qwen/qwen3-8b:2" },
                    new { id = "qwen/qwen3-8b-base" }
                }
            }));

            app.MapGet("/api/v1/models", () => Results.Json(new
            {
                models = new object[]
                {
                    new
                    {
                        type = "llm",
                        key = "qwen/qwen3-8b",
                        max_context_length = 131072,
                        max_output_tokens = 8192,
                        loaded_instances = new object[]
                        {
                            new
                            {
                                id = "qwen/qwen3-8b",
                                config = new { context_length = 32768, max_predicted_tokens = 4096 }
                            },
                            new
                            {
                                id = "qwen/qwen3-8b:2",
                                config = new { context_length = 65536 }
                            }
                        }
                    },
                    new
                    {
                        type = "llm",
                        key = "qwen/qwen3-8b-base",
                        max_context_length = 32768
                    }
                }
            }));
        });
        await v1Server.StartAsync();

        await using WebApplication v0Server = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[] { new { id = "v0-model" } }
            }));

            app.MapGet("/api/v1/models", () => Results.NotFound());
            app.MapGet("/api/v0/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "v0-model", type = "llm", loaded_context_length = 16384, max_predicted_tokens = 2048 }
                }
            }));
        });
        await v0Server.StartAsync();

        using var httpClient = new HttpClient();
        var poller = new LocalBackendPoller(httpClient, NullLogger<LocalBackendPoller>.Instance);

        (_, List<BackendModel> v1Models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "LM Studio", Type = "lmstudio", BaseUrl = $"{GetServerUrl(v1Server)}/v1", Enabled = true }
        }, CancellationToken.None);

        Assert.Equal(4096, v1Models.Single(m => m.Id == "qwen/qwen3-8b").MaxCompletionTokens);
        Assert.Equal(8192, v1Models.Single(m => m.Id == "qwen/qwen3-8b:2").MaxCompletionTokens);
        Assert.Null(v1Models.Single(m => m.Id == "qwen/qwen3-8b-base").MaxCompletionTokens);

        (_, List<BackendModel> v0Models) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "LM Studio V0", Type = "lmstudio", BaseUrl = $"{GetServerUrl(v0Server)}/v1", Enabled = true }
        }, CancellationToken.None);

        Assert.Equal(2048, Assert.Single(v0Models).MaxCompletionTokens);
    }

    [Fact]
    public async Task EndToEnd_DiscoveredOutputLimitsAppearInGatewayAndInboundV1Models()
    {
        await using WebApplication mockBackend = CreateMockApp(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new object[]
                {
                    new { id = "with-limit", max_output_tokens = 8192, context_length = 65536 },
                    new { id = "without-limit", context_length = 32768 }
                }
            }));
        });
        await mockBackend.StartAsync();

        using var directClient = new HttpClient();
        var poller = new LocalBackendPoller(directClient, NullLogger<LocalBackendPoller>.Instance);
        (List<string> onlineBackends, List<BackendModel> discoveredModels) = await poller.PollAsync(new List<BackendConfig>
        {
            new BackendConfig { Name = "Mock", BaseUrl = $"{GetServerUrl(mockBackend)}/v1", Enabled = true }
        }, CancellationToken.None);

        var catalog = new ModelCatalog("local-host");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "local-host",
            IsLocal = true,
            IsOnline = true,
            OnlineBackends = onlineBackends,
            LocalModels = discoveredModels,
            ModelIds = discoveredModels.Select(m => m.Id).ToList()
        });

        var proxyService = new StreamingProxyService(directClient, directClient, NullLogger<StreamingProxyService>.Instance);
        await using WebApplication gateway = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await using WebApplication inbound = LLMeshHostBuilder.BuildInboundMeshApp(0, catalog, proxyService, LogLevel.Warning);
        await gateway.StartAsync();
        await inbound.StartAsync();

        foreach (string endpointUrl in new[] { $"{GetServerUrl(gateway)}/v1/models", $"{GetServerUrl(inbound)}/v1/models" })
        {
            string json = await directClient.GetStringAsync(endpointUrl);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement data = doc.RootElement.GetProperty("data");

            JsonElement withLimit = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "with-limit");
            Assert.Equal(8192, withLimit.GetProperty("top_provider").GetProperty("max_completion_tokens").GetInt32());

            JsonElement withoutLimit = data.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "without-limit");
            Assert.False(withoutLimit.GetProperty("top_provider").TryGetProperty("max_completion_tokens", out _));
        }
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

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
