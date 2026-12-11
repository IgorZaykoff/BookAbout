// Связывает анализ персонажей с выбранным провайдером. При подготовке локального экземпляра сверяет
// реальный контекст и использует его для расчёта бюджета.

using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using BookForm.Providers;

namespace BookForm;

internal sealed class LocalModelNotFoundException(string modelId)
    : IOException($"Модель «{modelId}» не найдена в каталоге LM Studio. Обновите модели.")
{
    internal string ModelId { get; } = modelId;
}

public sealed partial class KinshipModel(HttpClient http, string provider, string model, string key,int localParallelism=0,int localContextTokens=0,int localOutputTokens=0,bool economicalExperiment=false,HttpMessageInvoker? localTokenizerTransport=null,bool adaptiveLocalOutput=false) : IKinshipModel, IDisposable
{
    private string? localInstance;
    private int localCapacity;
    private int confirmedLocalSlots=1;
    private string? localReasoningEffort;
    private readonly LocalModelSettings? saved = provider == "LM Studio" ? LocalModelSettings.Saved(model) : null;
    private readonly LocalModelSettings defaults = provider == "LM Studio" ?
        new(localContextTokens > 0 ? localContextTokens : LocalModelSettings.Default(model).ContextTokens,
            localParallelism > 0 ? localParallelism : LocalModelSettings.Default(model).Streams) : new(0, 1);
    private LocalModelSettings Runtime => saved ?? defaults;
    internal string DeviceKey => $"llm/{model}/{Runtime.ContextTokens}/{Runtime.Streams}";
    private long preparedVersion = -1;
    private readonly SemaphoreSlim tokenization=new(1,1);
    internal string? LocalInstance=>localInstance;
    private bool localInstanceOwned;
    internal string? OwnedLocalInstance=>localInstanceOwned?localInstance:null;
    internal void ResetLocalInstance(){localInstance=null;localInstanceOwned=false;lastLocalCount=null;}
    private (string System,string Input,int Count)? lastLocalCount;

    private readonly LocalTokenCounter counter = new(localTokenizerTransport);
    private readonly Providers.CloudModelClient cloud = new(http) { OpenAiKey=key };
    private Providers.ModelInfo? cloudModel;
    private readonly SemaphoreSlim cloudPreparation=new(1,1);
    public const int AnswerTokens = StoryProtocol.OutputLimit;
    internal int CloudAnswerTokens=>provider=="GPT API"&&model==StageModels.Luna&&!economicalExperiment?16384:AnswerTokens;
    public const int SafetyTokens = 1024;
    private const int ContextTolerancePercent = 2;

    // Сравнивает фактически загруженный контекст с запрошенным с допуском. Небольшое округление размера в
    // LM Studio не должно прерывать книгу.
    private static bool WithinContextTolerance(int actual, int requested) =>
        actual > SafetyTokens + 1 && Math.Abs((long)actual - requested) * 100 <= (long)requested * ContextTolerancePercent;

    private int LocalRequestCapacity => adaptiveLocalOutput ? localCapacity / confirmedLocalSlots : localCapacity;

    private int LocalAnswerTokens
    {
        get
        {
            int usable = Math.Max(2, LocalRequestCapacity - SafetyTokens);
            int ceiling = Math.Min(LocalRequestCapacity / 2, usable - Math.Min(1024, usable / 2));
            return Math.Min(localOutputTokens == 0 ? AnswerTokens : localOutputTokens, ceiling);
        }
    }
    private readonly AsyncLocal<string?> tracePrefix=new();
    public string? TracePrefix { get=>tracePrefix.Value; set=>tracePrefix.Value=value; }
    internal string Identity=>provider+"/"+model;
    public int Parallelism=>provider=="GPT API"?4:provider=="LM Studio"?Runtime.Streams:1;
    public void Dispose() { counter.Dispose(); cloud.Dispose(); cloudPreparation.Dispose(); tokenization.Dispose(); }

    public async Task<ContextBudget> GetBudgetAsync(CancellationToken token)
    {
        if (provider == "LM Studio") { using var access = await AcquireLocal(token); return LocalBudget; }
        await PrepareCloud(token);
        return new(Math.Min(cloudModel?.Context ?? StoryProtocol.Capacity, StoryProtocol.Capacity),
            CloudAnswerTokens, SafetyTokens, false);
    }

    private ContextBudget LocalBudget => new(LocalRequestCapacity, LocalAnswerTokens, SafetyTokens, true);

    internal async Task<ContextBudget> GetReceivingBudgetAsync(CancellationToken token)
    {
        await GetBudgetAsync(token);
        return provider == "LM Studio" ? LocalBudget :
            new(cloudModel?.Context ?? StoryProtocol.Capacity, CloudAnswerTokens, SafetyTokens, false);
    }

    public async Task<int> CountAsync(string system, string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wire=Wire(system,input,NativeOutput(system));
        if (provider == "GPT API") return GptTokenCounter.Count(PromptCatalog.Render(wire.System)+(NativeOutput(system)?"\n"+JsonSerializer.Serialize(NativeSchema.Prepare(StoryProtocol.Schema(system,input))):""),wire.Input);
        if (provider != "LM Studio") return (int)Math.Ceiling((wire.System.Length+wire.Input.Length)/1.8)+64;
        using var lease = await AcquireLocal(token);
        return await CountPrepared(system, input, token);
    }

    private async Task<int> CountPrepared(string system, string input, CancellationToken token)
    {
        await tokenization.WaitAsync(token);try{
        string packed=ContextPack.Pack(input);
        string instructions=PromptCatalog.Render(system+(packed==input?"":ContextPack.Instructions));
        if(lastLocalCount is {} saved&&saved.System==instructions&&saved.Input==input)return saved.Count;
        int count=await counter.CountChat(localInstance!,instructions,packed,token);
        lastLocalCount=(instructions,input,count);return count;
        }finally{tokenization.Release();}
    }
    public async Task<ContextBudget> FitBudgetAsync(int inputTokens, CancellationToken token) => (await GetBudgetAsync(token)).Fit(inputTokens);
    public Task<string> ExtractAsync(string system, string input, CancellationToken token) => ExtractAttempt(system, input, token);
    internal async Task<string> ExtractAttempt(string system, string input, CancellationToken token,
        object? responseSchema = null, IProgress<ProgressInfo>? progress = null)
    {
        if(provider!="LM Studio")return await ExtractCloud(system,input,token);
        using var total=CancellationTokenSource.CreateLinkedTokenSource(token);total.CancelAfter(StreamTimeout);token=total.Token;
        using var access = await AcquireLocal(token);
        int inputTokens = await CountPrepared(system,input,token);
        var budget = adaptiveLocalOutput ? LocalBudget.ForLocalRequest(inputTokens) : LocalBudget;
        if (inputTokens > budget.AvailableInput) throw new StoryBudgetException(inputTokens, budget.AvailableInput);
        string packed=ContextPack.Pack(input);
        var messages = new[] { new { role = "system", content = PromptCatalog.Render(system+(packed==input?"":ContextPack.Instructions)) }, new { role = "user", content = packed } };
        string url; object payload;
        if (provider == "LM Studio")
        {
            int outputTokens = budget.AnswerReserve;
            AppLog.Write("kinship.context.send", new { model, inputTokens, budget.Capacity, outputTokens, budget.AnswerReserve,
                budget.SafetyReserve, TotalContext = localCapacity, Streams = confirmedLocalSlots });
            url = "http://127.0.0.1:1234/v1/chat/completions";
            object format = new { type = "json_schema", json_schema = new { name = "story", strict = true, schema = responseSchema ?? StoryProtocol.Schema(system,input) } };
            var localPayload = new Dictionary<string,object?>
            {
                ["model"] = localInstance,
                ["messages"] = messages,
                ["temperature"] = 0.2,
                ["repeat_penalty"] = 1.05,
                ["max_tokens"] = outputTokens,
                ["stream"] = true,
                ["stream_options"] = new { include_usage = true },
                ["response_format"] = format
            };
            localPayload["reasoning_effort"] = localReasoningEffort;
            payload=localPayload;
        }
        else throw new InvalidDataException("Выберите источник LLM.");
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        string trace = (TracePrefix ?? Path.Combine(AppLog.Folder, "generation")) + "." + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];
        ResultStore.Write(trace + ".request.json", payload);
        string stage=TracePrefix==null?"local":Path.GetFileName(TracePrefix);
        using var tracking = MelloMeter.Current?.TrackRequest(trace);
        MelloMeter.Current?.Sent(trace, false, model, stage);
        AppLog.Write("model.http.started",new{RequestId=Path.GetFileName(trace),stage,provider,attempt=1,RequestBytes=(await request.Content!.ReadAsByteArrayAsync(token)).LongLength});
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(token);startup.CancelAfter(GenerationTimeouts.Startup);
        var receipt = new InferenceReceipt(trace,provider,model,stage);
        HttpResponseMessage reply;
        try { reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, startup.Token); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            receipt.Complete(token.IsCancellationRequested ? "cancelled" : error.GetType().Name,usd:0m);
            throw;
        }
        using var response = reply;
        startup.CancelAfter(Timeout.InfiniteTimeSpan);
        response.Content=new MeasuredHttpContent(response.Content,new{RequestId=Path.GetFileName(trace),stage,provider,attempt=1});
        if (!response.IsSuccessStatusCode)
        {
            receipt.Complete("http_" + (int)response.StatusCode,usd:0m);
            throw new HttpRequestException($"LM Studio: HTTP {(int)response.StatusCode}. Проверьте память и контекст выбранной LLM в LM Studio.", null, response.StatusCode);
        }
        return await ReadLocalStream(response, trace, token, progress, receipt, ReferenceEquals(responseSchema, GraphThesisSchema.LocalGraph));
    }

    // The catalogue uses off/on; the OpenAI-compatible endpoint accepts none/medium.
    // Routine extraction must leave the output budget available for the JSON answer.
    internal static string LocalReasoningEffort(string[] options)
    {
        if (options.Contains("off", StringComparer.OrdinalIgnoreCase) || options.Contains("none", StringComparer.OrdinalIgnoreCase)) return "none";
        if (options.Length == 0) return "none";
        throw new InvalidDataException("Выбранная локальная модель не поддерживает отключение reasoning в LM Studio.");
    }

    private async Task PrepareCloud(CancellationToken token)
    {
        if(cloudModel!=null)return;
        await cloudPreparation.WaitAsync(token);
        try{
        if(cloudModel!=null)return;
        string id=provider switch{"Ollama"=>"ollama","GPT API"=>"openai",_=>throw new InvalidDataException("Выберите источник LLM.")};
        cloudModel=await cloud.EnsureReady(id+"/"+LlmProviderOption.ModelId(model),null,token);
        AppLog.Write("cloud.model.ready",new{provider,model,cloudModel.Context,cloudModel.SupportsReasoningOff});
        }finally{cloudPreparation.Release();}
    }
    private async Task<string> ExtractCloud(string system,string input,CancellationToken token)
    {
        await PrepareCloud(token);
        string root=TracePrefix==null?AppLog.Folder:Path.GetDirectoryName(TracePrefix)!;
        try{
            var wire=Wire(system,input,NativeOutput(system));
            var reply=await cloud.Complete(cloudModel!,wire.System,wire.Input,CloudAnswerTokens,TracePrefix==null?"bookabout-json":Path.GetFileName(TracePrefix),root,null,token,reasoning:!FastExtraction(system),canStart:null,allowPartialOutput:false,schema:NativeOutput(system)?StoryProtocol.Schema(system,input):null,legacySystem:CloudInstructions(system,input),legacyUser:input);
            string text=ModelJsonResponse.Unwrap(reply.Text);
            AppLog.Write("cloud.response",new{provider,model,reply.InputTokens,reply.OutputTokens,reply.ReasoningTokens,reply.Truncated,RemovedMarkdownFence=text!=reply.Text});
            return text;
        }catch(Providers.IncompleteResponseException ex){throw new GenerationInterruptedException(ex.Reason,root,ex.Message);}
        catch(Providers.ModelContextException ex){throw new GenerationInterruptedException("length",root,ex.Message);}
    }

    internal bool FastExtraction(string system)=>provider=="GPT API"&&(model!=StageModels.Luna||economicalExperiment)&&
        (system.StartsWith("BOOK_FRAGMENT_EDIT",StringComparison.Ordinal)||system.StartsWith("BOOK_FRAGMENT_FINISH_EDIT",StringComparison.Ordinal)||system.StartsWith("STORY_DELTA_V5",StringComparison.Ordinal)||system==StoryProtocol.IdentityInstructions||system==EventProtocol.Instructions||EventUnderstandingProtocol.IsRoutine(system));

    private bool NativeOutput(string system)=>provider=="GPT API"&&NativeSchema.Supported(LlmProviderOption.ModelId(model))&&(system.StartsWith("BOOK_",StringComparison.Ordinal)||system.StartsWith("STORY_",StringComparison.Ordinal));
    [BookPrompt(PromptRoute.Fragments | PromptRoute.LiteraryTools, "Обмен с Luna · точные цитаты и идентификаторы фрагментов")]
    private const string FragmentOutputContract = "OUTPUT CONTRACT: Return one JSON object conforming to response_format. Use exactly the source unit IDs supplied in input. Quotes must be exact contiguous spans. No Markdown or extra prose.";
    [BookPrompt(PromptRoute.LiteraryTools | PromptRoute.ScienceTools, "Обмен с Luna · ссылки на предложения в структурированном ответе")]
    private const string EvidenceOutputContract = "OUTPUT CONTRACT: Return one JSON object conforming to response_format. Evidence uses integer GLOBAL sentence numbers, never character offsets. No Markdown or extra prose.";
    [BookPrompt(PromptRoute.Fragments | PromptRoute.LiteraryTools | PromptRoute.ScienceTools, "Обмен с моделью · описание JSON при передаче схемы в тексте")]
    private const string SchemaOutputContract = "OUTPUT CONTRACT: Return one JSON object conforming to this schema. No Markdown or extra prose. Evidence uses integer GLOBAL sentence numbers, never character offsets.";
    internal static (string System,string Input) Wire(string system,string input,bool native=false)
    {
        string packed=ContextPack.Pack(input);
        string contract=system.StartsWith("BOOK_FRAGMENT_",StringComparison.Ordinal)?FragmentOutputContract:EvidenceOutputContract;
        return ((native?system+"\n"+contract:CloudInstructions(system,input))+(packed==input?"":ContextPack.Instructions),packed);
    }

    internal static string CloudInstructions(string system,string input)
    {
        if(system==JsonResponseRecovery.Instructions)return system; // Schema already appears once in the repair payload.
        if(!system.StartsWith("BOOK_",StringComparison.Ordinal)&&!system.StartsWith("STORY_",StringComparison.Ordinal))return system;
        // LM Studio receives this contract through constrained decoding. Cloud models also
        // need the field names/types: JSON mode alone does not describe our response format.
        return system+"\n"+SchemaOutputContract+"\n"+
            JsonSerializer.Serialize(StoryProtocol.Schema(system,input));
    }

    internal async Task ReleaseOwnedAsync()
    {
        if (OwnedLocalInstance is not {} id) return;
        using var idle = LocalDevice.TryCleanup(DeviceKey);
        if (idle == null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var reply = await http.PostAsJsonAsync("http://127.0.0.1:1234/api/v1/models/unload", new { instance_id=id }, timeout.Token);
            if (reply.StatusCode != System.Net.HttpStatusCode.NotFound) reply.EnsureSuccessStatusCode();
            ResetLocalInstance();
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException)
        { AppLog.Write("local.model.release.failed", new { model, id }, e); }
    }

    private async Task<LocalDevice.Lease> AcquireLocal(CancellationToken token)
    {
        var lease = await LocalDevice.Enter(DeviceKey, Parallelism, token);
        try
        {
            await LocalDevice.Preparation.WaitAsync(token);
            try
            {
                if (preparedVersion != lease.Version || localInstance == null)
                {
                    await PrepareLocal(token);
                    preparedVersion = lease.Version;
                }
            }
            finally { LocalDevice.Preparation.Release(); }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<string> ReadRuntimeCatalog(CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var response = await http.GetAsync("http://127.0.0.1:1234/api/v1/models", token);
            if ((int)response.StatusCode is not (>= 500 and <= 599) || attempt >= 4)
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(token);
            }

            MelloMeter.Current?.Detail("LM Studio обновляет список моделей · повторяю проверку подключения");
            AppLog.Write("local.runtime.catalog.retry", new { model, attempt, Status = (int)response.StatusCode });
            await Task.Delay(TimeSpan.FromMilliseconds(500 << (attempt - 1)), token);
        }
    }

    private async Task PrepareLocal(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await ReadRuntimeCatalog(token));
        var entry = json.RootElement.GetProperty("models").EnumerateArray().FirstOrDefault(m => m.GetProperty("key").GetString() == model);
        if (entry.ValueKind != JsonValueKind.Object) throw new LocalModelNotFoundException(model);
        localReasoningEffort=LocalReasoningEffort(
            entry.TryGetProperty("capabilities",out var capabilities) && capabilities.ValueKind == JsonValueKind.Object &&
            capabilities.TryGetProperty("reasoning",out var reasoning) && reasoning.ValueKind == JsonValueKind.Object &&
            reasoning.TryGetProperty("allowed_options",out var options) && options.ValueKind == JsonValueKind.Array
                ?options.EnumerateArray().Select(o=>o.GetString()!).ToArray():[]);
        int maximum = entry.TryGetProperty("max_context_length", out var max) && max.TryGetInt32(out int limit) ? limit : int.MaxValue;
        int desired = saved != null ? Runtime.ContextTokens : Math.Min(maximum, Runtime.ContextTokens);
        if (desired > maximum) throw new InvalidDataException($"Для {model} задан контекст {desired:N0}, предел модели {maximum:N0}. Измените окно в настройках.");
        if (desired <= SafetyTokens + 1) throw new InvalidDataException($"Контекст {model} должен вмещать запрос, ответ и запас {SafetyTokens} токенов.");
        int requestedSlots = Runtime.Streams;
        var instances = entry.GetProperty("loaded_instances").EnumerateArray().ToArray();
        var instance = instances.FirstOrDefault(i =>
        {
            var config = i.GetProperty("config");
            return WithinContextTolerance(config.GetProperty("context_length").GetInt32(), desired) &&
                (config.TryGetProperty("parallel", out var p) ? p.GetInt32() : 1) == requestedSlots;
        });
        if (instance.ValueKind == JsonValueKind.Object)
        {
            localCapacity = instance.GetProperty("config").GetProperty("context_length").GetInt32();
            string id = instance.GetProperty("id").GetString() ?? throw new InvalidDataException("LM Studio не указал ID модели.");
            if (localInstance != id) ResetLocalInstance();
            localInstance = id;
            confirmedLocalSlots = requestedSlots;
        }
        else
        {
            int capacity = desired;
            var load = new Dictionary<string, object?> { ["model"] = model, ["context_length"] = capacity, ["parallel"] = requestedSlots, ["echo_load_config"] = true };
            ResetLocalInstance();
            instance = instances.FirstOrDefault();
            if (instance.ValueKind == JsonValueKind.Object)
            {
                var config = instance.GetProperty("config");
                foreach (string name in new[] { "eval_batch_size", "flash_attention", "offload_kv_cache_to_gpu", "num_experts" })
                    if (config.TryGetProperty(name, out var value)) load[name] = value.Clone();
                ResultStore.Write(Path.Combine(AppLog.Folder, "llm-before-context-reload.json"), instance);
            }
            await LmStudioMemory.ClearExcept(http, json.RootElement, null, token);
            AppLog.Write("kinship.model.load", new { model, capacity });
            using var loaded = await http.PostAsJsonAsync("http://127.0.0.1:1234/api/v1/models/load",
                load, token);
            if (!loaded.IsSuccessStatusCode) throw new HttpRequestException($"LM Studio не загрузил LLM (HTTP {(int)loaded.StatusCode}). Проверьте свободную память.");
            using var data = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync(token));
            localInstance = data.RootElement.GetProperty("instance_id").GetString() ?? throw new InvalidDataException("LM Studio не подтвердил ID загруженной модели.");
            localInstanceOwned=true;
            localCapacity = data.RootElement.GetProperty("load_config").GetProperty("context_length").GetInt32();
            confirmedLocalSlots=data.RootElement.GetProperty("load_config").TryGetProperty("parallel",out var confirmed)?confirmed.GetInt32():1;
            if (!WithinContextTolerance(localCapacity, desired))
            {
                localInstance = null;
                throw new InvalidDataException(
                    $"LM Studio выделил {localCapacity:N0} токенов. Для заданных {desired:N0} допустимо отклонение до {ContextTolerancePercent}% в обе стороны.");
            }
            if(confirmedLocalSlots!=requestedSlots){localInstance=null;throw new InvalidDataException($"LM Studio подтвердил {confirmedLocalSlots} потоков вместо {requestedSlots}; проверьте parallel в настройках сервера.");}
            if (localCapacity != desired)
                AppLog.Write("kinship.context.adjusted", new { model, requested = desired, actual = localCapacity });
        }
        AppLog.Write("kinship.context.loaded", new { model, localInstance, localCapacity, confirmedLocalSlots, streams = Parallelism });

    }

}
