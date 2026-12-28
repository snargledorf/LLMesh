using System.Net.Http.Headers;
using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models;
using LLMesh.Models.Dtos;

namespace LLMesh.Discovery;

public sealed class LocalBackendPoller(HttpClient httpClient, ILogger<LocalBackendPoller> logger)
{
    public async Task<(List<string> OnlineBackends, List<BackendModel> Models)> PollAsync(
        IReadOnlyList<BackendConfig> backends,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task<(bool Online, string Name, List<BackendModel> Models)>>(backends.Count);
        foreach (BackendConfig backend in backends)
        {
            if (!backend.Enabled || string.IsNullOrWhiteSpace(backend.BaseUrl))
                continue;

            tasks.Add(PollSingleBackendAsync(backend, cancellationToken));
        }

        (bool Online, string Name, List<BackendModel> Models)[] results = await Task.WhenAll(tasks);

        var onlineBackends = new List<string>();
        var models = new List<BackendModel>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((bool Online, string Name, List<BackendModel> Models) result in results)
        {
            if (!result.Online)
                continue;

            onlineBackends.Add(result.Name);
            foreach (BackendModel model in result.Models)
            {
                if (seenIds.Add(model.Id))
                    models.Add(model);
            }
        }

        return (onlineBackends, models);
    }

    private async Task<(bool Online, string Name, List<BackendModel> Models)> PollSingleBackendAsync(
        BackendConfig backend,
        CancellationToken cancellationToken)
    {
        string baseUrl = backend.BaseUrl.TrimEnd('/');
        string modelsUrl = $"{baseUrl}/models";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var request = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
            if (!string.IsNullOrWhiteSpace(backend.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", backend.ApiKey);

            using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Backend {Name} ({Url}) returned {StatusCode}", backend.Name, modelsUrl, response.StatusCode);
                return (false, backend.Name, new List<BackendModel>());
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            OpenAiModelsResponseDto? dto = await JsonSerializer.DeserializeAsync<OpenAiModelsResponseDto>(
                stream,
                cancellationToken: timeoutCts.Token);

            var models = new List<BackendModel>();
            if (dto?.Data != null)
            {
                foreach (OpenAiModelDto modelDto in dto.Data)
                {
                    if (string.IsNullOrWhiteSpace(modelDto.Id))
                        continue;

                    models.Add(new BackendModel
                    {
                        Id = modelDto.Id,
                        BackendName = backend.Name,
                        BackendBaseUrl = baseUrl,
                        ApiKey = backend.ApiKey,
                        Created = modelDto.Created
                    });
                }
            }

            return (true, backend.Name, models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Local backend {Name} at {Url} is unreachable.", backend.Name, modelsUrl);
            return (false, backend.Name, new List<BackendModel>());
        }
    }
}
