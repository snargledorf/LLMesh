using System.Net;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;

namespace LLMesh.Routing;

public static class LLMeshHostBuilder
{
    public static HttpClient CreateDirectHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static HttpClient CreateProxiedHttpClient(int controlPort)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{controlPort}"),
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static WebApplication BuildGatewayApp(
        int port,
        ModelCatalog catalog,
        StreamingProxyService proxyService,
        LogLevel minimumLogLevel = LogLevel.Information)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(minimumLogLevel);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
        });

        WebApplication app = builder.Build();

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        app.MapGet("/_llmesh/mesh", () =>
        {
            NodeStatus localNode = catalog.GetLocalNode();
            IReadOnlyList<NodeStatus> remoteNodes = catalog.GetRemoteNodes();
            IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();
            MeshOverviewDto overview = DtoMappers.ToMeshOverviewDto(localNode, remoteNodes, models);
            return Results.Ok(overview);
        });

        app.MapGet("/v1/models", () =>
        {
            IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();
            return Results.Ok(DtoMappers.ToOpenAiModelsResponse(models));
        });

        app.MapPost("/v1/chat/completions", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyGatewayInferenceAsync(context, catalog, "/chat/completions", ct));

        app.MapPost("/v1/completions", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyGatewayInferenceAsync(context, catalog, "/completions", ct));

        app.MapPost("/v1/embeddings", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyGatewayInferenceAsync(context, catalog, "/embeddings", ct));

        return app;
    }

    public static WebApplication BuildInboundMeshApp(
        int port,
        ModelCatalog catalog,
        StreamingProxyService proxyService,
        LogLevel minimumLogLevel = LogLevel.Information)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(minimumLogLevel);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
        });

        WebApplication app = builder.Build();

        app.MapGet("/_llmesh/status", () =>
        {
            NodeStatus localNode = catalog.GetLocalNode();
            return Results.Ok(DtoMappers.ToInboundStatusDto(localNode));
        });

        app.MapGet("/v1/models", () =>
        {
            NodeStatus localNode = catalog.GetLocalNode();
            return Results.Ok(DtoMappers.ToOpenAiModelsResponse(localNode));
        });

        app.MapPost("/v1/chat/completions", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyInboundLocalAsync(context, catalog, "/chat/completions", ct));

        app.MapPost("/v1/completions", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyInboundLocalAsync(context, catalog, "/completions", ct));

        app.MapPost("/v1/embeddings", (HttpContext context, CancellationToken ct) =>
            proxyService.ProxyInboundLocalAsync(context, catalog, "/embeddings", ct));

        app.Map("/v1/{**path}", (HttpContext context, string path, CancellationToken ct) =>
            proxyService.ProxyInboundLocalAsync(context, catalog, path, ct));

        return app;
    }
}
