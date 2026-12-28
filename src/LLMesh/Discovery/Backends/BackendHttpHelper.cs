using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LLMesh.Discovery.Backends;

public static class BackendHttpHelper
{
    public static async Task<JsonDocument?> GetJsonAsync(
        HttpClient httpClient,
        string url,
        string? apiKey,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
            return null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
    }

    public static async Task<JsonDocument?> PostJsonAsync<TPayload>(
        HttpClient httpClient,
        string url,
        TPayload payload,
        string? apiKey,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        string json = JsonSerializer.Serialize(payload);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
            return null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
    }
}
