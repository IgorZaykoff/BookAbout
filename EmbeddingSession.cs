// Готовит локальный эмбеддер и вычисляет векторы пакетами. Восстановление проверяет уже загруженный
// экземпляр перед очередной загрузкой.

using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Diagnostics;

namespace BookForm;

public sealed record MemoryJournal(string LlmKey, JsonElement? LlmInstance, string EmbeddingKey,
    string? EmbeddingInstance, bool OwnEmbedding, bool RestoreLlm);
public sealed record CachedEmbedding(string Model, string TextHash, float[] Vector);

public sealed class EmbeddingSession : IWindowEmbeddings, IAsyncDisposable
{
    private static readonly string[] RestoreParameters = ["context_length", "eval_batch_size", "flash_attention", "offload_kv_cache_to_gpu", "num_experts", "parallel"];
    private readonly HttpClient http;
    private readonly string root, model, llmKey, cache, journalPath;
    private readonly bool releaseMemory;
    private readonly IProgress<string>? progress;
    private MemoryJournal? state;
    private string? instance;
    private bool started;
    private int contextCapacity, modelMaximum;
    private int computed;
    public int Computed => Volatile.Read(ref computed);
    private readonly LocalModelSettings? configured;
    private LocalDevice.Lease? device;
    private readonly SemaphoreSlim batches = new(1, 1);
    private readonly string deviceKey = "embedding/" + Guid.NewGuid();
    public int Reused { get; private set; }

    public EmbeddingSession(HttpClient http, string root, string model, string llmKey, bool releaseMemory, IProgress<string>? progress)
    {
        this.http = http; this.root = root; this.model = model; this.llmKey = llmKey;
        configured = LocalModelSettings.Saved(model);
        this.releaseMemory = releaseMemory; this.progress = progress;
        cache = Path.Combine(root, "embeddings", ResultStore.Hash("raw-window-v1|" + model));
        journalPath = Path.Combine(root, "lmstudio-memory.json");
    }

    // Проверяет доступность текущего экземпляра и только затем восстанавливает сеанс. Двойная загрузка на
    // ограниченной видеопамяти могла бы сорвать продолжение книги.
    public async Task RecoverAsync()
    {
        if (!File.Exists(journalPath)) return;
        using var recoveryLease = await LocalDevice.Enter(deviceKey, 1, CancellationToken.None);
        state = ResultStore.Read<MemoryJournal>(journalPath);
        progress?.Report("Восстанавливаю состояние LM Studio после прерванного запуска…");
        try { await RestoreAsync(); }
        catch { state = null; throw; } // Keep the journal, but do not repeat a failed recovery during disposal.
    }

    public async Task<float[][]> GetAsync(string[] texts, CancellationToken token)
    {
        await batches.WaitAsync(token);
        try { return await GetBatches(texts, token); }
        finally { batches.Release(); }
    }

    private async Task<float[][]> GetBatches(string[] texts, CancellationToken token)
    {
        var result = new float[texts.Length][];
        var missing = new Dictionary<string, List<int>>();
        for (int i = 0; i < texts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var hash = ResultStore.Hash(texts[i]);
            var path = Path.Combine(cache, hash + ".json");
            if (File.Exists(path))
            {
                var item = ResultStore.Read<CachedEmbedding>(path);
                if (item.Model != model || item.TextHash != hash) throw new InvalidDataException("Кеш эмбеддингов относится к другому тексту или модели.");
                Chunking.Cosine(item.Vector, item.Vector);
                result[i] = item.Vector; Reused++;
            }
            else
            {
                if (!missing.TryGetValue(hash, out var indexes)) missing[hash] = indexes = [];
                indexes.Add(i);
            }
        }
        AppLog.Write("embedding.cache", new { model, Requested = texts.Length, Missing = missing.Count, Reused, Computed });
        if (missing.Count == 0) return result; // No catalog, load or unload calls for cached windows.
        int required = RequiredContext(missing.Values.Select(indexes => texts[indexes[0]]));
        device ??= await LocalDevice.Enter(deviceKey, 1, token);
        if (!started) await StartAsync(required, token);
        else await EnsureCapacityAsync(required, token);
        await Parallel.ForEachAsync(missing.ToArray().Chunk(8), new ParallelOptions {
            CancellationToken = token, MaxDegreeOfParallelism = configured?.Streams ?? 1 }, async (batch, ct) =>
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Эмбеддинги: вычислено {Computed}, взято из кеша {Reused}; следующий пакет — {batch.Length} окон.");
            using var response = await Post("v1/embeddings", new
            {
                model = instance, input = batch.Select(p => texts[p.Value[0]]).ToArray(), encoding_format = "float"
            }, ct);
            var data = response.RootElement.GetProperty("data").EnumerateArray().OrderBy(e => e.GetProperty("index").GetInt32()).ToArray();
            if (data.Length != batch.Length || !data.Select(e => e.GetProperty("index").GetInt32()).SequenceEqual(Enumerable.Range(0, batch.Length)))
                throw new InvalidDataException("LM Studio вернул неполный пакет эмбеддингов.");
            for (int i = 0; i < data.Length; i++)
            {
                var vector = data[i].GetProperty("embedding").EnumerateArray().Select(n => n.GetSingle()).ToArray();
                Chunking.Cosine(vector, vector);
                ResultStore.Write(Path.Combine(cache, batch[i].Key + ".json"), new CachedEmbedding(model, batch[i].Key, vector));
                foreach (int index in batch[i].Value) result[index] = vector;
                Interlocked.Increment(ref computed);
            }
            AppLog.Write("embedding.batch.saved", new { model, Count = batch.Length, Computed, Dimension = result[batch[0].Value[0]].Length });
        });
        return result;
    }

    // UTF-8 byte count bounds byte-level tokenization conservatively; windows are never shortened.
    internal static int RequiredContext(IEnumerable<string> texts) => texts.Max(t => Encoding.UTF8.GetByteCount(t)) + 64;

    private int ChooseCapacity(int required)
    {
        if (configured != null)
        {
            if (configured.ContextTokens > modelMaximum || configured.ContextTokens < required)
                throw new InvalidDataException($"Для {model} задано {configured.ContextTokens:N0} токенов. Для текущего окна требуется {required:N0}, предел модели {modelMaximum:N0}.");
            return configured.ContextTokens;
        }
        if (required > modelMaximum)
            throw new InvalidDataException($"Окно слишком велико для гарантированно полного эмбеддинга: требуется запас {required:N0} токенов, предел модели {modelMaximum:N0}. Текст не обрезан.");
        int capacity = Math.Min(2048, modelMaximum);
        while (capacity < required) capacity = (int)Math.Min((long)capacity * 2, modelMaximum);
        return capacity;
    }

    private async Task StartAsync(int required, CancellationToken token)
    {
        if (File.Exists(journalPath)) throw new InvalidOperationException("Сначала требуется восстановить LLM из сохранённого журнала.");
        using var catalog = await GetModels(token);
        var entries = catalog.RootElement.GetProperty("models").EnumerateArray().ToArray();
        var embedding = entries.FirstOrDefault(e => e.GetProperty("key").GetString() == model && e.GetProperty("type").GetString() == "embedding");
        if (embedding.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Модель эмбеддингов не найдена. Обновите модели и выберите её заново.");
        modelMaximum = embedding.TryGetProperty("max_context_length", out var max) && max.TryGetInt32(out var length) ? length : 4096;
        // Validate before unloading the LLM; do not allocate the model's theoretical maximum.
        int requestedCapacity = ChooseCapacity(required);
        var loaded = embedding.GetProperty("loaded_instances").EnumerateArray().FirstOrDefault();
        instance = loaded.ValueKind == JsonValueKind.Object ? loaded.GetProperty("id").GetString() : null;
        if (instance != null)
        {
            contextCapacity = loaded.GetProperty("config").GetProperty("context_length").GetInt32();
            if (configured != null && contextCapacity != requestedCapacity) instance = null;
            else await EnsureCapacityAsync(required, token);
        }
        JsonElement? previous = null;
        if (releaseMemory && !string.IsNullOrWhiteSpace(llmKey))
        {
            var llm = entries.FirstOrDefault(e => e.GetProperty("key").GetString() == llmKey && e.GetProperty("type").GetString() == "llm");
            if (llm.ValueKind == JsonValueKind.Object)
            {
                var first = llm.GetProperty("loaded_instances").EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object)
                {
                    if (!first.GetProperty("config").TryGetProperty("context_length", out var context) || context.GetInt32() <= 0)
                        throw new InvalidDataException("Не удалось прочитать прежний контекст LLM. Выгрузка отменена.");
                    previous = first.Clone();
                }
            }
        }
        // Write recovery intent before changing any model state.
        state = new(llmKey, previous, model, instance, instance == null, previous.HasValue);
        SaveJournal();
        AppLog.Write("embedding.session.start", new { model, llmKey, releaseMemory, Required = required, RequestedContext = requestedCapacity, PreviousLlm = previous });
        if (previous is { } selected)
        {
            progress?.Report("Освобождаю память выбранной LLM перед расчётом эмбеддингов.");
            using var released = await Post("api/v1/models/unload", new { instance_id = selected.GetProperty("id").GetString() }, token);
        }
        if (instance == null)
        {
            progress?.Report("Загружаю модель эмбеддингов…");
            await LoadEmbeddingAsync(requestedCapacity, token);
        }
        started = true;
        await EnsureCapacityAsync(required, token);
    }

    private async Task LoadEmbeddingAsync(int capacity, CancellationToken token)
    {
        using var catalog = await GetModels(token);
        await LmStudioMemory.ClearExcept(http, catalog.RootElement, null, token);
        using var response = await Post("api/v1/models/load", new { model, context_length = capacity, echo_load_config = true }, token);
        instance = response.RootElement.GetProperty("instance_id").GetString() ?? throw new InvalidDataException("Нет ID загруженной модели эмбеддингов.");
        state = state! with { EmbeddingInstance = instance };
        SaveJournal();
        contextCapacity = response.RootElement.TryGetProperty("load_config", out var config) && config.TryGetProperty("context_length", out var actual)
            ? actual.GetInt32() : capacity;
        if (contextCapacity < capacity || configured != null && contextCapacity != capacity) throw new InvalidDataException("LM Studio загрузил меньший контекст, чем требуется окнам. Текст не обрезан.");
    }

    private async Task EnsureCapacityAsync(int required, CancellationToken token)
    {
        if (contextCapacity >= required) return;
        if (state?.OwnEmbedding != true)
            throw new InvalidDataException($"У уже загруженной модели эмбеддингов контекст {contextCapacity:N0}; для текущего окна нужен запас {required:N0}. Выгрузите эту модель в LM Studio и повторите — приложение загрузит её с нужным контекстом.");
        int capacity = ChooseCapacity(required);
        AppLog.Write("embedding.context.grow", new { model, Previous = contextCapacity, Next = capacity, Required = required });
        using var response = await Post("api/v1/models/unload", new { instance_id = instance }, token);
        state = state with { EmbeddingInstance = null }; SaveJournal();
        await LoadEmbeddingAsync(capacity, token);
    }

    private void SaveJournal() => ResultStore.Write(journalPath, state);

    private async Task RestoreAsync()
    {
        if (state == null) return;
        AppLog.Write("memory.restore.start", state);
        using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = recovery.Token;
        Exception? unloadError = null;
        if (state.OwnEmbedding)
        {
            try
            {
                using var catalog = await GetModels(token);
                var entry = catalog.RootElement.GetProperty("models").EnumerateArray()
                    .FirstOrDefault(e => e.GetProperty("key").GetString() == state.EmbeddingKey);
                if (entry.ValueKind == JsonValueKind.Object)
                {
                    // If loading completed just before a crash, the returned instance ID may not have been journaled.
                    var instances = entry.GetProperty("loaded_instances").EnumerateArray()
                        .Where(i => state.EmbeddingInstance == null || i.GetProperty("id").GetString() == state.EmbeddingInstance).ToArray();
                    foreach (var item in instances)
                    {
                        using var response = await Post("api/v1/models/unload", new { instance_id = item.GetProperty("id").GetString() }, token);
                    }
                }
                state = state with { OwnEmbedding = false };
                SaveJournal();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
            { unloadError = ex; }
        }
        if (state.RestoreLlm && state.LlmInstance is { } previous)
        {
            progress?.Report("Восстанавливаю выбранную LLM и её параметры…");
            var config = previous.GetProperty("config");
            if (LocalModelSettings.Saved(state.LlmKey) is {} settings)
            {
                var values = config.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                values["context_length"] = JsonSerializer.SerializeToElement(settings.ContextTokens);
                values["parallel"] = JsonSerializer.SerializeToElement(settings.Streams);
                config = JsonSerializer.SerializeToElement(values);
            }
            _ = config.GetProperty("context_length").GetInt32(); // The required context must remain a valid integer.
            using var catalog = await GetModels(token);
            var modelEntry = catalog.RootElement.GetProperty("models").EnumerateArray()
                .FirstOrDefault(e => e.GetProperty("key").GetString() == state.LlmKey);
            // A successful load may have outlived its response or verification request.
            // Its new ID need not have reached the journal; require the saved config
            // before reusing another instance of this model.
            var stillLoaded = modelEntry.ValueKind == JsonValueKind.Object && modelEntry.GetProperty("loaded_instances").EnumerateArray()
                .Any(i => MatchesConfiguration(i, config));
            if (!stillLoaded)
            {
                await LmStudioMemory.ClearExcept(http, catalog.RootElement, null, token);
                var payload = new Dictionary<string, object?> { ["model"] = state.LlmKey, ["echo_load_config"] = true };
                foreach (var name in RestoreParameters)
                    if (config.TryGetProperty(name, out var value)) payload[name] = value.Clone();
                using var restored = await Post("api/v1/models/load", payload, token);
                var restoredId = restored.RootElement.GetProperty("instance_id").GetString();
                if (string.IsNullOrWhiteSpace(restoredId)) throw new InvalidDataException("Нет ID восстановленной LLM. Журнал восстановления сохранён.");
                var restoredInstance = previous.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                restoredInstance["id"] = JsonSerializer.SerializeToElement(restoredId);
                restoredInstance["config"] = config.Clone();
                state = state with { LlmInstance = JsonSerializer.SerializeToElement(restoredInstance) };
                SaveJournal();
                using var verify = await GetModels(token);
                var correct = verify.RootElement.GetProperty("models").EnumerateArray()
                    .Where(e => e.GetProperty("key").GetString() == state.LlmKey)
                    .SelectMany(e => e.GetProperty("loaded_instances").EnumerateArray())
                    .Any(i => i.GetProperty("id").GetString() == restoredId && MatchesConfiguration(i, config));
                if (!correct) throw new InvalidDataException("Не подтверждено восстановление прежней конфигурации LLM. Журнал восстановления сохранён.");
            }
            state = state with { RestoreLlm = false };
            SaveJournal();
        }
        if (unloadError != null) throw new InvalidOperationException("Не удалось освободить модель эмбеддингов. Журнал восстановления сохранён.", unloadError);
        File.Delete(journalPath);
        AppLog.Write("memory.restore.complete", new { state.LlmKey, state.RestoreLlm });
        state = null;
    }

    private static bool MatchesConfiguration(JsonElement instance, JsonElement expected)
    {
        if (!instance.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
            !instance.TryGetProperty("config", out var actual) || actual.ValueKind != JsonValueKind.Object) return false;
        // The catalog includes additional options that this restore path does not send.
        return RestoreParameters.All(name => !expected.TryGetProperty(name, out var saved) ||
            actual.TryGetProperty(name, out var value) && JsonElement.DeepEquals(value, saved));
    }

    public async ValueTask DisposeAsync()
    {
        await batches.WaitAsync();
        try { await RestoreAsync(); }
        finally { device?.Dispose(); device = null; batches.Release(); }
    }

    private async Task<JsonDocument> GetModels(CancellationToken token)
    {
        AppLog.Write("lmstudio.request", new { Method = "GET", Endpoint = "api/v1/models" });
        using var response = await http.GetAsync("http://127.0.0.1:1234/api/v1/models", token);
        return await ReadResponse(response, token);
    }
    private async Task<JsonDocument> Post(string endpoint, object payload, CancellationToken token)
    {
        object description = payload;
        if (endpoint == "v1/embeddings")
        {
            var json = JsonSerializer.SerializeToElement(payload);
            description = new { Model = instance, Context = contextCapacity,
                Inputs = json.GetProperty("input").EnumerateArray().Select(x => new { Characters = x.GetString()!.Length, Hash = ResultStore.Hash(x.GetString()!) }).ToArray() };
        }
        AppLog.Write("lmstudio.request", new { Method = "POST", Endpoint = endpoint, Parameters = description });
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await http.PostAsJsonAsync("http://127.0.0.1:1234/" + endpoint, payload, token);
            var result = await ReadResponse(response, token);
            AppLog.Write("lmstudio.response", new { Endpoint = endpoint, Status = (int)response.StatusCode, Milliseconds = timer.ElapsedMilliseconds });
            return result;
        }
        catch (Exception ex) { AppLog.Write("lmstudio.failure", new { Endpoint = endpoint, Milliseconds = timer.ElapsedMilliseconds }, ex); throw; }
    }
    private static async Task<JsonDocument> ReadResponse(HttpResponseMessage response, CancellationToken token)
    {
        var text = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode)
        {
            AppLog.Write("lmstudio.error.body", new { Status = (int)response.StatusCode, Endpoint = response.RequestMessage?.RequestUri?.AbsolutePath, Body = AppLog.Redact(text) });
            string detail = "Запрос не выполнен.";
            try
            {
                using var error = JsonDocument.Parse(text);
                if (error.RootElement.TryGetProperty("error", out var value))
                    detail = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.TryGetProperty("message", out var message) ? message.GetString()! : detail;
            }
            catch (JsonException) { }
            detail = System.Text.RegularExpressions.Regex.Replace(detail, @"\s+", " ");
            throw new HttpRequestException($"LM Studio: HTTP {(int)response.StatusCode}. {detail[..Math.Min(detail.Length, 260)]} Подробности — в логе.", null, response.StatusCode);
        }
        return JsonDocument.Parse(text);
    }
}
