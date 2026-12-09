using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Manages LLM model discovery, resolution, loading, unloading, and endpoint normalization.
/// Owns the shared HttpClient used by all LLM HTTP operations.
/// </summary>
public class LlmModelManager
{
    internal static readonly HttpClient HttpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    public static bool IsLlamaCppProvider => LlmProviders.IsLlamaCpp(AppSettings.Current.LlmProvider);

    private const string ModelCatalogCacheFileName = "llm-model-catalogs.json";
    private static readonly object _catalogCacheLock = new();
    private static readonly SemaphoreSlim _catalogFetchLock = new(1, 1);
    private static string? _catalogCachePath;
    private static Dictionary<string, List<LlmModelInfo>>? _catalogCache;

    private static readonly string[] VisionModelHints =
    {
        "vision", "llava", "vlm", "moondream", "minicpm-v", "internvl", "qwen-vl", "qwen2-vl",
        "qwen2.5-vl", "qvq", "pixtral", "phi-3.5-vision", "paligemma", "smolvlm", "janus", "omni"
    };

    // ─── Endpoint Normalization ──────────────────────────────────────

    public static string GetServerBaseUrl(string apiUrl)
    {
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri))
            return $"{uri.Scheme}://{uri.Host}:{uri.Port}";
        return "http://localhost:1234";
    }

    /// <summary>
    /// Returns a safe OpenAI-compatible chat completions endpoint.
    /// If a native chat endpoint (/api/v1/chat) or responses endpoint (/v1/responses) is provided,
    /// this maps it to /v1/chat/completions.
    /// </summary>
    public static string GetCompletionsApiUrl(string? preferredApiUrl, string? chatApiUrl = null)
    {
        string candidate = !string.IsNullOrWhiteSpace(preferredApiUrl)
            ? preferredApiUrl!.Trim()
            : (chatApiUrl ?? "").Trim();

        if (string.IsNullOrWhiteSpace(candidate))
            return "http://localhost:1234/v1/chat/completions";

        bool isNativeChat = candidate.Contains("/api/v1/chat", StringComparison.OrdinalIgnoreCase) &&
                            !candidate.Contains("/completions", StringComparison.OrdinalIgnoreCase);
        if (isNativeChat)
        {
            string baseUrl = GetServerBaseUrl(candidate).TrimEnd('/');
            return $"{baseUrl}/v1/chat/completions";
        }

        bool isResponsesApi = candidate.Contains("/v1/responses", StringComparison.OrdinalIgnoreCase) ||
                              candidate.EndsWith("/responses", StringComparison.OrdinalIgnoreCase);
        if (isResponsesApi)
        {
            string baseUrl = GetServerBaseUrl(candidate).TrimEnd('/');
            return $"{baseUrl}/v1/chat/completions";
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            string path = uri.AbsolutePath.Trim();
            string normalizedPath = path.TrimEnd('/');
            if (string.IsNullOrEmpty(path) || path == "/")
                return $"{uri.Scheme}://{uri.Host}:{uri.Port}/v1/chat/completions";
            if (normalizedPath.Equals("/v1", StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Host}:{uri.Port}/v1/chat/completions";
            if (normalizedPath.Equals("/v1/responses", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Equals("/responses", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Equals("/api/v1/responses", StringComparison.OrdinalIgnoreCase))
            {
                return $"{uri.Scheme}://{uri.Host}:{uri.Port}/v1/chat/completions";
            }
        }

        return candidate;
    }

    // ─── Model Discovery ─────────────────────────────────────────────

    /// <summary>
    /// Uses the saved catalog when available, fetching from the selected provider when missing or explicitly refreshed.
    /// </summary>
    public async Task<LlmModelCatalog> GetModelCatalogAsync(
        string apiUrl,
        CancellationToken cancellationToken = default,
        string? provider = null,
        bool forceRefresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string baseUrl = GetServerBaseUrl(apiUrl).TrimEnd('/');
        bool isLlamaCpp = LlmProviders.IsLlamaCpp(provider ?? AppSettings.Current.LlmProvider);
        string providerName = isLlamaCpp ? LlmProviders.LlamaCpp : LlmProviders.LmStudio;
        string cacheKey = BuildCatalogCacheKey(providerName, baseUrl);

        if (!forceRefresh && TryGetCachedCatalog(cacheKey, out var cached))
            return cached;

        await _catalogFetchLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && TryGetCachedCatalog(cacheKey, out cached))
                return cached;

            var catalog = await FetchModelCatalogAsync(baseUrl, isLlamaCpp, cancellationToken);
            if (catalog.AvailableModels.Count > 0)
                SaveCachedCatalog(cacheKey, catalog);

            return catalog;
        }
        finally
        {
            _catalogFetchLock.Release();
        }
    }

    /// <summary>
    /// Returns the persisted catalog for the given endpoint/provider without touching the network.
    /// Returns an empty catalog when nothing has been fetched yet (or the cache file is missing).
    /// </summary>
    public static LlmModelCatalog GetCachedCatalog(string apiUrl, string? provider = null)
    {
        string baseUrl = GetServerBaseUrl(apiUrl).TrimEnd('/');
        bool isLlamaCpp = LlmProviders.IsLlamaCpp(provider ?? AppSettings.Current.LlmProvider);
        string providerName = isLlamaCpp ? LlmProviders.LlamaCpp : LlmProviders.LmStudio;
        string cacheKey = BuildCatalogCacheKey(providerName, baseUrl);

        if (TryGetCachedCatalog(cacheKey, out var cached))
            return cached;

        return new LlmModelCatalog();
    }

    private async Task<LlmModelCatalog> FetchModelCatalogAsync(string baseUrl, bool isLlamaCpp, CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, LlmModelInfo>(StringComparer.OrdinalIgnoreCase);
        void Merge(List<LlmModelInfo> source)
        {
            foreach (var model in source)
            {
                if (string.IsNullOrWhiteSpace(model.Id))
                    continue;

                if (!merged.TryGetValue(model.Id, out var existing))
                {
                    merged[model.Id] = new LlmModelInfo
                    {
                        Id = model.Id,
                        IsLoaded = model.IsLoaded,
                        IsVision = model.IsVision,
                        LoadedInstanceIds = new List<string>(model.LoadedInstanceIds)
                    };
                }
                else
                {
                    existing.IsLoaded |= model.IsLoaded;
                    existing.IsVision |= model.IsVision;
                    foreach (var instanceId in model.LoadedInstanceIds)
                    {
                        if (!existing.LoadedInstanceIds.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
                            existing.LoadedInstanceIds.Add(instanceId);
                    }
                }
            }
        }

        if (isLlamaCpp)
        {
            // llama-server serves the model chosen at process startup and reports it here.
            Merge(await TryGetModelsFromEndpointAsync($"{baseUrl}/v1/models", assumeLoaded: true, cancellationToken));
        }
        else
        {
            // LM Studio native endpoints (downloaded + loaded state)
            Merge(await TryGetModelsFromEndpointAsync($"{baseUrl}/api/v0/models", assumeLoaded: false, cancellationToken));
            Merge(await TryGetModelsFromEndpointAsync($"{baseUrl}/api/v1/models", assumeLoaded: false, cancellationToken));
            // OpenAI-compatible endpoint (do NOT assume loaded state).
            Merge(await TryGetModelsFromEndpointAsync($"{baseUrl}/v1/models", assumeLoaded: false, cancellationToken));
        }

        var list = merged.Values
            .OrderByDescending(m => m.IsLoaded)
            .ThenByDescending(m => m.IsVision)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new LlmModelCatalog { AvailableModels = list };
    }

    // Conventional endpoints the settings page rewrites to when the provider is switched.
    public const string DefaultLmStudioEndpoint = "http://localhost:1234/v1/chat/completions";
    public const string DefaultLlamaCppEndpoint = "http://localhost:8080/v1/chat/completions";

    /// <summary>
    /// The endpoint a given provider should be probed at. Settings hold ONE url that follows the
    /// selected provider, so the other server has to be guessed - with the conventional port the
    /// settings page itself substitutes on a provider switch. Probing both providers at the active
    /// provider's url instead makes one server answer for both labels: every model appears twice
    /// under two headings, or the second heading is missing entirely. A wrong guess here costs
    /// nothing but an empty group.
    /// </summary>
    public static string GetEndpointForProvider(string provider, string activeProvider, string activeApiUrl)
    {
        bool sameProviderKind = LlmProviders.IsLlamaCpp(provider) == LlmProviders.IsLlamaCpp(activeProvider);
        if (sameProviderKind)
            return activeApiUrl;

        return LlmProviders.IsLlamaCpp(provider) ? DefaultLlamaCppEndpoint : DefaultLmStudioEndpoint;
    }

    private static string BuildCatalogCacheKey(string provider, string baseUrl) =>
        $"{provider.Trim().ToLowerInvariant()}|{baseUrl.TrimEnd('/').ToLowerInvariant()}";

    private static bool TryGetCachedCatalog(string cacheKey, out LlmModelCatalog catalog)
    {
        lock (_catalogCacheLock)
        {
            var cache = GetCatalogCache();
            if (cache.TryGetValue(cacheKey, out var models) && models is { Count: > 0 })
            {
                catalog = new LlmModelCatalog { AvailableModels = CloneModels(models) };
                return true;
            }
        }

        catalog = new LlmModelCatalog();
        return false;
    }

    private static void SaveCachedCatalog(string cacheKey, LlmModelCatalog catalog)
    {
        lock (_catalogCacheLock)
        {
            var cache = GetCatalogCache();
            cache[cacheKey] = CloneModels(catalog.AvailableModels);

            try
            {
                string json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
                _catalogCachePath = AppStorage.WriteText(ModelCatalogCacheFileName, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save LLM model catalog cache: {ex.Message}");
            }
        }
    }

    private static Dictionary<string, List<LlmModelInfo>> GetCatalogCache()
    {
        if (_catalogCache != null)
            return _catalogCache;

        _catalogCache = new Dictionary<string, List<LlmModelInfo>>(StringComparer.OrdinalIgnoreCase);
        _catalogCachePath = AppStorage.GetPath(ModelCatalogCacheFileName);
        if (!File.Exists(_catalogCachePath))
            return _catalogCache;

        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, List<LlmModelInfo>>>(File.ReadAllText(_catalogCachePath));
            if (saved != null)
                _catalogCache = new Dictionary<string, List<LlmModelInfo>>(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load LLM model catalog cache: {ex.Message}");
        }

        return _catalogCache;
    }

    private static List<LlmModelInfo> CloneModels(IEnumerable<LlmModelInfo> models) => models
        .Where(model => model != null)
        .Select(model => new LlmModelInfo
        {
            Id = model.Id,
            IsLoaded = model.IsLoaded,
            IsVision = model.IsVision,
            LoadedInstanceIds = new List<string>(model.LoadedInstanceIds ?? new List<string>())
        })
        .ToList();

    /// <summary>
    /// Legacy compatibility for settings fetch button.
    /// </summary>
    public async Task<List<string>> GetAvailableModelsAsync(string apiUrl)
    {
        var catalog = await GetModelCatalogAsync(apiUrl, forceRefresh: true);
        return catalog.AvailableModels.Select(m => m.Id).ToList();
    }

    // ─── Model Load / Unload ─────────────────────────────────────────

    public async Task LoadModelAsync(string apiUrl, string modelId, CancellationToken cancellationToken = default)
    {
        if (IsLlamaCppProvider)
            throw new InvalidOperationException("llama.cpp serves the model loaded when its server starts. Restart the server to change models.");

        string baseUrl = GetServerBaseUrl(apiUrl).TrimEnd('/');
        var body = JsonSerializer.Serialize(new { model = modelId });
        var contentType = "application/json";

        var endpoints = new[]
        {
            $"{baseUrl}/api/v1/models/load",
            $"{baseUrl}/api/v1/model/load",
            $"{baseUrl}/api/v0/model/load",
            $"{baseUrl}/api/v0/models/load"
        };

        string lastError = "No response";
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, contentType);
                var response = await HttpClient.PostAsync(endpoint, content, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                    return;

                lastError = $"{(int)response.StatusCode} {response.StatusCode}: {responseBody}";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        throw new InvalidOperationException(lastError);
    }

    public async Task UnloadModelInstanceAsync(string apiUrl, string instanceId, CancellationToken cancellationToken = default)
    {
        if (IsLlamaCppProvider)
            throw new InvalidOperationException("llama.cpp model instances are managed by the server process.");

        string baseUrl = GetServerBaseUrl(apiUrl).TrimEnd('/');
        var body = JsonSerializer.Serialize(new { instance_id = instanceId });
        var contentType = "application/json";

        var endpoints = new[]
        {
            $"{baseUrl}/api/v1/models/unload",
            $"{baseUrl}/api/v1/model/unload",
            $"{baseUrl}/api/v0/models/unload",
            $"{baseUrl}/api/v0/model/unload"
        };

        string lastError = "No response";
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, contentType);
                var response = await HttpClient.PostAsync(endpoint, content, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                    return;

                lastError = $"{(int)response.StatusCode} {response.StatusCode}: {responseBody}";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        throw new InvalidOperationException(lastError);
    }

    public async Task UnloadModelByIdAsync(string apiUrl, string modelId, CancellationToken cancellationToken = default)
    {
        if (IsLlamaCppProvider)
            throw new InvalidOperationException("llama.cpp model instances are managed by the server process.");

        string baseUrl = GetServerBaseUrl(apiUrl).TrimEnd('/');
        string contentType = "application/json";
        var endpoints = new[]
        {
            $"{baseUrl}/api/v1/models/unload",
            $"{baseUrl}/api/v1/model/unload",
            $"{baseUrl}/api/v0/models/unload",
            $"{baseUrl}/api/v0/model/unload"
        };
        var bodies = new[]
        {
            JsonSerializer.Serialize(new { model = modelId }),
            JsonSerializer.Serialize(new { model_id = modelId }),
            JsonSerializer.Serialize(new { id = modelId })
        };

        string lastError = "No response";
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var body in bodies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var content = new StringContent(body, Encoding.UTF8, contentType);
                    var response = await HttpClient.PostAsync(endpoint, content, cancellationToken);
                    var responseBody = await response.Content.ReadAsStringAsync();
                    if (response.IsSuccessStatusCode)
                        return;

                    lastError = $"{(int)response.StatusCode} {response.StatusCode}: {responseBody}";
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
        }

        throw new InvalidOperationException(lastError);
    }

    // ─── Vision Model Recovery ───────────────────────────────────────

    public async Task<bool> TryRecoverVisionModelAsync(string apiUrl, string modelId, string stage, CancellationToken cancellationToken = default)
    {
        if (IsLlamaCppProvider)
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        LlmModelInfo? target = null;
        bool modelAppearsLoaded = false;
        int loadedInstanceCount = 0;

        try
        {
            var catalog = await GetModelCatalogAsync(apiUrl, cancellationToken, forceRefresh: true);
            target = catalog.AvailableModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            modelAppearsLoaded = target?.IsLoaded == true;
            loadedInstanceCount = target?.LoadedInstanceIds?.Count ?? 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Vision model recovery catalog fetch failed ({stage}): {ex.Message}");
        }

        if (modelAppearsLoaded)
        {
            LlmDebugLogger.LogExecution($"Vision model recovery: model already loaded ({loadedInstanceCount} instances), skipping soft reload ({stage})");
        }
        else
        {
            try
            {
                LlmDebugLogger.LogExecution($"Vision model recovery: loading model ({stage})");
                await LoadModelAsync(apiUrl, modelId, cancellationToken);
                await Task.Delay(250, cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LlmDebugLogger.LogError($"Vision model recovery load failed ({stage}): {ex.Message}");
            }
        }

        bool unloadedAny = false;
        try
        {
            if (target?.LoadedInstanceIds?.Count > 0)
            {
                LlmDebugLogger.LogExecution($"Vision model recovery: unloading {target.LoadedInstanceIds.Count} instances ({stage})");
                foreach (var instanceId in target.LoadedInstanceIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await UnloadModelInstanceAsync(apiUrl, instanceId, cancellationToken);
                        unloadedAny = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception unloadEx)
                    {
                        LlmDebugLogger.LogError($"Vision model unload instance failed ({instanceId}, {stage}): {unloadEx.Message}");
                    }
                }
            }
            else if (modelAppearsLoaded)
            {
                // Fallback for endpoints that do not expose instance ids reliably.
                LlmDebugLogger.LogExecution($"Vision model recovery: trying unload by model id ({stage})");
                await UnloadModelByIdAsync(apiUrl, modelId, cancellationToken);
                unloadedAny = true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Vision model recovery unload failed ({stage}): {ex.Message}");
        }

        if (modelAppearsLoaded && !unloadedAny)
        {
            LlmDebugLogger.LogError($"Vision model recovery aborted to avoid duplicate instance ({stage}).");
            return false;
        }

        try
        {
            if (unloadedAny)
                await Task.Delay(220, cancellationToken);

            LlmDebugLogger.LogExecution($"Vision model recovery: loading model after unload ({stage})");
            await LoadModelAsync(apiUrl, modelId, cancellationToken);
            await Task.Delay(320, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Vision model recovery final load failed ({stage}): {ex.Message}");
            return false;
        }
    }

    // ─── Error Detection ─────────────────────────────────────────────

    public static bool IsModelUnloadedError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return text.Contains("model unloaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("model not loaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("no model loaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("model_not_loaded", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLikelyChannelError(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
            return false;

        return responseText.IndexOf("Channel Error", StringComparison.OrdinalIgnoreCase) >= 0 ||
               responseText.IndexOf("channel_error", StringComparison.OrdinalIgnoreCase) >= 0 ||
               responseText.IndexOf("invalid_request", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool IsFailedToProcessImageError(HttpStatusCode statusCode, string? text)
    {
        return statusCode == HttpStatusCode.BadRequest &&
               !string.IsNullOrWhiteSpace(text) &&
               text.Contains("failed to process image", StringComparison.OrdinalIgnoreCase);
    }

    public static int ComputeOcrTimeoutSeconds(int maxTokens)
    {
        return 3600; // 1 hour (effectively unlimited as per user request)
    }

    public static int ComputeTranslationTimeoutSeconds(int maxTokens)
    {
        return 3600; // 1 hour (effectively unlimited as per user request)
    }

    // ─── Response Extraction ─────────────────────────────────────────

    public static string ExtractAssistantContent(string responseString)
    {
        return LlmParsers.ExtractAssistantContentFromChatResponse(responseString);
    }

    // ─── Model List Parsing (internal) ───────────────────────────────

    private static async Task<List<LlmModelInfo>> TryGetModelsFromEndpointAsync(string url, bool assumeLoaded, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await HttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new List<LlmModelInfo>();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return ParseModelList(doc.RootElement, assumeLoaded);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<LlmModelInfo>();
        }
    }

    private static List<LlmModelInfo> ParseModelList(JsonElement root, bool assumeLoaded)
    {
        var models = new List<LlmModelInfo>();

        JsonElement collection = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(root, "data", out var data) && data.ValueKind == JsonValueKind.Array)
                collection = data;
            else if (TryGetPropertyIgnoreCase(root, "models", out var modelArray) && modelArray.ValueKind == JsonValueKind.Array)
                collection = modelArray;
            else
                return models;
        }

        if (collection.ValueKind != JsonValueKind.Array)
            return models;

        foreach (var item in collection.EnumerateArray())
        {
            var id = ExtractModelId(item);
            if (string.IsNullOrWhiteSpace(id))
                continue;

            var loadedInstanceIds = ExtractLoadedInstanceIds(item);

            models.Add(new LlmModelInfo
            {
                Id = id,
                IsLoaded = loadedInstanceIds.Count > 0 || assumeLoaded || ExtractLoadedState(item),
                IsVision = ExtractVisionState(item, id),
                LoadedInstanceIds = loadedInstanceIds
            });
        }

        return models;
    }

    private static string ExtractModelId(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
            return item.GetString() ?? "";

        if (item.ValueKind != JsonValueKind.Object)
            return "";

        var keys = new[] { "id", "key", "model", "model_id", "name" };
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(item, key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var id = value.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                    return id!;
            }
        }

        return "";
    }

    private static bool ExtractLoadedState(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return false;

        if (TryGetPropertyIgnoreCase(item, "loaded_instances", out var loadedInstances) &&
            loadedInstances.ValueKind == JsonValueKind.Array &&
            loadedInstances.GetArrayLength() > 0)
        {
            return true;
        }

        var boolKeys = new[] { "loaded", "is_loaded", "isLoaded", "active", "is_active", "isActive" };
        foreach (var key in boolKeys)
        {
            if (TryGetPropertyIgnoreCase(item, key, out var value) && value.ValueKind == JsonValueKind.True)
                return true;
        }

        var textKeys = new[] { "state", "status" };
        foreach (var key in textKeys)
        {
            if (TryGetPropertyIgnoreCase(item, key, out var value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    var text = (value.GetString() ?? "").Trim().ToLowerInvariant();
                    if (text.Contains("not-loaded", StringComparison.Ordinal) ||
                        text.Contains("not_loaded", StringComparison.Ordinal) ||
                        text.Contains("unloaded", StringComparison.Ordinal))
                    {
                        return false;
                    }

                    if (text is "loaded" or "active" or "running" or "ready" ||
                        text.StartsWith("loaded ", StringComparison.Ordinal) ||
                        text.Contains(" active", StringComparison.Ordinal) ||
                        text.Contains(" running", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                else if (value.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetPropertyIgnoreCase(value, "loaded", out var nestedLoaded) && nestedLoaded.ValueKind == JsonValueKind.True)
                        return true;
                }
            }
        }

        return false;
    }

    private static List<string> ExtractLoadedInstanceIds(JsonElement item)
    {
        var ids = new List<string>();

        if (item.ValueKind != JsonValueKind.Object)
            return ids;

        if (!TryGetPropertyIgnoreCase(item, "loaded_instances", out var loadedInstances) ||
            loadedInstances.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        foreach (var instance in loadedInstances.EnumerateArray())
        {
            string? id = ExtractLoadedInstanceId(instance);
            if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                ids.Add(id);
        }

        return ids;
    }

    private static string? ExtractLoadedInstanceId(JsonElement instance)
    {
        if (instance.ValueKind == JsonValueKind.String)
            return instance.GetString();

        if (instance.ValueKind != JsonValueKind.Object)
            return null;

        var keys = new[] { "instance_id", "id", "identifier", "key" };
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(instance, key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var id = value.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                    return id;
            }
        }

        return null;
    }

    private static bool ExtractVisionState(JsonElement item, string modelId)
    {
        if (LooksLikeVisionString(modelId))
            return true;

        if (item.ValueKind != JsonValueKind.Object)
            return false;

        return ContainsVisionSignal(item, depth: 0);
    }

    private static bool ContainsVisionSignal(JsonElement element, int depth)
    {
        if (depth > 5)
            return false;

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                var name = prop.Name.ToLowerInvariant();
                bool keyImpliesVision =
                    name.Contains("vision") ||
                    name.Contains("image") ||
                    name.Contains("multimodal") ||
                    name.Contains("modalit") ||
                    name.Contains("capabilit") ||
                    name is "task" or "tasks" or "type" or "architecture" or "arch";

                if (keyImpliesVision && ValueImpliesVision(prop.Value, depth + 1))
                    return true;

                if (ContainsVisionSignal(prop.Value, depth + 1))
                    return true;
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                if (ContainsVisionSignal(child, depth + 1))
                    return true;
            }
        }

        return false;
    }

    private static bool ValueImpliesVision(JsonElement value, int depth)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => LooksLikeVisionString(value.GetString()),
            JsonValueKind.Object => ContainsVisionSignal(value, depth + 1),
            JsonValueKind.Array => value.EnumerateArray().Any(child => ValueImpliesVision(child, depth + 1)),
            _ => false
        };
    }

    private static bool LooksLikeVisionString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim().ToLowerInvariant();
        if (VisionModelHints.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (text is "vision" or "image" or "images" or "vlm")
            return true;

        if (text.Contains("-vl") || text.Contains("vl-") || text.EndsWith(" vl", StringComparison.Ordinal) || text.Contains("multi-modal") || text.Contains("multimodal"))
            return true;

        return false;
    }

    // ─── Vision capability ───────────────────────────────────────────

    /// <summary>
    /// Reports whether a model is known (from the persisted provider catalog) to accept images.
    /// Unknown means "the catalog doesn't say" - callers should try the request rather than
    /// refuse, because local servers often don't report capabilities at all.
    /// </summary>
    public static VisionSupport GetVisionSupport(string? modelId, string? apiUrl = null, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return VisionSupport.Unknown;

        var catalog = GetCachedCatalog(
            string.IsNullOrWhiteSpace(apiUrl) ? AppSettings.Current.LlmApiUrl : apiUrl,
            provider ?? AppSettings.Current.LlmProvider);

        var model = catalog.AvailableModels.FirstOrDefault(m =>
            string.Equals(m.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase));

        return model == null ? VisionSupport.Unknown : (model.IsVision ? VisionSupport.Yes : VisionSupport.No);
    }

    // ─── JSON Helpers ────────────────────────────────────────────────

    internal static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
