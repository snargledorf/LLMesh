using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMesh.Discovery;
using LLMesh.Models;
using LLMesh.Models.Dtos;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace LLMesh.Routing;

public sealed class StreamingProxyService(
    HttpClient directHttpClient,
    HttpClient proxiedHttpClient,
    ILogger<StreamingProxyService> logger)
{
    private static readonly HashSet<string> AllowedInferencePaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "/chat/completions",
        "/completions",
        "/embeddings"
    };

    private static readonly HashSet<string> HopByHopHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "Te",
        "Trailers",
        "Transfer-Encoding",
        "Upgrade",
        "Host",
        "Content-Length"
    };

    public async Task ProxyGatewayInferenceAsync(
        HttpContext context,
        ModelCatalog catalog,
        string endpointPath,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedInferencePath(endpointPath))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                $"Route '/v1{endpointPath}' is not supported.",
                "invalid_request_error",
                "route_not_found",
                cancellationToken);
            return;
        }

        if (!IsJsonContentType(context.Request.ContentType))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status415UnsupportedMediaType,
                "Content-Type must be 'application/json'.",
                "invalid_request_error",
                "unsupported_media_type",
                cancellationToken);
            return;
        }

        (byte[] rawBody, JsonObject? jsonObject, string? requestedModel, string? parseError) =
            await ReadRequestBodyWithModelAsync(context.Request, cancellationToken);

        if (parseError != null || jsonObject == null || string.IsNullOrWhiteSpace(requestedModel))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                parseError ?? "Request body must include a non-empty 'model' field.",
                "invalid_request_error",
                "invalid_request",
                cancellationToken);
            return;
        }

        AggregatedModelEntry? target = catalog.ResolveModel(requestedModel);
        if (target == null)
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                $"The model '{requestedModel}' does not exist on any online node in the mesh.",
                "invalid_request_error",
                "model_not_found",
                cancellationToken);
            return;
        }

        byte[] forwardBody = RewriteModelIfNeeded(rawBody, jsonObject, requestedModel, target.UpstreamModelId);
        string targetUrl = target.IsLocal
            ? $"{target.BackendBaseUrl.TrimEnd('/')}{endpointPath}"
            : $"{target.RemoteNodeBaseUrl.TrimEnd('/')}/v1{endpointPath}";

        HttpClient client = target.IsLocal ? directHttpClient : proxiedHttpClient;
        using HttpRequestMessage upstreamRequest = BuildUpstreamRequest(
            context.Request,
            HttpMethod.Post,
            targetUrl,
            forwardBody,
            target.IsLocal ? target.BackendApiKey : null);

        await ForwardUnbufferedAsync(
            context,
            client,
            upstreamRequest,
            $"{target.Hostname} ({targetUrl})",
            cancellationToken);
    }

    public async Task ProxyInboundLocalAsync(
        HttpContext context,
        ModelCatalog catalog,
        string relativeV1Path,
        CancellationToken cancellationToken)
    {
        string normalizedPath = relativeV1Path.StartsWith('/') ? relativeV1Path : $"/{relativeV1Path}";
        if (!HttpMethods.IsPost(context.Request.Method) || !IsAllowedInferencePath(normalizedPath))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                $"Route '/v1{normalizedPath}' is not supported on this mesh node.",
                "invalid_request_error",
                "route_not_found",
                cancellationToken);
            return;
        }

        if (!IsJsonContentType(context.Request.ContentType))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status415UnsupportedMediaType,
                "Content-Type must be 'application/json'.",
                "invalid_request_error",
                "unsupported_media_type",
                cancellationToken);
            return;
        }

        (byte[] rawBody, JsonObject? jsonObject, string? requestedModel, string? parseError) =
            await ReadRequestBodyWithModelAsync(context.Request, cancellationToken);

        if (parseError != null || jsonObject == null || string.IsNullOrWhiteSpace(requestedModel))
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                parseError ?? "Request body must include a non-empty 'model' field.",
                "invalid_request_error",
                "invalid_request",
                cancellationToken);
            return;
        }

        BackendModel? localModel = catalog.ResolveLocalModel(requestedModel);
        if (localModel == null)
        {
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                $"The model '{requestedModel}' is not hosted on this local node.",
                "invalid_request_error",
                "model_not_found",
                cancellationToken);
            return;
        }

        byte[] forwardBody = RewriteModelIfNeeded(rawBody, jsonObject, requestedModel, localModel.Id);
        string targetUrl = $"{localModel.BackendBaseUrl.TrimEnd('/')}{normalizedPath}";

        using HttpRequestMessage upstreamRequest = BuildUpstreamRequest(
            context.Request,
            HttpMethod.Post,
            targetUrl,
            forwardBody,
            localModel.ApiKey);

        await ForwardUnbufferedAsync(
            context,
            directHttpClient,
            upstreamRequest,
            $"local:{localModel.BackendName} ({targetUrl})",
            cancellationToken);
    }

    public async Task ForwardUnbufferedAsync(
        HttpContext context,
        HttpClient client,
        HttpRequestMessage upstreamRequest,
        string targetLabel,
        CancellationToken cancellationToken)
    {
        IHttpResponseBodyFeature? responseBodyFeature = context.Features.Get<IHttpResponseBodyFeature>();
        responseBodyFeature?.DisableBuffering();

        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await client.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
        {
            logger.LogWarning(ex, "Upstream target {Target} is unreachable.", targetLabel);
            await WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                $"Upstream inference node '{targetLabel}' is currently unreachable.",
                "server_error",
                "upstream_unavailable",
                cancellationToken);
            return;
        }

        using (upstreamResponse)
        {
            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            CopyResponseHeaders(upstreamResponse, context.Response);

            await using Stream upstreamStream = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                while (true)
                {
                    int bytesRead = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (bytesRead == 0)
                        break;

                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Client disconnected mid-stream.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    public static async Task WriteOpenAiErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        string type,
        string code,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
            return;

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        OpenAiErrorResponseDto error = DtoMappers.CreateOpenAiError(message, type, code);
        await JsonSerializer.SerializeAsync(context.Response.Body, error, cancellationToken: cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);
    }

    private static async Task<(byte[] RawBody, JsonObject? JsonObject, string? Model, string? Error)> ReadRequestBodyWithModelAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await request.Body.CopyToAsync(memory, cancellationToken);
        byte[] rawBody = memory.ToArray();

        if (rawBody.Length == 0)
            return (rawBody, null, null, "Request body cannot be empty.");

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawBody);
        }
        catch (JsonException)
        {
            return (rawBody, null, null, "Request body is not valid JSON.");
        }

        if (node is not JsonObject jsonObject)
            return (rawBody, null, null, "Request body must be a JSON object.");

        if (!jsonObject.TryGetPropertyValue("model", out JsonNode? modelNode) ||
            modelNode is not JsonValue modelValue ||
            !modelValue.TryGetValue(out string? modelId) ||
            string.IsNullOrWhiteSpace(modelId))
            return (rawBody, jsonObject, null, "Request body must include a non-empty 'model' field.");

        return (rawBody, jsonObject, modelId, null);
    }

    private static byte[] RewriteModelIfNeeded(
        byte[] rawBody,
        JsonObject jsonObject,
        string requestedModel,
        string upstreamModelId)
    {
        if (string.Equals(requestedModel, upstreamModelId, StringComparison.Ordinal))
            return rawBody;

        jsonObject["model"] = upstreamModelId;
        return Encoding.UTF8.GetBytes(jsonObject.ToJsonString());
    }

    private static bool IsAllowedInferencePath(string path)
    {
        if (string.IsNullOrEmpty(path) ||
            path.Contains('\\') ||
            path.Contains("..", StringComparison.Ordinal) ||
            path.Contains('?') ||
            path.Contains('#'))
            return false;

        return AllowedInferencePaths.Contains(path);
    }

    private static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;

        if (!MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed))
            return false;

        return string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpRequestMessage BuildUpstreamRequest(
        HttpRequest incomingRequest,
        HttpMethod method,
        string targetUrl,
        byte[] body,
        string? apiKey)
    {
        var upstreamRequest = new HttpRequestMessage(method, targetUrl);
        string mediaType = string.IsNullOrWhiteSpace(incomingRequest.ContentType)
            ? "application/json"
            : incomingRequest.ContentType.Split(';')[0].Trim();

        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        upstreamRequest.Content = content;

        if (incomingRequest.Headers.TryGetValue("Accept", out StringValues acceptValues))
            upstreamRequest.Headers.TryAddWithoutValidation("Accept", acceptValues.ToArray());

        if (!string.IsNullOrWhiteSpace(apiKey))
            upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        return upstreamRequest;
    }

    private static void CopyResponseHeaders(HttpResponseMessage upstreamResponse, HttpResponse outgoingResponse)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in upstreamResponse.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key))
                continue;

            outgoingResponse.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (KeyValuePair<string, IEnumerable<string>> header in upstreamResponse.Content.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key))
                continue;

            outgoingResponse.Headers[header.Key] = header.Value.ToArray();
        }

        if (outgoingResponse.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            outgoingResponse.Headers.CacheControl = "no-cache";
    }
}
