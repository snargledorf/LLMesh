using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models;

namespace LLMesh.Discovery;

public sealed class LocalBackendPoller(HttpClient httpClient, ILogger<LocalBackendPoller> logger)
{
    private readonly ConcurrentDictionary<string, OllamaShowMetadata> _staticOllamaInfoCache =
        new ConcurrentDictionary<string, OllamaShowMetadata>(StringComparer.OrdinalIgnoreCase);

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
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);

            List<ParsedModelEntry> parsedModels = ParseModelsPayload(document.RootElement, backend, baseUrl);
            await EnrichModelMetadataAsync(parsedModels, backend, baseUrl, cancellationToken);

            List<BackendModel> models = parsedModels.Select(p => p.Model).ToList();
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

    private static List<ParsedModelEntry> ParseModelsPayload(
        JsonElement root,
        BackendConfig backend,
        string baseUrl)
    {
        var entries = new List<ParsedModelEntry>();
        if (root.ValueKind != JsonValueKind.Object)
            return entries;

        JsonElement listElement = default;
        bool foundList = root.TryGetProperty("data", out listElement) && listElement.ValueKind == JsonValueKind.Array;
        if (!foundList)
            foundList = root.TryGetProperty("models", out listElement) && listElement.ValueKind == JsonValueKind.Array;

        if (!foundList)
            return entries;

        foreach (JsonElement item in listElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string? id = TryReadNonEmptyString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                continue;

            long created = 0;
            if (item.TryGetProperty("created", out JsonElement createdProp) &&
                createdProp.ValueKind == JsonValueKind.Number &&
                createdProp.TryGetInt64(out long parsedCreated))
                created = parsedCreated;

            string? name = TryReadNonEmptyString(item, "name");
            string? description = TryReadNonEmptyString(item, "description");
            string? ownedBy = TryReadNonEmptyString(item, "owned_by");
            (int? contextLength, bool onlyTrainContext) = ExtractContextLength(item);
            int? maxCompletionTokens = ExtractMaxCompletionTokens(item);
            ModalityInfo? modality = ExtractModality(item);

            var model = new BackendModel
            {
                Id = id,
                Name = name,
                Description = description,
                BackendName = backend.Name,
                BackendBaseUrl = baseUrl,
                ApiKey = backend.ApiKey,
                Created = created,
                ContextLength = contextLength,
                MaxCompletionTokens = maxCompletionTokens
            };

            if (modality != null)
                ApplyModality(model, modality);

            entries.Add(new ParsedModelEntry
            {
                Model = model,
                OwnedBy = ownedBy,
                OnlyTrainContext = onlyTrainContext,
                HasModality = modality != null
            });
        }

        return entries;
    }

    private async Task EnrichModelMetadataAsync(
        List<ParsedModelEntry> parsedModels,
        BackendConfig backend,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        if (parsedModels.Count == 0 || !TryGetNativeRootUrl(baseUrl, out string rootUrl))
            return;

        bool needsEnrichment = parsedModels.Any(p => !p.Model.ContextLength.HasValue || p.OnlyTrainContext || !p.HasModality);
        if (!needsEnrichment)
            return;

        if (parsedModels.Any(p => !p.Model.ContextLength.HasValue || !p.HasModality))
            await TryEnrichFromLmStudioAsync(parsedModels, rootUrl, backend.ApiKey, cancellationToken);

        bool looksLikeLlamaCpp =
            parsedModels.Any(p => string.Equals(p.OwnedBy, "llamacpp", StringComparison.OrdinalIgnoreCase)) ||
            parsedModels.Any(p => p.OnlyTrainContext) ||
            backend.Name.Contains("llama.cpp", StringComparison.OrdinalIgnoreCase) ||
            backend.Name.Contains("llama-server", StringComparison.OrdinalIgnoreCase);

        if (looksLikeLlamaCpp && parsedModels.Any(p => !p.Model.ContextLength.HasValue || p.OnlyTrainContext || !p.HasModality))
            await TryEnrichFromLlamaCppPropsAsync(parsedModels, rootUrl, backend.ApiKey, cancellationToken);

        if (parsedModels.Any(p => !p.Model.ContextLength.HasValue || !p.HasModality))
        {
            bool ollamaConfirmed = false;
            if (parsedModels.Any(p => !p.Model.ContextLength.HasValue))
                ollamaConfirmed = await TryEnrichFromOllamaPsAsync(parsedModels, rootUrl, backend.ApiKey, cancellationToken);

            bool looksLikeOllama =
                ollamaConfirmed ||
                parsedModels.Any(p => string.Equals(p.OwnedBy, "library", StringComparison.OrdinalIgnoreCase)) ||
                backend.Name.Contains("ollama", StringComparison.OrdinalIgnoreCase);

            if (looksLikeOllama && parsedModels.Any(p => !p.Model.ContextLength.HasValue || !p.HasModality))
                await TryEnrichFromOllamaShowAsync(parsedModels, rootUrl, backend.ApiKey, cancellationToken);
        }
    }

    private async Task TryEnrichFromLmStudioAsync(
        List<ParsedModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument? doc = await GetJsonAsync($"{rootUrl}/api/v1/models", apiKey, cancellationToken)
                ?? await GetJsonAsync($"{rootUrl}/api/v0/models", apiKey, cancellationToken);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            JsonElement listElement = default;
            bool foundList = doc.RootElement.TryGetProperty("models", out listElement) && listElement.ValueKind == JsonValueKind.Array;
            if (!foundList)
                foundList = doc.RootElement.TryGetProperty("data", out listElement) && listElement.ValueKind == JsonValueKind.Array;

            if (!foundList)
                return;

            var contextById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var modalityById = new Dictionary<string, ModalityInfo>(StringComparer.OrdinalIgnoreCase);
            var nameById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement item in listElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string? key = TryReadNonEmptyString(item, "key");
                string? id = TryReadNonEmptyString(item, "id");
                string? displayName = TryReadNonEmptyString(item, "display_name");
                int? baseCtx = TryReadPositiveIntProperty(item, "loaded_context_length")
                    ?? TryReadPositiveIntProperty(item, "max_context_length");
                ModalityInfo? modality = ExtractModality(item);

                int? firstLoadedCtx = null;
                var loadedInstances = new List<(string? InstanceId, int? ContextLength)>();
                if (item.TryGetProperty("loaded_instances", out JsonElement instancesElement) &&
                    instancesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement instance in instancesElement.EnumerateArray())
                    {
                        if (instance.ValueKind != JsonValueKind.Object)
                            continue;

                        string? instanceId = TryReadNonEmptyString(instance, "id");
                        int? instanceCtx = null;
                        if (instance.TryGetProperty("config", out JsonElement configElement) &&
                            configElement.ValueKind == JsonValueKind.Object)
                            instanceCtx = TryReadPositiveIntProperty(configElement, "context_length");

                        if (!firstLoadedCtx.HasValue && instanceCtx.HasValue)
                            firstLoadedCtx = instanceCtx.Value;

                        loadedInstances.Add((instanceId, instanceCtx));
                    }
                }

                int? primaryCtx = firstLoadedCtx ?? baseCtx;
                if (!string.IsNullOrWhiteSpace(key))
                    RegisterLmStudioMetadata(key, primaryCtx, modality, displayName, contextById, modalityById, nameById);

                if (!string.IsNullOrWhiteSpace(id))
                    RegisterLmStudioMetadata(id, primaryCtx, modality, displayName, contextById, modalityById, nameById);

                foreach ((string? instanceId, int? instanceCtx) in loadedInstances)
                {
                    if (!string.IsNullOrWhiteSpace(instanceId))
                        RegisterLmStudioMetadata(instanceId, instanceCtx ?? baseCtx, modality, displayName, contextById, modalityById, nameById);
                }
            }

            foreach (ParsedModelEntry entry in parsedModels)
            {
                if (!entry.Model.ContextLength.HasValue && contextById.TryGetValue(entry.Model.Id, out int ctx))
                {
                    entry.Model.ContextLength = ctx;
                    entry.OnlyTrainContext = false;
                }

                if (!entry.HasModality && modalityById.TryGetValue(entry.Model.Id, out ModalityInfo? modality))
                {
                    ApplyModality(entry.Model, modality);
                    entry.HasModality = true;
                }

                if (string.IsNullOrWhiteSpace(entry.Model.Name) && nameById.TryGetValue(entry.Model.Id, out string? name))
                    entry.Model.Name = name;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "LM Studio native metadata probe failed at {RootUrl}.", rootUrl);
        }
    }

    private static void RegisterLmStudioMetadata(
        string identifier,
        int? contextLength,
        ModalityInfo? modality,
        string? displayName,
        Dictionary<string, int> contextById,
        Dictionary<string, ModalityInfo> modalityById,
        Dictionary<string, string> nameById)
    {
        if (contextLength.HasValue)
            contextById[identifier] = contextLength.Value;

        if (modality != null)
            modalityById[identifier] = modality;

        if (!string.IsNullOrWhiteSpace(displayName))
            nameById[identifier] = displayName;
    }

    private async Task TryEnrichFromLlamaCppPropsAsync(
        List<ParsedModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument? doc = await GetJsonAsync($"{rootUrl}/props", apiKey, cancellationToken);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            int? activeCtx = null;
            if (doc.RootElement.TryGetProperty("default_generation_settings", out JsonElement settings) &&
                settings.ValueKind == JsonValueKind.Object)
                activeCtx = TryReadPositiveIntProperty(settings, "n_ctx");

            ModalityInfo? propsModality = null;
            if (doc.RootElement.TryGetProperty("modalities", out JsonElement modalitiesElement) &&
                modalitiesElement.ValueKind == JsonValueKind.Object)
                propsModality = ParseModalityFlagsObject(modalitiesElement);

            foreach (ParsedModelEntry entry in parsedModels)
            {
                if (activeCtx.HasValue && (!entry.Model.ContextLength.HasValue || entry.OnlyTrainContext))
                {
                    entry.Model.ContextLength = activeCtx.Value;
                    entry.OnlyTrainContext = false;
                }

                if (propsModality != null && !entry.HasModality)
                {
                    ApplyModality(entry.Model, propsModality);
                    entry.HasModality = true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "llama.cpp /props probe failed at {RootUrl}.", rootUrl);
        }
    }

    private async Task<bool> TryEnrichFromOllamaPsAsync(
        List<ParsedModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument? doc = await GetJsonAsync($"{rootUrl}/api/ps", apiKey, cancellationToken);
            if (doc == null || !doc.RootElement.TryGetProperty("models", out JsonElement modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
                return false;

            var contextById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in modelsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                int? ctx = TryReadPositiveIntProperty(item, "context_length");
                if (!ctx.HasValue)
                    continue;

                string? name = TryReadNonEmptyString(item, "name");
                string? model = TryReadNonEmptyString(item, "model");
                if (!string.IsNullOrWhiteSpace(name))
                    contextById[name] = ctx.Value;
                if (!string.IsNullOrWhiteSpace(model))
                    contextById[model] = ctx.Value;
            }

            foreach (ParsedModelEntry entry in parsedModels)
            {
                if (!entry.Model.ContextLength.HasValue && contextById.TryGetValue(entry.Model.Id, out int ctx))
                {
                    entry.Model.ContextLength = ctx;
                    entry.OnlyTrainContext = false;
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Ollama /api/ps probe failed at {RootUrl}.", rootUrl);
            return false;
        }
    }

    private async Task TryEnrichFromOllamaShowAsync(
        List<ParsedModelEntry> parsedModels,
        string rootUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        List<ParsedModelEntry> targets = parsedModels
            .Where(p => !p.Model.ContextLength.HasValue || !p.HasModality)
            .ToList();

        if (targets.Count == 0)
            return;

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = new List<Task>(targets.Count);

        foreach (ParsedModelEntry entry in targets)
        {
            tasks.Add(Task.Run(async () =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    string cacheKey = $"{rootUrl}|{entry.Model.Id}";
                    if (_staticOllamaInfoCache.TryGetValue(cacheKey, out OllamaShowMetadata? cachedInfo))
                    {
                        ApplyOllamaMetadata(entry, cachedInfo);
                        return;
                    }

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

                    using var request = new HttpRequestMessage(HttpMethod.Post, $"{rootUrl}/api/show");
                    if (!string.IsNullOrWhiteSpace(apiKey))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                    string payload = JsonSerializer.Serialize(new { model = entry.Model.Id });
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                    using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
                    if (!response.IsSuccessStatusCode)
                        return;

                    await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
                    using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
                    int? parsedCtx = ParseOllamaShowContextLength(doc.RootElement);
                    ModalityInfo? parsedModality = ParseOllamaShowModality(doc.RootElement);

                    var info = new OllamaShowMetadata
                    {
                        ContextLength = parsedCtx,
                        Modality = parsedModality?.Modality,
                        InputModalities = parsedModality?.InputModalities,
                        OutputModalities = parsedModality?.OutputModalities
                    };
                    _staticOllamaInfoCache[cacheKey] = info;
                    ApplyOllamaMetadata(entry, info);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Ollama /api/show probe failed for {Model} at {RootUrl}.", entry.Model.Id, rootUrl);
                }
                finally
                {
                    throttle.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);
    }

    private static void ApplyOllamaMetadata(ParsedModelEntry entry, OllamaShowMetadata info)
    {
        if (!entry.Model.ContextLength.HasValue && info.ContextLength.HasValue)
        {
            entry.Model.ContextLength = info.ContextLength.Value;
            entry.OnlyTrainContext = false;
        }

        if (!entry.HasModality && !string.IsNullOrWhiteSpace(info.Modality))
        {
            entry.Model.Modality = info.Modality;
            entry.Model.InputModalities = info.InputModalities != null ? new List<string>(info.InputModalities) : null;
            entry.Model.OutputModalities = info.OutputModalities != null ? new List<string>(info.OutputModalities) : null;
            entry.HasModality = true;
        }
    }

    private static void ApplyModality(BackendModel model, ModalityInfo modality)
    {
        model.Modality = modality.Modality;
        model.InputModalities = new List<string>(modality.InputModalities);
        model.OutputModalities = new List<string>(modality.OutputModalities);
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, string? apiKey, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
            return null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
    }

    private static (int? ContextLength, bool OnlyTrainContext) ExtractContextLength(JsonElement item)
    {
        int? loadedCtx = TryReadPositiveIntProperty(item, "loaded_context_length");
        if (loadedCtx.HasValue)
            return (loadedCtx.Value, false);

        int? contextLength = TryReadPositiveIntProperty(item, "context_length");
        if (contextLength.HasValue)
            return (contextLength.Value, false);

        if (item.TryGetProperty("top_provider", out JsonElement topProvider) &&
            topProvider.ValueKind == JsonValueKind.Object)
        {
            int? providerCtx = TryReadPositiveIntProperty(topProvider, "context_length");
            if (providerCtx.HasValue)
                return (providerCtx.Value, false);
        }

        int? maxModelLen = TryReadPositiveIntProperty(item, "max_model_len");
        if (maxModelLen.HasValue)
            return (maxModelLen.Value, false);

        int? maxContextLength = TryReadPositiveIntProperty(item, "max_context_length");
        if (maxContextLength.HasValue)
            return (maxContextLength.Value, false);

        int? contextWindow = TryReadPositiveIntProperty(item, "context_window");
        if (contextWindow.HasValue)
            return (contextWindow.Value, false);

        int? nCtx = TryReadPositiveIntProperty(item, "n_ctx");
        if (nCtx.HasValue)
            return (nCtx.Value, false);

        if (item.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object)
        {
            int? metaCtx = TryReadPositiveIntProperty(meta, "n_ctx");
            if (metaCtx.HasValue)
                return (metaCtx.Value, false);

            int? metaTrainCtx = TryReadPositiveIntProperty(meta, "n_ctx_train");
            if (metaTrainCtx.HasValue)
                return (metaTrainCtx.Value, true);
        }

        return (null, false);
    }

    private static int? ExtractMaxCompletionTokens(JsonElement item)
    {
        int? direct = TryReadPositiveIntProperty(item, "max_completion_tokens");
        if (direct.HasValue)
            return direct.Value;

        if (item.TryGetProperty("top_provider", out JsonElement topProvider) &&
            topProvider.ValueKind == JsonValueKind.Object)
            return TryReadPositiveIntProperty(topProvider, "max_completion_tokens");

        return null;
    }

    private static ModalityInfo? ExtractModality(JsonElement item)
    {
        if (item.TryGetProperty("architecture", out JsonElement architecture) &&
            architecture.ValueKind == JsonValueKind.Object)
        {
            ModalityInfo? fromArch = ParseStructuredModality(architecture);
            if (fromArch != null)
                return fromArch;
        }

        ModalityInfo? fromTopLevel = ParseStructuredModality(item);
        if (fromTopLevel != null)
            return fromTopLevel;

        if (item.TryGetProperty("modalities", out JsonElement modalities) &&
            modalities.ValueKind == JsonValueKind.Object)
            return ParseModalityFlagsObject(modalities);

        if (item.TryGetProperty("meta", out JsonElement meta) &&
            meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("modalities", out JsonElement metaModalities) &&
            metaModalities.ValueKind == JsonValueKind.Object)
            return ParseModalityFlagsObject(metaModalities);

        string? type = TryReadNonEmptyString(item, "type");
        if (item.TryGetProperty("capabilities", out JsonElement capabilities))
        {
            if (capabilities.ValueKind == JsonValueKind.Object && HasAnyModalityFlag(capabilities))
            {
                ModalityInfo fromCaps = ParseModalityFlagsObject(capabilities);
                if (string.Equals(type, "vlm", StringComparison.OrdinalIgnoreCase))
                    AddUnique(fromCaps.InputModalities, "image");

                if (string.Equals(type, "embeddings", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(type, "embedding", StringComparison.OrdinalIgnoreCase))
                    fromCaps.OutputModalities = new List<string> { "embeddings" };

                return BuildModalityInfo(fromCaps.InputModalities, fromCaps.OutputModalities);
            }

            if (capabilities.ValueKind == JsonValueKind.Array)
                return ParseCapabilitiesArray(capabilities);
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            if (string.Equals(type, "vlm", StringComparison.OrdinalIgnoreCase))
                return BuildModalityInfo(new List<string> { "text", "image" }, new List<string> { "text" });

            if (string.Equals(type, "embeddings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "embedding", StringComparison.OrdinalIgnoreCase))
                return BuildModalityInfo(new List<string> { "text" }, new List<string> { "embeddings" });

            if (string.Equals(type, "llm", StringComparison.OrdinalIgnoreCase))
                return BuildModalityInfo(new List<string> { "text" }, new List<string> { "text" });
        }

        return null;
    }

    private static bool HasAnyModalityFlag(JsonElement obj)
    {
        return obj.TryGetProperty("vision", out _) ||
            obj.TryGetProperty("image", out _) ||
            obj.TryGetProperty("audio", out _) ||
            obj.TryGetProperty("video", out _) ||
            obj.TryGetProperty("file", out _);
    }

    private static ModalityInfo? ParseStructuredModality(JsonElement obj)
    {
        List<string>? inputs = TryReadStringArray(obj, "input_modalities");
        List<string>? outputs = TryReadStringArray(obj, "output_modalities");
        string? rawModality = TryReadNonEmptyString(obj, "modality");

        if (inputs == null && outputs == null && string.IsNullOrWhiteSpace(rawModality))
            return null;

        if (!string.IsNullOrWhiteSpace(rawModality) && rawModality.Contains("->", StringComparison.Ordinal))
        {
            string[] sides = rawModality.Split("->", 2, StringSplitOptions.TrimEntries);
            if (inputs == null && sides.Length >= 1)
                inputs = SplitModalitySide(sides[0]);
            if (outputs == null && sides.Length >= 2)
                outputs = SplitModalitySide(sides[1]);
        }

        List<string> normalizedInputs = NormalizeModalities(inputs, "text");
        List<string> normalizedOutputs = NormalizeModalities(outputs, "text");
        string resolvedModality = !string.IsNullOrWhiteSpace(rawModality)
            ? rawModality.Trim().ToLowerInvariant()
            : $"{string.Join('+', normalizedInputs)}->{string.Join('+', normalizedOutputs)}";

        return new ModalityInfo
        {
            Modality = resolvedModality,
            InputModalities = normalizedInputs,
            OutputModalities = normalizedOutputs
        };
    }

    private static ModalityInfo ParseModalityFlagsObject(JsonElement obj)
    {
        var inputs = new List<string> { "text" };
        var outputs = new List<string> { "text" };

        if (IsTrueFlag(obj, "vision") || IsTrueFlag(obj, "image"))
            AddUnique(inputs, "image");
        if (IsTrueFlag(obj, "audio"))
            AddUnique(inputs, "audio");
        if (IsTrueFlag(obj, "video"))
            AddUnique(inputs, "video");
        if (IsTrueFlag(obj, "file"))
            AddUnique(inputs, "file");

        return BuildModalityInfo(inputs, outputs);
    }

    private static ModalityInfo ParseCapabilitiesArray(JsonElement array)
    {
        var inputs = new List<string> { "text" };
        bool hasCompletion = false;
        bool hasEmbedding = false;

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;

            string cap = (item.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (cap == "vision" || cap == "image")
                AddUnique(inputs, "image");
            else if (cap == "audio")
                AddUnique(inputs, "audio");
            else if (cap == "video")
                AddUnique(inputs, "video");
            else if (cap == "completion" || cap == "chat")
                hasCompletion = true;
            else if (cap == "embedding" || cap == "embeddings")
                hasEmbedding = true;
        }

        List<string> outputs = hasEmbedding && !hasCompletion
            ? new List<string> { "embeddings" }
            : new List<string> { "text" };

        return BuildModalityInfo(inputs, outputs);
    }

    private static ModalityInfo? ParseOllamaShowModality(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("capabilities", out JsonElement capabilities) &&
            capabilities.ValueKind == JsonValueKind.Array)
            return ParseCapabilitiesArray(capabilities);

        if (root.TryGetProperty("model_info", out JsonElement modelInfo) &&
            modelInfo.ValueKind == JsonValueKind.Object)
        {
            var inputs = new List<string> { "text" };
            bool detectedMultimodal = false;

            foreach (JsonProperty property in modelInfo.EnumerateObject())
            {
                string key = property.Name.ToLowerInvariant();
                if (key.Contains(".vision.", StringComparison.Ordinal) ||
                    key.StartsWith("clip.", StringComparison.Ordinal) ||
                    key == "projector_type")
                {
                    AddUnique(inputs, "image");
                    detectedMultimodal = true;
                }
                else if (key.Contains(".audio.", StringComparison.Ordinal))
                {
                    AddUnique(inputs, "audio");
                    detectedMultimodal = true;
                }
            }

            if (detectedMultimodal)
                return BuildModalityInfo(inputs, new List<string> { "text" });

            return BuildModalityInfo(new List<string> { "text" }, new List<string> { "text" });
        }

        return null;
    }

    private static ModalityInfo BuildModalityInfo(List<string> inputs, List<string> outputs)
    {
        List<string> normalizedInputs = NormalizeModalities(inputs, "text");
        List<string> normalizedOutputs = NormalizeModalities(outputs, "text");

        return new ModalityInfo
        {
            Modality = $"{string.Join('+', normalizedInputs)}->{string.Join('+', normalizedOutputs)}",
            InputModalities = normalizedInputs,
            OutputModalities = normalizedOutputs
        };
    }

    private static List<string> SplitModalitySide(string side)
    {
        var result = new List<string>();
        foreach (string token in side.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            AddUnique(result, token.ToLowerInvariant());

        return result;
    }

    private static List<string> NormalizeModalities(List<string>? values, string fallback)
    {
        var normalized = new List<string>();
        if (values != null)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    AddUnique(normalized, value.Trim().ToLowerInvariant());
            }
        }

        if (normalized.Count == 0)
            normalized.Add(fallback);

        return normalized;
    }

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase))
            list.Add(value);
    }

    private static bool IsTrueFlag(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;
    }

    private static List<string>? TryReadStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        foreach (JsonElement item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    AddUnique(list, value.Trim().ToLowerInvariant());
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static int? ParseOllamaShowContextLength(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("parameters", out JsonElement parametersElement) &&
            parametersElement.ValueKind == JsonValueKind.String)
        {
            string? parameters = parametersElement.GetString();
            if (!string.IsNullOrWhiteSpace(parameters))
            {
                foreach (string rawLine in parameters.Split('\n'))
                {
                    string line = rawLine.Trim();
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 &&
                        string.Equals(parts[0], "num_ctx", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numCtx) &&
                        numCtx > 0)
                        return numCtx;
                }
            }
        }

        if (root.TryGetProperty("model_info", out JsonElement modelInfo) &&
            modelInfo.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in modelInfo.EnumerateObject())
            {
                bool isContextKey =
                    string.Equals(property.Name, "context_length", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase);

                if (isContextKey && TryReadPositiveInt(property.Value, out int infoCtx))
                    return infoCtx;
            }
        }

        return null;
    }

    private static bool TryGetNativeRootUrl(string baseUrl, out string rootUrl)
    {
        rootUrl = string.Empty;
        if (!baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return false;

        if (baseUrl.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            return false;

        rootUrl = baseUrl[..^3].TrimEnd('/');
        return !string.IsNullOrWhiteSpace(rootUrl);
    }

    private static string? TryReadNonEmptyString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static int? TryReadPositiveIntProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && TryReadPositiveInt(prop, out int value))
            return value;

        return null;
    }

    private static bool TryReadPositiveInt(JsonElement element, out int value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt32(out value) && value > 0;

        if (element.ValueKind == JsonValueKind.String)
        {
            string? text = element.GetString();
            return !string.IsNullOrWhiteSpace(text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                value > 0;
        }

        return false;
    }

    private sealed class ModalityInfo
    {
        public string Modality { get; set; } = string.Empty;
        public List<string> InputModalities { get; set; } = new List<string>();
        public List<string> OutputModalities { get; set; } = new List<string>();
    }

    private sealed class OllamaShowMetadata
    {
        public int? ContextLength { get; set; }
        public string? Modality { get; set; }
        public List<string>? InputModalities { get; set; }
        public List<string>? OutputModalities { get; set; }
    }

    private sealed class ParsedModelEntry
    {
        public BackendModel Model { get; set; } = new BackendModel();
        public string? OwnedBy { get; set; }
        public bool OnlyTrainContext { get; set; }
        public bool HasModality { get; set; }
    }
}
