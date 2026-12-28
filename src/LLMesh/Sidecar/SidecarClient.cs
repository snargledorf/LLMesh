using System.Text.Json;
using LLMesh.Models;
using LLMesh.Models.Dtos;

namespace LLMesh.Sidecar;

public sealed class SidecarClient(HttpClient httpClient, int controlPort) : ISidecarClient
{
    private readonly string _peersUrl = $"http://127.0.0.1:{controlPort}/peers";

    public async Task<SidecarStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await httpClient.GetAsync(_peersUrl, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        SidecarPeersResponseDto? dto = await JsonSerializer.DeserializeAsync<SidecarPeersResponseDto>(
            stream,
            cancellationToken: cancellationToken);

        if (dto == null)
            return new SidecarStatus();

        return DtoMappers.ToDomain(dto);
    }
}
