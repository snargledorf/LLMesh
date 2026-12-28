using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;
using LLMesh.Sidecar;
using Microsoft.Extensions.Primitives;

namespace LLMesh.Routing;

public static class LLMeshHostBuilder
{
    public const string SidecarTokenHeader = "X-LLMesh-Sidecar-Token";
    public const string ActionHeader = "X-LLMesh-Action";

    public static HttpClient CreateDirectHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static HttpClient CreateProxiedHttpClient(int controlPort, string? controlToken = null)
    {
        var proxy = new WebProxy($"http://127.0.0.1:{controlPort}");
        if (!string.IsNullOrEmpty(controlToken))
            proxy.Credentials = new NetworkCredential("llmesh", controlToken);

        var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        HttpMessageHandler messageHandler = string.IsNullOrEmpty(controlToken)
            ? handler
            : new PreemptiveProxyAuthHandler(controlToken, handler);

        return new HttpClient(messageHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class PreemptiveProxyAuthHandler(string controlToken, HttpMessageHandler innerHandler)
        : DelegatingHandler(innerHandler)
    {
        private readonly string _basicValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"llmesh:{controlToken}"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.ProxyAuthorization = new AuthenticationHeaderValue("Basic", _basicValue);
            return base.SendAsync(request, cancellationToken);
        }
    }

    public static WebApplication BuildGatewayApp(
        int port,
        ModelCatalog catalog,
        StreamingProxyService proxyService,
        LogLevel minimumLogLevel = LogLevel.Information,
        ISidecarClient? sidecarClient = null,
        Func<string>? capturedAuthUrlProvider = null)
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
        UseLoopbackSecurity(app);

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        app.MapGet("/_llmesh/mesh", (HttpContext context) =>
        {
            NodeStatus localNode = catalog.GetLocalNode();
            IReadOnlyList<NodeStatus> remoteNodes = catalog.GetRemoteNodes();
            IReadOnlyList<AggregatedModelEntry> models = catalog.GetAggregatedModels();
            int effectivePort = context.Connection.LocalPort > 0 ? context.Connection.LocalPort : port;
            string gatewayUrl = $"http://127.0.0.1:{effectivePort}/v1";
            MeshOverviewDto overview = DtoMappers.ToMeshOverviewDto(localNode, remoteNodes, models, gatewayUrl, effectivePort);
            return Results.Ok(overview);
        });

        app.MapGet("/_llmesh/auth", async (HttpContext context, CancellationToken ct) =>
        {
            string? action = context.Request.Headers.TryGetValue(ActionHeader, out StringValues actionValues)
                ? actionValues.FirstOrDefault()
                : null;

            if (!string.Equals(action, "auth", StringComparison.Ordinal))
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: missing required X-LLMesh-Action header.",
                    "invalid_request_error",
                    "forbidden_action",
                    ct);
                return;
            }

            if (sidecarClient == null)
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Tailscale sidecar client is not available.",
                    "server_error",
                    "sidecar_unavailable",
                    ct);
                return;
            }

            SidecarStatus status;
            try
            {
                status = await sidecarClient.GetStatusAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Tailscale sidecar is still starting.",
                    "server_error",
                    "sidecar_starting",
                    ct);
                return;
            }

            string rawAuthUrl = string.IsNullOrWhiteSpace(status.AuthUrl)
                ? capturedAuthUrlProvider?.Invoke() ?? string.Empty
                : status.AuthUrl;

            string safeAuthUrl = Sidecar.SidecarProcessManager.TryValidateTailscaleAuthUrl(rawAuthUrl, out Uri? validatedUri)
                ? validatedUri.AbsoluteUri
                : string.Empty;

            var dto = new AuthStatusDto
            {
                SelfState = status.SelfState,
                AuthUrl = safeAuthUrl,
                SelfHostname = status.SelfHostname,
                SelfTailscaleIp = status.SelfTailscaleIp
            };

            await Results.Ok(dto).ExecuteAsync(context);
        });

        app.MapPost("/_llmesh/login", async (HttpContext context, CancellationToken ct) =>
        {
            string? action = context.Request.Headers.TryGetValue(ActionHeader, out StringValues actionValues)
                ? actionValues.FirstOrDefault()
                : null;

            if (!string.Equals(action, "login", StringComparison.Ordinal))
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: missing required X-LLMesh-Action header.",
                    "invalid_request_error",
                    "forbidden_action",
                    ct);
                return;
            }

            if (sidecarClient == null)
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Tailscale sidecar client is not available.",
                    "server_error",
                    "sidecar_unavailable",
                    ct);
                return;
            }

            await sidecarClient.StartLoginInteractiveAsync(ct);
            await Results.Ok(new { status = "login_started" }).ExecuteAsync(context);
        });

        app.MapPost("/_llmesh/logout", async (HttpContext context, CancellationToken ct) =>
        {
            string? action = context.Request.Headers.TryGetValue(ActionHeader, out StringValues actionValues)
                ? actionValues.FirstOrDefault()
                : null;

            if (!string.Equals(action, "logout", StringComparison.Ordinal))
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: missing required X-LLMesh-Action header.",
                    "invalid_request_error",
                    "forbidden_action",
                    ct);
                return;
            }

            if (sidecarClient == null)
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Tailscale sidecar client is not available.",
                    "server_error",
                    "sidecar_unavailable",
                    ct);
                return;
            }

            await sidecarClient.LogoutAsync(ct);
            catalog.UpdateRemoteNodes(Array.Empty<NodeStatus>());
            await Results.Ok(new { status = "logged_out" }).ExecuteAsync(context);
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
        LogLevel minimumLogLevel = LogLevel.Information,
        string? requiredInboundToken = null)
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
        UseLoopbackSecurity(app, requiredInboundToken);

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
            StreamingProxyService.WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                $"Route '/v1/{path}' is not supported on this mesh node.",
                "invalid_request_error",
                "route_not_found",
                ct));

        return app;
    }

    private static void UseLoopbackSecurity(WebApplication app, string? requiredInboundToken = null)
    {
        byte[]? expectedTokenBytes = string.IsNullOrEmpty(requiredInboundToken)
            ? null
            : Encoding.UTF8.GetBytes(requiredInboundToken);

        app.Use(async (HttpContext context, Func<Task> next) =>
        {
            if (!IsLoopbackHost(context.Request.Host.Host))
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: invalid Host header.",
                    "invalid_request_error",
                    "forbidden_host",
                    context.RequestAborted);
                return;
            }

            if (context.Request.Headers.TryGetValue("Origin", out StringValues originValues))
            {
                string? origin = originValues.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(origin) &&
                    (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri) || !IsLoopbackHost(originUri.Host)))
                {
                    await StreamingProxyService.WriteOpenAiErrorAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Forbidden: cross-origin requests are not allowed.",
                        "invalid_request_error",
                        "forbidden_origin",
                        context.RequestAborted);
                    return;
                }
            }

            if (context.Request.Headers.TryGetValue("Sec-Fetch-Site", out StringValues fetchSiteValues) &&
                string.Equals(fetchSiteValues.FirstOrDefault(), "cross-site", StringComparison.OrdinalIgnoreCase))
            {
                await StreamingProxyService.WriteOpenAiErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: cross-site requests are not allowed.",
                    "invalid_request_error",
                    "forbidden_cross_site",
                    context.RequestAborted);
                return;
            }

            if (expectedTokenBytes != null)
            {
                string providedToken = context.Request.Headers.TryGetValue(SidecarTokenHeader, out StringValues tokenValues)
                    ? tokenValues.FirstOrDefault() ?? string.Empty
                    : string.Empty;

                byte[] providedBytes = Encoding.UTF8.GetBytes(providedToken);
                if (!CryptographicOperations.FixedTimeEquals(providedBytes, expectedTokenBytes))
                {
                    await StreamingProxyService.WriteOpenAiErrorAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Forbidden: missing or invalid sidecar authentication token.",
                        "invalid_request_error",
                        "forbidden_caller",
                        context.RequestAborted);
                    return;
                }
            }

            await next();
        });
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        string normalized = host.Trim();
        return string.Equals(normalized, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "::1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "[::1]", StringComparison.OrdinalIgnoreCase);
    }
}
