using System.Net.Http.Headers;
using System.Text.Json;
using LLMesh.Models;
using LLMesh.Models.Dtos;

namespace LLMesh.Sidecar;

public sealed class SidecarClient(HttpClient httpClient, int controlPort, string? controlToken = null) : ISidecarClient
{
    private readonly string _peersUrl = $"http://127.0.0.1:{controlPort}/peers";
    private readonly string _loginUrl = $"http://127.0.0.1:{controlPort}/login";
    private readonly string _logoutUrl = $"http://127.0.0.1:{controlPort}/logout";

    public async Task<SidecarStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        using var request = new HttpRequestMessage(HttpMethod.Get, _peersUrl);
        if (!string.IsNullOrEmpty(controlToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", controlToken);

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        response.EnsureSuccessStatusCode();

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        SidecarPeersResponseDto? dto = await JsonSerializer.DeserializeAsync<SidecarPeersResponseDto>(
            stream,
            cancellationToken: timeoutCts.Token);

        if (dto == null)
            return new SidecarStatus();

        return DtoMappers.ToDomain(dto);
    }

    public async Task StartLoginInteractiveAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var request = new HttpRequestMessage(HttpMethod.Post, _loginUrl);
        if (!string.IsNullOrEmpty(controlToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", controlToken);

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        response.EnsureSuccessStatusCode();
    }

    public async Task LogoutAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var request = new HttpRequestMessage(HttpMethod.Post, _logoutUrl);
        if (!string.IsNullOrEmpty(controlToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", controlToken);

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        response.EnsureSuccessStatusCode();
    }
}
