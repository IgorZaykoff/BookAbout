// Подготавливает запрос к облачной модели, сохраняет ответ и связывает расход с запуском. Перед
// выбором кэша и отправкой проверяется разрешённая модель.

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace BookForm.Providers;

// Provider-qualified keys keep cloud results separate from existing LM Studio caches.
public sealed partial class CloudModelClient:IDisposable
{
    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly SemaphoreSlim ollamaSlot=new(1,1);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,ProviderQueue> queues=new();
    ProviderQueue Queue(string provider,string model)=>queues.GetOrAdd(provider+"/"+model,_=>new(provider=="openai"?4:1));
    readonly Dictionary<string,JsonElement[]> thinkingValues=new();
    string apiKey="";
    int active;
    internal TimeSpan StreamIdleTimeout {get;set;}=GenerationTimeouts.Idle;
    public string OpenAiKey{set=>apiKey=value.Trim();}
    public static bool IsCloud(string key)=>key.StartsWith("openai/",StringComparison.Ordinal)||key.StartsWith("ollama/",StringComparison.Ordinal);
    public CloudModelClient():this(new HttpClient{Timeout=Timeout.InfiniteTimeSpan},true){}
    internal CloudModelClient(HttpClient http,bool ownsHttp=false,Func<TimeSpan,CancellationToken,Task>? retryWait=null){this.http=http;this.ownsHttp=ownsHttp;this.retryWait=retryWait??Task.Delay;}
    public void Dispose(){if(ownsHttp)http.Dispose();ollamaSlot.Dispose();}
    public async Task<ModelInfo[]> Models(string provider,CancellationToken token)
    {
        if (provider != "openai") throw new InvalidOperationException("Из облачных моделей разрешена только Luna.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var json=await Send(provider,HttpMethod.Get,"https://api.openai.com/v1/models",null,timeout.Token);
        return json.RootElement.GetProperty("data").EnumerateArray()
            .Select(m=>m.GetProperty("id").GetString()!).Where(id => id == StageModels.Luna).Order(StringComparer.Ordinal)
            .Select(OpenAiModel).ToArray();
    }
    static int? OpenAiContext(string id)=>id.StartsWith("gpt-4.1",StringComparison.Ordinal)?1047576:
        id.StartsWith("gpt-4o",StringComparison.Ordinal)?128000:null;
    internal static ModelInfo OpenAiModel(string id) => new("openai/" + id, id, id, OpenAiContext(id), 4, false, "openai");
    public async Task<ModelInfo> EnsureReady(string key,IProgress<ProgressInfo>? progress,CancellationToken token)
    {
        var provider=key.Split('/')[0];
        var model=(await Models(provider,token)).FirstOrDefault(m=>m.Key==key)??throw new InvalidOperationException("Модель отсутствует в каталоге: "+key);
        progress?.Report(new("model-ready", "OpenAI API: " + model.Name + ". Запросы оплачиваются по тарифу API."));
        return model;
    }

    internal Task<ModelInfo> EnsureKnownOllamaCloud(string name, CancellationToken token)
    {
        var local = LocalCloudName(name);
        return PrepareOllamaCloud(new ModelInfo("ollama/" + name, name, local, null, Provider: "ollama"), null, token);
    }

    private async Task<ModelInfo> PrepareOllamaCloud(ModelInfo model, IProgress<ProgressInfo>? progress,
        CancellationToken token)
    {
        // Pulling a cloud tag registers a manifest. The local server authenticates the account.
        StageModels.RequireCloudLuna("ollama", model.Name);
        var local = LocalCloudName(model.Name);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        progress?.Report(new("model", "Подключаю облачную модель через локальный Ollama…"));
        using var pulled = await Send("ollama", HttpMethod.Post, "http://127.0.0.1:11434/api/pull",
            new { model = local, stream = false }, timeout.Token);
        using var shown = await Send("ollama", HttpMethod.Post, "http://127.0.0.1:11434/api/show",
            new { model = local }, timeout.Token);
        int? context = null;
        if (shown.RootElement.TryGetProperty("model_info", out var info))
            foreach (var field in info.EnumerateObject())
                if (field.Name.EndsWith(".context_length", StringComparison.Ordinal) && field.Value.TryGetInt32(out var size))
                    context = size;
        bool thinking = shown.RootElement.TryGetProperty("capabilities", out var caps)
            && caps.EnumerateArray().Any(c => c.GetString() == "thinking");
        if (shown.RootElement.TryGetProperty("thinking", out var thinkingInfo) && thinkingInfo.TryGetProperty("values", out var values))
            thinkingValues[model.Key] = values.EnumerateArray().Select(v => v.Clone()).ToArray();
        progress?.Report(new("model-ready", "Ollama Cloud: " + model.Name + ". Один запрос одновременно, в пределах квоты аккаунта."));
        return model with { InstanceId = local, Context = context, SupportsReasoningOff = thinking };
    }

    internal static string LocalCloudName(string name)=>name.EndsWith("-cloud",StringComparison.Ordinal)||name.EndsWith(":cloud",StringComparison.Ordinal)?name:name.Contains(':')?name+"-cloud":name+":cloud";
    // Имя в каталоге и ID модели, передаваемый провайдеру, проходят проверку до сети. Повторное чтение
    // кэша и фактическая отправка отражаются в учёте по-разному.
    public async Task<ModelReply> Complete(ModelInfo model,string system,string user,int output,string stage,string root,
        IProgress<ProgressInfo>? progress,CancellationToken token,bool reasoning,Func<bool>? canStart,bool allowPartialOutput,object? schema=null,string? legacySystem=null,string? legacyUser=null,int sendAttempts=MaxSendAttempts,Action? reserveSend=null)
    {
        StageModels.RequireCloudLuna(model.Provider, model.Name);
        // У записи из сохранённого каталога может отсутствовать отдельный ID экземпляра.
        // Проверяем именно тот ID, который уйдёт в запросе, включая явную подмену.
        model = model with { InstanceId = model.InstanceId ?? model.Name };
        StageModels.RequireCloudLuna(model.Provider, model.InstanceId);
        bool overview = system is QuickAbout.Prompt or QuickAbout.SupplementPrompt;
        string effective = PromptCatalog.Render(system);
        if (effective != system) { legacySystem = null; legacyUser = null; }
        else if (legacySystem != null) legacySystem = PromptCatalog.Render(legacySystem);
        system = effective;
        // Remember recovery for this exact request across restarts. Never spend the same
        // budget on a known thinking-only failure again. Transport recovery has its own budget.
        string recovery=Path.Combine(Path.GetDirectoryName(root)!,"cloud-recovery",
            Store.Hash(Store.Serialize(new{model,system,user,output}))+".json");
        bool canReduce=model.Provider=="ollama"&&model.SupportsReasoningOff&&reasoning&&
            (!thinkingValues.TryGetValue(model.Key,out var values)||values.Any(v=>v.ValueKind==JsonValueKind.False||v.ValueKind==JsonValueKind.String&&v.GetString()=="low"));
        string legacyRecovery=Path.Combine(Path.GetDirectoryName(root)!,"cloud-recovery",Store.Hash(Store.Serialize(new{model,system=legacySystem??system,user=legacyUser??user,output}))+".json");
        if(canReduce&&(File.Exists(recovery)||File.Exists(legacyRecovery)))reasoning=false;
        try{return await CompleteAttempt(model,system,user,output,stage,root,progress,token,reasoning,canStart,allowPartialOutput,schema,legacySystem,legacyUser,sendAttempts,reserveSend,overview);}
        catch(IncompleteResponseException ex)when(canReduce&&reasoning&&ex.Reason=="reasoning_length")
        {
            token.ThrowIfCancellationRequested();
            Store.Write(recovery,new{stage,Reason=ex.Reason,Reasoning=false,Time=DateTimeOffset.UtcNow});
            AppLog.Write("cloud.reasoning.recovery",new{model.Provider,model.Name,stage,OutputLimit=output,Recovery=recovery});
            progress?.Report(new(stage,"Лимит потрачен на рассуждение без ответа. Повторяю один раз с уменьшенным рассуждением."));
            return await CompleteAttempt(model,system,user,output,stage,root,progress,token,false,canStart,allowPartialOutput,schema,legacySystem,legacyUser,sendAttempts,reserveSend,overview);
        }
    }
    async Task<ModelReply> CompleteAttempt(ModelInfo model,string system,string user,int output,string stage,string root,
        IProgress<ProgressInfo>? progress,CancellationToken token,bool reasoning,Func<bool>? canStart,bool allowPartialOutput,object? schema,string? legacySystem,string? legacyUser,int sendAttempts,Action? reserveSend,bool overview)
    {
        var ollama=model.Provider=="ollama";
        var messages=new[]{new{role="system",content=system},new{role="user",content=user}};
        var payload=new Dictionary<string,object?>{["model"]=model.InstanceId,["messages"]=messages,["stream"]=false};
        if(ollama)
        {
            payload["format"]="json";
            payload["options"]=new{num_predict=output,temperature=.15};
            if(model.SupportsReasoningOff)
            {
                if(thinkingValues.TryGetValue(model.Key,out var values))
                {
                    var boolean=values.FirstOrDefault(v=>v.ValueKind==(reasoning?JsonValueKind.True:JsonValueKind.False));
                    var level=values.FirstOrDefault(v=>v.ValueKind==JsonValueKind.String&&v.GetString()==(reasoning?"high":"low"));
                    if(boolean.ValueKind!=JsonValueKind.Undefined)payload["think"]=boolean;
                    else if(level.ValueKind!=JsonValueKind.Undefined)payload["think"]=level;
                }
                else payload["think"]=model.Name.StartsWith("gpt-oss",StringComparison.Ordinal)?(object)(reasoning?"high":"low"):reasoning;
            }
        }
        else
        {
            payload["stream"]=true;payload["stream_options"]=new{include_usage=true};
            // Every current BookAbout analysis/retelling protocol returns JSON.
            payload["response_format"]=new{type="json_object"};
            payload["max_completion_tokens"]=output;payload["store"]=false;
            if(model.Name.StartsWith("gpt-5",StringComparison.Ordinal)||model.Name.StartsWith("gpt-6",StringComparison.Ordinal))
            {
                if (!model.Name.Contains("chat-latest", StringComparison.Ordinal))
                {
                    bool quickLuna = model.Name == StageModels.Luna && overview;
                    payload["reasoning_effort"] = quickLuna ? "none" : reasoning ? "medium" : "low";
                }
            }
            else payload["temperature"]=.15;
        }
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var identity=new{provider=model.Provider,payload};var hash=Store.Hash(Store.Serialize(identity));
        var cache=Path.Combine(Path.GetDirectoryName(root)!,"cloud-response-cache",hash+".json");
        string legacyCache=cache;
        if(legacySystem!=null||legacyUser!=null){
            var legacyPayload=new Dictionary<string,object?>(payload){["messages"]=new[]{new{role="system",content=legacySystem??system},new{role="user",content=legacyUser??user}}};
            legacyCache=Path.Combine(Path.GetDirectoryName(root)!,"cloud-response-cache",Store.Hash(Store.Serialize(new{provider=model.Provider,payload=legacyPayload}))+".json");
        }
        if(!ollama&&schema!=null&&NativeSchema.Supported(model.Name)){
            payload["response_format"]=new{type="json_schema",json_schema=new{name="bookabout",strict=true,schema=NativeSchema.Prepare(schema)}};
            hash=Store.Hash(Store.Serialize(new{provider=model.Provider,payload}));
            cache=Path.Combine(Path.GetDirectoryName(root)!,"cloud-response-cache",hash+".json");
        }
        using var flight=await RequestExecutor.Lock(Path.GetFullPath(cache),token);
        string readCache=!File.Exists(cache)&&File.Exists(legacyCache)?legacyCache:cache;
        var path=Path.Combine(root,"requests",Guid.NewGuid().ToString("N"));
        Store.Write(path+".cloud-request.json",new{stage,provider=model.Provider,payload});
        if(File.Exists(readCache))
        {
            var saved=Store.Read<ModelReply>(readCache);
            if(!saved.Truncated||allowPartialOutput){AppLog.Write("model.request.completed",new{stage,RequestId=Path.GetFileName(path),CacheHit=true,ElapsedMs=timer.ElapsedMilliseconds,RequestBytes=0,ResponseBytes=0});Store.Write(path+".usage.json",new{stage,reused=true,source=readCache});return saved;}
        }
        if(canStart is not null&&!canStart())throw new InvalidDataException("Новые запросы этого этапа остановлены после ошибки.");
        using var queued=await Queue(model.Provider,model.InstanceId??model.Name).Enter((int)Math.Ceiling((system.Length+user.Length)/1.8)+output,token);
        if(ollama)await ollamaSlot.WaitAsync(token);
        var running=Interlocked.Increment(ref active);
        progress?.Report(new(stage,model.Provider+": запрос "+stage,ActiveRequests:running));
        try
        {
            if(canStart is not null&&!canStart())throw new InvalidDataException("Ожидавший запрос остановлен после ошибки.");
            reserveSend?.Invoke();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(GenerationTimeouts.Total);
            string? charge=ollama?null:RetellingAccounting.StartCharge(model.Name);
            using var bookCharge = ollama || string.IsNullOrWhiteSpace(apiKey) ? null : BookLunaAccounting.Start(model.Name);
            using var fictionCharge = ollama || string.IsNullOrWhiteSpace(apiKey) ? null : BookLunaAccounting.StartFiction(model.Name);
            int? estimatedInput = null;
            if (progress != null && model.Name == StageModels.Luna && overview)
            {
                estimatedInput = GptTokenCounter.Count(system + "\n" + Store.Serialize(payload["response_format"]), user);
                progress.Report(new(stage, "", running)
                {
                    EstimatedUsd = RetellingAccounting.Price(model.Name, estimatedInput.Value, 0, 0, "default", out _, out _, out _)
                });
            }
            void TransportRetry(){if(!ollama)charge=RetellingAccounting.StartCharge(model.Name);bookCharge?.Retry();fictionCharge?.Retry();}
            var url=ollama?"http://127.0.0.1:11434/api/chat":"https://api.openai.com/v1/chat/completions";
            JsonDocument document;
            try
            {
                document = ollama ? await Send(model.Provider,HttpMethod.Post,url,payload,timeout.Token,path,stage,progress)
                    : await StreamOpenAi(payload,path,stage,progress,timeout.Token,TransportRetry,sendAttempts,estimatedInput);
            }
            catch (OpenAiBalanceExhaustedException error) when (error.RejectedOnFirstAttempt)
            {
                RetellingAccounting.RejectCharge(charge);
                MelloMeter.Current?.Charge(path, 0);
                bookCharge?.Reject();
                fictionCharge?.Reject();
                throw;
            }
            using var json = document;
            var data=json.RootElement;ModelReply reply;
            Store.Text(path+".cloud-response.json",data.GetRawText());
            if(ollama)
            {
                if(!data.TryGetProperty("done",out var done)||!done.GetBoolean())throw new IncompleteResponseException("Ollama не завершила ответ.");
                reply=new(data.GetProperty("message").GetProperty("content").GetString()??"",Number(data,"prompt_eval_count"),Number(data,"eval_count"),0,
                    data.TryGetProperty("done_reason",out var reason)&&reason.GetString()=="length");
            }
            else
            {
                var choice=data.GetProperty("choices")[0];var message=choice.GetProperty("message");
                var usage=data.GetProperty("usage");var finish=choice.GetProperty("finish_reason").GetString();
                int promptTokens = Number(usage, "prompt_tokens"), outputTokens = Number(usage, "completion_tokens");
                int cachedTokens = usage.TryGetProperty("prompt_tokens_details", out var cached) ? Number(cached, "cached_tokens") : 0;
                string serviceTier = data.TryGetProperty("service_tier", out var tier) && tier.ValueKind == JsonValueKind.String ? tier.GetString()! : "default";
                if ((bookCharge != null || fictionCharge != null || MelloMeter.Current != null) && usage.ValueKind == JsonValueKind.Object &&
                    usage.TryGetProperty("prompt_tokens", out var billedInput) && billedInput.ValueKind == JsonValueKind.Number && billedInput.TryGetInt64(out long knownInput) &&
                    usage.TryGetProperty("completion_tokens", out var billedOutput) && billedOutput.ValueKind == JsonValueKind.Number && billedOutput.TryGetInt64(out long knownOutput))
                {
                    MelloMeter.Current?.Charge(path, RetellingAccounting.Price(model.Name, knownInput, cachedTokens, knownOutput, serviceTier, out _, out _, out _));
                    bookCharge?.Complete(knownInput, cachedTokens, knownOutput, serviceTier);
                    fictionCharge?.Complete(knownInput, cachedTokens, knownOutput, serviceTier);
                }
                RetellingAccounting.CompleteCharge(charge, promptTokens, cachedTokens, outputTokens, serviceTier);
                if(finish is not ("stop" or "length"))throw new InvalidDataException("OpenAI остановил ответ: "+finish);
                if(message.TryGetProperty("refusal",out var refusal)&&refusal.ValueKind==JsonValueKind.String)throw new InvalidDataException("OpenAI отказался выполнить запрос: "+refusal.GetString());
                var reasoningTokens=usage.TryGetProperty("completion_tokens_details",out var details)?Number(details,"reasoning_tokens"):0;
                reply=new(message.GetProperty("content").GetString()??"",promptTokens,outputTokens,reasoningTokens,finish=="length"){
                    CachedInputTokens=cachedTokens,ReportedModel=data.TryGetProperty("model",out var served) && served.ValueKind==JsonValueKind.String ? served.GetString() : model.Name};
            }
            Store.Write(path+".usage.json",new{stage,provider=model.Provider,reply.InputTokens,reply.OutputTokens,reply.ReasoningTokens,reply.CachedInputTokens,reply.Truncated,ElapsedMs=timer.ElapsedMilliseconds});
            AppLog.Write("model.request.completed",new{stage,RequestId=Path.GetFileName(path),CacheHit=false,ElapsedMs=timer.ElapsedMilliseconds,reply.InputTokens,reply.OutputTokens,reply.CachedInputTokens,reply.ReasoningTokens});
            bool empty=string.IsNullOrWhiteSpace(reply.Text);
            bool thinkingOnly=ollama&&empty&&reply.Truncated&&data.GetProperty("message").TryGetProperty("thinking",out var thinking)&&
                thinking.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(thinking.GetString());
            if(thinkingOnly){
                AppLog.Write("cloud.reasoning.limit",new{model.Provider,model.Name,stage,reply.InputTokens,reply.OutputTokens,OutputLimit=output,Response=path+".cloud-response.json"});
                throw new IncompleteResponseException($"Ollama: весь лимит ответа ({reply.OutputTokens} токенов) потрачен на рассуждение; итоговый текст не получен. Этап: {stage}. Ответ сохранён.","reasoning_length");
            }
            if(empty&&reply.Truncated)throw new IncompleteResponseException("Модель достигла лимита до выдачи текста: "+stage,"length");
            if(empty)throw new IncompleteResponseException("Модель завершила запрос без текста: "+stage,"empty_output");
            Store.Write(cache,reply);
            if(reply.Truncated&&!allowPartialOutput)throw new IncompleteResponseException("Ответ достиг лимита: "+stage,"length");
            if (!ollama && !reply.Truncated) InferenceReceipt.DiscardSuccessfulStream(path + ".events.txt");
            return reply;
        }
        finally
        {
            var left=Interlocked.Decrement(ref active);if(ollama)ollamaSlot.Release();
            progress?.Report(new(stage,"Запрос завершён: "+stage,ActiveRequests:left));
        }
    }
    static int Number(JsonElement value,string field)=>value.TryGetProperty(field,out var n)&&n.TryGetInt32(out var result)?result:0;
    public static bool RepeatingOutput(string text)
        => RepeatingOutput(text.AsSpan());

    internal static bool RepeatingOutput(ReadOnlySpan<char> text)
    {
        if(text.Length<512)return false;
        // Detect both repeated prose and punctuation loops; ignore the earlier valid prefix.
        var tail=text[Math.Max(0,text.Length-2048)..];
        for(var period=1;period<=256;period++)
        {
            var count=Math.Max(512,period*8);if(count>tail.Length)continue;
            var segment=tail[^count..];var repeated=true;
            for(var i=period;i<segment.Length;i++)if(segment[i]!=segment[i-period]){repeated=false;break;}
            if(repeated)return true;
        }
        return false;
    }
    async Task<JsonDocument> StreamOpenAi(Dictionary<string,object?> payload,string path,string stage,IProgress<ProgressInfo>? progress,
        CancellationToken token,Action? transportRetry=null,int sendAttempts=MaxSendAttempts,int? estimatedInput=null)
    {
        if(string.IsNullOrWhiteSpace(apiKey))throw new InvalidOperationException("Введите и сохраните ключ OpenAI в форме приложения.");
        InferenceReceipt? receipt = null;
        using var tracking = MelloMeter.Current?.TrackRequest(path);
        using var response=await SendWithRecovery("openai",HttpMethod.Post,"https://api.openai.com/v1/chat/completions",payload,path,stage,progress,token,transportRetry,sendAttempts,r=>receipt=r);
        using var stream=await response.Content.ReadAsStreamAsync(token);using var reader=new StreamReader(stream);
        string streamPath = path + ".events.txt";
        using var events=new StreamWriter(streamPath,false,new UTF8Encoding(false));
        var content=new StringBuilder();var refusal=new StringBuilder();string? finish=null;JsonElement? usage=null;string? serviceTier=null;
        var completed=false;var last=DateTime.UtcNow;
        string? servedModel = null;
        long lastMeter = System.Diagnostics.Stopwatch.GetTimestamp();
        var inspection=new char[2048];
        using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
        try{
        while(true)
        {
            idle.CancelAfter(StreamIdleTimeout);
            var line=await reader.ReadLineAsync(idle.Token);if(line==null)break;
            events.WriteLine(apiKey.Length>0?line.Replace(apiKey,"[скрыто]",StringComparison.Ordinal):line);
            if(!line.StartsWith("data:",StringComparison.Ordinal))continue;
            var raw=line[5..].Trim();if(raw=="[DONE]"){completed=true;break;}if(raw.Length==0)continue;
            using var packet=JsonDocument.Parse(raw);var data=packet.RootElement;
            if (servedModel == null && data.TryGetProperty("model",out var served) && served.ValueKind == JsonValueKind.String)
                servedModel = served.GetString();
            if(data.TryGetProperty("error",out var error))
                ThrowError("openai",400,error.GetRawText(),response.RequestMessage?.RequestUri?.AbsoluteUri ?? "");
            if(data.TryGetProperty("service_tier",out var st)&&st.ValueKind==JsonValueKind.String)serviceTier=st.GetString();
            if(data.TryGetProperty("usage",out var u)&&u.ValueKind==JsonValueKind.Object)usage=u.Clone();
            if(data.TryGetProperty("choices",out var choices))foreach(var choice in choices.EnumerateArray())
            {
                if(choice.GetProperty("index").GetInt32()!=0)continue;
                if(choice.TryGetProperty("finish_reason",out var f)&&f.ValueKind==JsonValueKind.String)finish=f.GetString();
                if(choice.TryGetProperty("delta",out var delta))
                {
                    if(delta.TryGetProperty("content",out var chunk)&&chunk.ValueKind==JsonValueKind.String)
                    {
                        content.Append(chunk.GetString());
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastMeter).TotalMilliseconds >= 300)
                        {
                            lastMeter = System.Diagnostics.Stopwatch.GetTimestamp();
                            MelloMeter.Current?.Stream(path, content.Length);
                        }
                    }
                    if(delta.TryGetProperty("refusal",out var r)&&r.ValueKind==JsonValueKind.String)refusal.Append(r.GetString());
                }
            }
            int tailLength=Math.Min(content.Length,inspection.Length);
            content.CopyTo(content.Length-tailLength,inspection,0,tailLength);
            if(RepeatingOutput(inspection.AsSpan(0,tailLength)))
            {
                Store.Text(path+".partial.txt",content.ToString());
                throw new IncompleteResponseException("OpenAI: повторяющийся ответ остановлен досрочно; он не принят как результат. Этап: "+stage,"repetition");
            }
            if((DateTime.UtcNow-last).TotalSeconds>=2)
            {
                events.Flush();last=DateTime.UtcNow;
                if (progress != null)
                {
                    decimal? estimate = estimatedInput is int input ? RetellingAccounting.Price(StageModels.Luna,
                        input, 0, GptTokenCounter.CountText(content.ToString()), serviceTier ?? "default", out _, out _, out _) : null;
                    progress.Report(new(stage,$"OpenAI формирует ответ: {content.Length:N0} символов.",
                        ActiveRequests:Volatile.Read(ref active)) { EstimatedUsd = estimate });
                }
            }
        }
        }catch(Exception error){receipt?.Complete(token.IsCancellationRequested ? "cancelled" : error is IncompleteResponseException incomplete ? incomplete.Reason : error.GetType().Name,usage);if(content.Length>0)Store.Text(path+".partial.txt",content.ToString());throw;}
        events.Flush();
        if(!completed||finish is null||usage is null){receipt?.Complete("connection_closed",usage);if(content.Length>0)Store.Text(path+".partial.txt",content.ToString());throw new IncompleteResponseException("Поток OpenAI оборвался до завершения: "+stage);}
        var finalUsage = usage.Value;
        long inputCount = Number(finalUsage,"prompt_tokens"), outputCount = Number(finalUsage,"completion_tokens");
        long cachedCount = finalUsage.TryGetProperty("prompt_tokens_details",out var inputDetails) &&
            inputDetails.ValueKind == JsonValueKind.Object ? Number(inputDetails,"cached_tokens") : 0;
        decimal? price = finalUsage.TryGetProperty("prompt_tokens",out _) && finalUsage.TryGetProperty("completion_tokens",out _) ?
            RetellingAccounting.Price(payload["model"]?.ToString() ?? "",inputCount,cachedCount,outputCount,serviceTier ?? "default",out _,out _,out _) : null;
        receipt?.Complete(finish,finalUsage,usd:price);
        return JsonDocument.Parse(Store.Serialize(new{model=servedModel ?? payload["model"]?.ToString(),service_tier=serviceTier,choices=new[]{new{index=0,finish_reason=finish,message=new{role="assistant",content=content.ToString(),refusal=refusal.Length>0?refusal.ToString():null}}},usage=usage.Value}));
    }
    void ThrowError(string provider,int status,string text,string url)
    {
        var safe=Regex.Replace(text,@"sk-[A-Za-z0-9_\-]+","[скрыто]");
        if(apiKey.Length>0)safe=safe.Replace(apiKey,"[скрыто]",StringComparison.Ordinal);
        if(safe.Length>1500)safe=safe[..1500];
        if(safe.Contains("context",StringComparison.OrdinalIgnoreCase)&&(safe.Contains("exceed",StringComparison.OrdinalIgnoreCase)||safe.Contains("length",StringComparison.OrdinalIgnoreCase)))throw new ModelContextException(safe);
        var hint=status switch{401 when provider=="openai"=>"Проверьте ключ OpenAI.",401 when url.StartsWith("https://ollama.com/",StringComparison.Ordinal)=>"Удалённый каталог Ollama требует авторизации.",401=>"Войдите в аккаунт Ollama на этом компьютере командой ollama signin, затем повторите проверку.",403=>"Нет доступа к модели на вашем тарифе.",402 or 429=>"Лимит аккаунта или частоты запросов исчерпан. Покупка кредитов автоматически не выполняется.",>=500=>"Ошибка сервиса. Готовые результаты сохранены; продолжение использует кеш.",_=>""};
        throw new HttpRequestException($"{provider} HTTP {status}. {hint} {safe}",null,(System.Net.HttpStatusCode)status);
    }
    async Task<JsonDocument> Send(string provider,HttpMethod method,string url,object? payload,CancellationToken token,string? path=null,string stage="model",IProgress<ProgressInfo>? progress=null)
    {
        HttpResponseMessage response;
        try{response=await SendWithRecovery(provider,method,url,payload,path??Path.Combine(AppLog.Folder,"http",Guid.NewGuid().ToString("N")),stage,progress,token);}
        catch(HttpRequestException ex)when(provider=="ollama"&&url.Contains("127.0.0.1")&&ex.StatusCode is null)
        {throw new HttpRequestException("Ollama недоступна. Запустите приложение Ollama и войдите в свой бесплатный аккаунт.");}
        using(response)
        {
            var text=await response.Content.ReadAsStringAsync(token);
            return JsonDocument.Parse(text);
        }
    }
}


