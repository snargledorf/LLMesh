using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;
using LLMesh.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMesh.Tests;

public sealed class StreamingProxyTests
{
    [Fact]
    public async Task ChatCompletions_StreamsSseChunksWithoutBuffering()
    {
        var releaseSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using WebApplication upstreamApp = CreateTestApp(app =>
        {
            app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync("data: {\"token\":\"one\"}\n\n");
                await ctx.Response.Body.FlushAsync();

                await releaseSecondChunk.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await ctx.Response.WriteAsync("data: {\"token\":\"two\"}\n\n");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
                await ctx.Response.Body.FlushAsync();
            });
        });
        await upstreamApp.StartAsync();
        string upstreamBaseUrl = GetServerUrl(upstreamApp);

        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateLocalNode(new NodeStatus
        {
            Hostname = "local-pc",
            IsLocal = true,
            IsOnline = true,
            LocalModels = new List<BackendModel>
            {
                new BackendModel
                {
                    Id = "stream-model",
                    BackendName = "Mock",
                    BackendBaseUrl = $"{upstreamBaseUrl}/v1"
                }
            },
            ModelIds = new List<string> { "stream-model" }
        });

        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string gatewayBaseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{gatewayBaseUrl}/v1/chat/completions")
        {
            Content = new StringContent("{\"model\":\"stream-model\",\"stream\":true,\"messages\":[]}", Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using Stream stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? firstLine = await reader.ReadLineAsync();
        Assert.Equal("data: {\"token\":\"one\"}", firstLine);

        // Second chunk has not been sent yet, proving first chunk flushed immediately.
        releaseSecondChunk.SetResult();

        string? blankAfterFirst = await reader.ReadLineAsync();
        string? secondLine = await reader.ReadLineAsync();
        string? blankAfterSecond = await reader.ReadLineAsync();
        string? doneLine = await reader.ReadLineAsync();

        Assert.Equal(string.Empty, blankAfterFirst);
        Assert.Equal("data: {\"token\":\"two\"}", secondLine);
        Assert.Equal(string.Empty, blankAfterSecond);
        Assert.Equal("data: [DONE]", doneLine);
    }

    [Fact]
    public async Task ChatCompletions_NamespacedRemoteModel_RewritesModelField()
    {
        string? receivedModel = null;

        await using WebApplication remoteApp = CreateTestApp(app =>
        {
            app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                string body = await reader.ReadToEndAsync();
                JsonObject? parsed = JsonNode.Parse(body) as JsonObject;
                receivedModel = parsed?["model"]?.GetValue<string>();

                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"id\":\"chatcmpl-1\",\"choices\":[]}");
            });
        });
        await remoteApp.StartAsync();
        string remoteBaseUrl = GetServerUrl(remoteApp);

        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "remote-gpu",
                IsLocal = false,
                IsOnline = true,
                ConnectionType = "direct",
                TargetBaseUrl = remoteBaseUrl,
                ModelIds = new List<string> { "llama3" }
            }
        });

        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string gatewayBaseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();
        using var content = new StringContent(
            "{\"model\":\"llama3@remote-gpu\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await client.PostAsync($"{gatewayBaseUrl}/v1/chat/completions", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("llama3", receivedModel);
    }

    [Fact]
    public async Task ChatCompletions_UnknownModel_ReturnsOpenAi404()
    {
        var catalog = new ModelCatalog("local-pc");
        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string gatewayBaseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();
        using var content = new StringContent("{\"model\":\"missing-model\"}", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync($"{gatewayBaseUrl}/v1/chat/completions", content);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        OpenAiErrorResponseDto? error = JsonSerializer.Deserialize<OpenAiErrorResponseDto>(
            await response.Content.ReadAsStringAsync());

        Assert.NotNull(error);
        Assert.Equal("model_not_found", error.Error.Code);
    }

    [Fact]
    public async Task ChatCompletions_MissingModelField_ReturnsOpenAi400()
    {
        var catalog = new ModelCatalog("local-pc");
        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string gatewayBaseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();
        using var content = new StringContent("{\"messages\":[]}", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync($"{gatewayBaseUrl}/v1/chat/completions", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        OpenAiErrorResponseDto? error = JsonSerializer.Deserialize<OpenAiErrorResponseDto>(
            await response.Content.ReadAsStringAsync());

        Assert.NotNull(error);
        Assert.Equal("invalid_request", error.Error.Code);
    }

    [Fact]
    public async Task ChatCompletions_UnreachablePeer_ReturnsOpenAi503()
    {
        var catalog = new ModelCatalog("local-pc");
        catalog.UpdateRemoteNodes(new List<NodeStatus>
        {
            new NodeStatus
            {
                Hostname = "dead-peer",
                IsLocal = false,
                IsOnline = true,
                ConnectionType = "relay",
                TargetBaseUrl = "http://127.0.0.1:1",
                ModelIds = new List<string> { "offline-model" }
            }
        });

        using HttpClient directClient = LLMeshHostBuilder.CreateDirectHttpClient();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var proxyService = new StreamingProxyService(
            directClient,
            directClient,
            loggerFactory.CreateLogger<StreamingProxyService>());

        await using WebApplication gatewayApp = LLMeshHostBuilder.BuildGatewayApp(0, catalog, proxyService, LogLevel.Warning);
        await gatewayApp.StartAsync();
        string gatewayBaseUrl = GetServerUrl(gatewayApp);

        using var client = new HttpClient();
        using var content = new StringContent("{\"model\":\"offline-model\"}", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync($"{gatewayBaseUrl}/v1/chat/completions", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        OpenAiErrorResponseDto? error = JsonSerializer.Deserialize<OpenAiErrorResponseDto>(
            await response.Content.ReadAsStringAsync());

        Assert.NotNull(error);
        Assert.Equal("upstream_unavailable", error.Error.Code);
    }

    private static WebApplication CreateTestApp(Action<WebApplication> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        WebApplication app = builder.Build();
        configure(app);
        return app;
    }

    private static string GetServerUrl(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature? addressesFeature = server.Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addressesFeature);
        return addressesFeature.Addresses.First().TrimEnd('/');
    }
}
