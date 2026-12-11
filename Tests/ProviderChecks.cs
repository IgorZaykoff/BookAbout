// Использует подставной HTTP-транспорт для каталога, генерации и ошибок. Отдельно проверяет запрет
// обращения к сети при неподдерживаемом провайдере и ID модели.

using BookForm;
using BookForm.Providers;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

static class ProviderChecks
{
    const string Catalog="{\"data\":[{\"id\":\"gpt-6-luna\"},{\"id\":\"gpt-4.1-mini\"},{\"id\":\"gpt-5\"},{\"id\":\"gpt-4o-audio-preview\"},{\"id\":\"text-embedding-3-small\"}]}";
    static HttpResponseMessage Json(string text,HttpStatusCode status=HttpStatusCode.OK)=>new(status){Content=new StringContent(text,Encoding.UTF8,"application/json")};
    static string Packet(object value)=>"data: "+JsonSerializer.Serialize(value)+"\n\n";
    static HttpResponseMessage Stream(string text="{\"ok\":true}",string finish="stop",bool done=true)=>new(HttpStatusCode.OK){Content=new StringContent(
        Packet(new{choices=new[]{new{index=0,delta=new{content=text},finish_reason=finish}}})+
        Packet(new{choices=Array.Empty<object>(),usage=new{prompt_tokens=31,completion_tokens=17,completion_tokens_details=new{reasoning_tokens=4}}})+
        (done?"data: [DONE]\n\n":""),Encoding.UTF8,"text/event-stream")};
    // Все сценарии этого помощника отправляют одинаковую форму учебного запроса. Благодаря этому в
    // проверках повторов можно сравнить тела отправок и факт обращения к кэшу.
    static Task<ModelReply> Complete(CloudModelClient c,ModelInfo m,string root)=>c.Complete(m,"Return JSON", "Text",8192,"test",root,null,default,true,null,false);
    // Read-only live check: no generation, model pull, book text or plaintext credentials in output.
    public static async Task LiveCatalogs(string root)
    {
        using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(25)};var catalog=new ModelCatalog(http);
        async Task<object> Check(string provider,Func<Task<int>> fetch){try{int count=await fetch();Console.WriteLine(provider+": "+count+" models");return new{Provider=provider,Count=count,Success=true};}catch(Exception e){string error=AppLog.Redact(e.Message);Console.WriteLine(provider+": "+error);return new{Provider=provider,Error=error,Success=false};}}
        var result=await Task.WhenAll(Check("LM Studio",async()=>(await catalog.LmStudio(default)).Language.Length),Check("Ollama",async()=>(await catalog.Ollama(default)).Length),Check("GPT API",async()=>(await catalog.OpenAi(SecretStore.Load(),default)).Length));
        ResultStore.Write(Path.Combine(root,"live-catalogs.json"),result);
    }
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await TransportRecoveryChecks.Run(root,test,assert);
        root=Path.Combine(root,"providers");
        await test("http_520_recovers_luna_without_changing_request",async()=>{
            const string provider="openai";
            int calls=0;var delays=new List<TimeSpan>();
            var handler=new Handler(_=>{
                if(++calls<=2){var response=Json("error code: 520 synthetic-secret",(HttpStatusCode)520);response.Headers.Add("x-request-id","request-"+calls);return response;}
                return Stream();
            });using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(delay,token)=>{delays.Add(delay);token.ThrowIfCancellationRequested();return Task.CompletedTask;}){OpenAiKey="synthetic-secret"};
            var model=CloudModelClient.OpenAiModel(StageModels.Luna);string folder=Path.Combine(root,"http-recovery-"+provider,"run");
            var reply=await Complete(client,model,folder);
            assert(reply.Text=="{\"ok\":true}"&&calls==3&&delays.Count==2&&delays[0].TotalSeconds>=2&&delays[1].TotalSeconds>=4,"HTTP recovery missing or unbounded");
            assert(handler.Requests.Select(r=>r.Body).Distinct().Count()==1,"Retry changed prompt, model or budget");
            var errors=Directory.GetFiles(folder,"*.error.json",SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            assert(errors.Length==2&&errors.All(t=>t.Contains("520")&&t.Contains("request-")&&!t.Contains("synthetic-secret")),"HTTP diagnostics lost or secret exposed");
            await Complete(client,model,folder);assert(calls==3,"Recovered response was not cached");
        });
        await test("http_retries_bounded_and_server_delay_respected",async()=>{
            foreach(bool longDelay in new[]{false,true}){
                var delays=new List<TimeSpan>();var handler=new Handler(_=>{var response=Json("service unavailable",HttpStatusCode.ServiceUnavailable);response.Headers.RetryAfter=new(TimeSpan.FromSeconds(longDelay?120:7));return response;});
                using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(delay,_)=>{delays.Add(delay);return Task.CompletedTask;}){OpenAiKey="synthetic"};
                string folder=Path.Combine(root,"http-exhausted-"+longDelay,"run");
                try{await Complete(client,CloudModelClient.OpenAiModel(StageModels.Luna),folder);throw new Exception("Persistent failure accepted");}
                catch(HttpRequestException error){assert(error.StatusCode==HttpStatusCode.ServiceUnavailable,"Final HTTP status lost");}
                assert(handler.Requests.Count==(longDelay?1:3)&&delays.Count==(longDelay?0:2)&&delays.All(d=>d.TotalSeconds>=7),"Retries exhausted or server minimum ignored");
                assert(Directory.GetFiles(folder,"*.error.json",SearchOption.AllDirectories).Length==handler.Requests.Count,"Failure attempt diagnostics missing");
            }
        });
        await test("http_auth_quota_and_unknown_429_are_not_retried",async()=>{
            foreach(var (status,body) in new[]{(401,"Invalid key"),(403,"Forbidden"),(400,"Bad request"),(429,"{\"error\":{\"code\":\"insufficient_quota\"}}"),(429,"{\"error\":{\"code\":\"project_spend_limit_exceeded\"}}"),(429,"Unknown limit"),(501,"Not implemented")}){
                var handler=new Handler(_=>Json(body,(HttpStatusCode)status));using var http=new HttpClient(handler);
                using var client=new CloudModelClient(http,retryWait:(_,_)=>throw new Exception("Non-transient failure retried")){OpenAiKey="synthetic"};
                try{await Complete(client,CloudModelClient.OpenAiModel(StageModels.Luna),Path.Combine(root,"http-no-retry-"+status+"-"+ResultStore.Hash(body)[..8],"run"));throw new Exception("Error accepted");}catch(HttpRequestException){}
                assert(handler.Requests.Count==1,"Non-transient request repeated");
            }
        });
        await test("http_rate_limit_date_hint_and_cancel_during_backoff",async()=>{
            foreach(bool cancel in new[]{false,true}){
                using var stop=new CancellationTokenSource();int calls=0;
                var handler=new Handler(_=>{if(++calls>1)return Stream();var response=Json("{\"error\":{\"code\":\"rate_limit_exceeded\"}}",HttpStatusCode.TooManyRequests);response.Headers.RetryAfter=new(DateTimeOffset.UtcNow.AddSeconds(10));return response;});
                using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(delay,token)=>{assert(delay.TotalSeconds>=8,"Retry-After date ignored");if(cancel)stop.Cancel();token.ThrowIfCancellationRequested();return Task.CompletedTask;}){OpenAiKey="synthetic"};
                try{await client.Complete(CloudModelClient.OpenAiModel(StageModels.Luna),"System","Text",8192,"test",Path.Combine(root,"http-date-"+cancel,"run"),null,stop.Token,true,null,false);assert(!cancel,"Cancellation ignored");}catch(OperationCanceledException){assert(cancel,"Unexpected cancellation");}
                assert(calls==(cancel?1:2),"Cancellation sent another request or rate limit not recovered");
            }
        });
        await test("http_does_not_retry_broken_stream_or_unclassified_transport",async()=>{
            foreach(bool transport in new[]{false,true}){
                var handler=new Handler(_=>transport?throw new HttpRequestException("Connection lost"):Stream("partial","stop",false));using var http=new HttpClient(handler);
                using var client=new CloudModelClient(http,retryWait:(_,_)=>throw new Exception("Ambiguous request repeated")){OpenAiKey="synthetic"};
                try{await Complete(client,CloudModelClient.OpenAiModel(StageModels.Luna),Path.Combine(root,"http-ambiguous-"+transport,"run"));throw new Exception("Incomplete response accepted");}
                catch(Exception error)when(error is HttpRequestException or IncompleteResponseException){}
                assert(handler.Requests.Count==1,"Potentially completed generation repeated");
            }
        });
        await test("cloud_contract_and_token_count_describe_the_same_request",async()=>{
            const string input="{\"current\":[{\"sentence\":1,\"text\":\"Анна ушла.\"}]}";
            var handler=new Handler(r=>r.Method==HttpMethod.Get?Json(Catalog):Stream("{\"title\":\"Test\",\"synopsis\":\"Test\",\"facts\":[]}"));
            using var http=new HttpClient(handler);using var model=new KinshipModel(http,"GPT API",StageModels.Luna,"synthetic"){TracePrefix=Path.Combine(root,"contract","test")};
            int count=await model.CountAsync(RetellingProtocol.Prepare,input,default);
            await model.ExtractAsync(RetellingProtocol.Prepare,input,default);
            using var body=JsonDocument.Parse(handler.Requests.Last().Body);string sent=body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            var schema=body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
            assert(sent.Contains("OUTPUT CONTRACT")&&schema.GetRawText().Contains("\"evidence\"")&&schema.GetRawText().Contains("\"integer\""),"Cloud model was not told the evidence schema");
            assert(count==GptTokenCounter.Count(sent+"\n"+JsonSerializer.Serialize(schema),input),"Native schema overhead omitted from cloud budget");
        });
        await test("luna_keeps_configured_reasoning_on_extraction_and_semantic_review",async()=>{
            const string name=StageModels.Luna;
            var handler=new Handler(r=>r.Method==HttpMethod.Get?Json(JsonSerializer.Serialize(new{data=new[]{new{id=name}}})):Stream("{\"characters\":[],\"relations\":[],\"identities\":[]}"));
            using var http=new HttpClient(handler);using var model=new KinshipModel(http,"GPT API",name,"synthetic"){TracePrefix=Path.Combine(root,"fast-reasoning-"+name,"test")};
            await model.ExtractAsync(StoryProtocol.Instructions,"{}",default);
            await model.ExtractAsync(StoryProtocol.IdentityInstructions,"{}",default);
            await model.ExtractAsync(StoryProtocol.ImportanceInstructions,"{}",default);
            await model.ExtractAsync(EventProtocol.Instructions,"{}",default);
            await model.ExtractAsync(EventUnderstandingProtocol.Digest,"{}",default);
            await model.ExtractAsync(EventUnderstandingProtocol.Synthesize,"{}",default);
            await model.ExtractAsync(EventUnderstandingProtocol.Verify,"{}",default);
            var levels=handler.Requests.Where(r=>r.Body.Length>0).Select(r=>JsonDocument.Parse(r.Body).RootElement.GetProperty("reasoning_effort").GetString()).ToArray();
            assert(levels.SequenceEqual(Enumerable.Repeat("medium",7)),"Reasoning policy missed extraction or changed final assessment");
        });
        await test("parallel_provider_preparation_fetches_catalog_once",async()=>{
            var handler=new Handler(async _=>{await Task.Delay(20);return Json(Catalog);});using var http=new HttpClient(handler);
            using var model=new KinshipModel(http,"GPT API",StageModels.Luna,"synthetic");
            var budgets=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>model.GetBudgetAsync(default)));
            assert(handler.Requests.Count==1&&budgets.All(b=>b.InputLimit>0),"Concurrent preparation repeated provider requests");
        });
        await test("cloud_json_accepts_outer_fence_without_repairing_content",()=>{
            const string json="{\"participants\":[\"Анна\",\"Борис\"]}";
            foreach(string wrapped in new[]{"```json\n"+json+"\n```","\r\n```JSON\r\n"+json+"\r\n```\r\n","```\n"+json+"\n```"})
                assert(ModelJsonResponse.Unwrap(wrapped)==json,"Complete JSON fence not removed");
            foreach(string raw in new[]{json,"Here is JSON:\n"+json,"```json\n"+json,"```text\n"+json+"\n```","```json\n"+json+"\n```\nExtra prose"})
                assert(ModelJsonResponse.Unwrap(raw)==raw,"Response content was guessed or rewritten");
            try{JsonDocument.Parse(ModelJsonResponse.Unwrap("```json\n{wrong}\n```"));throw new Exception("Invalid JSON accepted");}catch(JsonException){}
            return Task.CompletedTask;
        });
        await test("provider_catalog_and_openai_stream_cache",async()=>{
            var handler=new Handler(r=>r.Method==HttpMethod.Get?Json(Catalog):Stream());using var http=new HttpClient(handler);using var c=new CloudModelClient(http){OpenAiKey="synthetic-secret"};
            var models=await c.Models("openai",default);assert(models.Select(m=>m.Name).SequenceEqual(new[]{StageModels.Luna}),"Non-text models included");
            foreach(var m in models){string folder=Path.Combine(root,m.Name,"run");var reply=await Complete(c,m,folder);assert(reply.Text=="{\"ok\":true}"&&reply.InputTokens==31&&reply.OutputTokens==17&&reply.ReasoningTokens==4,"Stream or usage lost");
                int calls=handler.Requests.Count;assert(await Complete(c,m,folder)==reply&&handler.Requests.Count==calls,"Cached response generated again");
                using var body=JsonDocument.Parse(handler.Requests.Last().Body);var p=body.RootElement;
                assert(p.GetProperty("stream_options").GetProperty("include_usage").GetBoolean()&&!p.GetProperty("store").GetBoolean(),"Wrong stream/storage policy");
                assert(p.GetProperty("max_completion_tokens").GetInt32()==8192&&p.GetProperty("response_format").GetProperty("type").GetString()=="json_object","Output protocol changed");
                assert(p.TryGetProperty("reasoning_effort",out _),"Reasoning parameter routed incorrectly");
            }
            assert(handler.Requests.All(r=>r.Authorized),"Key not attached to OpenAI requests");
            assert(!Directory.GetFiles(root,"*",SearchOption.AllDirectories).Any(p=>File.ReadAllText(p).Contains("synthetic-secret")),"Secret persisted in traces");
        });
        await test("cloud_incomplete_outputs_are_preserved_and_rejected",async()=>{
            foreach(string failure in new[]{"length","disconnect","repetition"}){
                var handler=new Handler(_=>Stream(failure=="repetition"?new string('!',600):"{}",failure=="length"?"length":"stop",failure!="disconnect"));
                using var http=new HttpClient(handler);using var c=new CloudModelClient(http){OpenAiKey="synthetic"};string folder=Path.Combine(root,failure,"run");
                try{await Complete(c,CloudModelClient.OpenAiModel(StageModels.Luna),folder);throw new Exception("Incomplete output accepted");}
                catch(IncompleteResponseException e){assert(e.Reason==(failure=="disconnect"?"connection_closed":failure),"Recovery reason lost");}
                assert(Directory.GetFiles(folder,"*.events.txt",SearchOption.AllDirectories).Any(p=>new FileInfo(p).Length>0),"Partial stream not saved");
            }
        });
        await test("cloud_auth_errors_are_redacted_and_not_retried",async()=>{
            var handler=new Handler(_=>Json("{\"error\":\"Invalid sk-synthetic-key\"}",HttpStatusCode.Unauthorized));using var http=new HttpClient(handler);using var c=new CloudModelClient(http){OpenAiKey="sk-synthetic-key"};
            try{await c.Models("openai",default);throw new Exception("Rejected key accepted");}catch(HttpRequestException e){assert(e.StatusCode==HttpStatusCode.Unauthorized&&!e.Message.Contains("sk-synthetic-key")&&e.Message.Contains("Проверьте ключ"),"Status, hint or redaction lost");}
            assert(handler.Requests.Count==1,"Authorization failure retried");
        });
        await test("common_analysis_adapter_uses_selected_cloud_provider",async()=>{
            const string provider="GPT API";
            var handler=new Handler(r=>r.RequestUri!.AbsolutePath switch{
                "/v1/models"=>Json(Catalog),"/v1/chat/completions"=>Stream("```json\n{\"ok\":true}\n```"),
                _=>throw new Exception("Unexpected provider endpoint")});
            using var http=new HttpClient(handler);using var llm=new KinshipModel(http,provider,StageModels.Luna,"synthetic"){TracePrefix=Path.Combine(root,"adapter-"+provider,"test")};
            var budget=await llm.GetBudgetAsync(default);assert(!budget.Exact&&budget.Capacity>8192,"Cloud budget not available");
            assert(await llm.ExtractAsync("Return JSON","Current text",default)=="{\"ok\":true}","Selected adapter failed");
        });
        await test("thesis_connection_reads_catalogs_without_generation",async()=>{
            var handler = new Handler(request=>{
                if(request.RequestUri!.AbsolutePath=="/api/v2/oauth")
                {
                    assert(request.Method==HttpMethod.Post && request.Headers.Authorization?.Scheme=="Basic","Missing GigaChat OAuth.");
                    return Json(JsonSerializer.Serialize(new {access_token="catalog-token",expires_at=DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()}));
                }
                assert(request.Method==HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/models",StringComparison.Ordinal),
                    "Connection check began generation.");
                return request.RequestUri.Host switch
                {
                    "api.giga.chat" when request.Headers.Authorization?.Parameter=="catalog-token" =>
                        Json("{\"data\":[{\"id\":\"GigaChat-3-Ultra\",\"type\":\"chat\"},{\"id\":\"Embeddings\",\"type\":\"embedding\"}]}"),
                    "polza.ai" when request.Headers.Authorization?.Parameter=="polza-key" =>
                        Json("{\"data\":[{\"id\":\"openai/gpt-6-luna\"},{\"id\":\"openai/gpt-6-luna\"}]}"),
                    "api.aitunnel.ru" when request.Headers.Authorization?.Parameter=="tunnel-key" =>
                        Json("{\"data\":[{\"id\":\"my-preset\"}]}"),
                    "api.openai.com" when request.Headers.Authorization?.Parameter=="gpt-key" => Json(Catalog),
                    "127.0.0.1" when request.Headers.Authorization==null =>
                        Json("{\"models\":[{\"key\":\"local-chat\",\"type\":\"llm\"},{\"key\":\"local-embedding\",\"type\":\"embedding\"}]}"),
                    _=>throw new InvalidOperationException("Unexpected catalog or wrong provider key.")
                };
            });
            using var http=new HttpClient(handler);
            var catalog=new ModelCatalog(http);
            var giga=new GigaChatClient(http,"c3ludGhldGlj");
            assert((await giga.Models(default)).Select(m=>m.Id).SequenceEqual(new[]{"GigaChat-3-Ultra"}),"Wrong GigaChat models.");
            assert((await catalog.Gateway(ThesisGateway.Polza,"polza-key",default)).Select(m=>m.Id)
                .SequenceEqual(new[]{"openai/gpt-6-luna"}),"Polza model slug or deduplication failed.");
            assert((await catalog.Gateway(ThesisGateway.AiTunnel,"tunnel-key",default)).Single().Id=="my-preset","AI Tunnel preset lost.");
            assert((await catalog.OpenAi("gpt-key",default)).Any(m=>m.Id==StageModels.Luna),"GPT catalog missing.");
            assert((await catalog.LmStudio(default)).Language.Single().Id=="local-chat","LM Studio chat catalog missing.");
        });
        await test("forbidden_cloud_models_and_aliases_never_send",async()=>{
            var handler = new Handler(_ => Task.FromException<HttpResponseMessage>(new Exception("Forbidden HTTP request")));
            using var http = new HttpClient(handler);
            using var cloud = new CloudModelClient(http);
            var giga = new GigaChatClient(http,"synthetic");
            using var polza = new ThesisGatewayClient(http,ThesisGateway.Polza,"synthetic");
            using var tunnel = new ThesisGatewayClient(http,ThesisGateway.AiTunnel,"synthetic");
            foreach (Func<Task> request in new Func<Task>[] {
                () => Complete(cloud,CloudModelClient.OpenAiModel("gpt-6.1-terra"),root),
                () => Complete(cloud,CloudModelClient.OpenAiModel(StageModels.Luna) with { InstanceId = "gpt-6.1-terra" },root),
                () => cloud.EnsureReady("ollama/gemma4:31b",null,default),
                () => giga.Complete(GigaChatClient.Ultra,"system","text",128,root,default),
                () => polza.Complete(StageModels.Luna,"system","text",128,root,default),
                () => tunnel.Complete(StageModels.Luna,"system","text",128,root,default) })
            {
                try { await request(); throw new Exception("Forbidden provider accepted"); }
                catch (InvalidOperationException e) when(e.Message.Contains("разрешен",StringComparison.OrdinalIgnoreCase) || e.Message.Contains("запрещен",StringComparison.OrdinalIgnoreCase)) { }
            }
            assert(handler.Requests.Count==0,"Credentials or source text sent to a forbidden provider");
        });
        await test("thesis_workspace_routes_through_the_selected_cloud_provider",async()=>{
            string writer="openai/"+StageModels.Luna;
            var handler=new Handler(request=>request.RequestUri!.AbsolutePath switch
            {
                "/v1/models"=>Json(Catalog),
                "/v1/chat/completions"=>Stream("{\"ok\":true}"),

                _=>throw new InvalidOperationException("Unexpected thesis provider endpoint.")
            });
            using var http=new HttpClient(handler);
            await using var model=new ThesisModelClient(http,"synthetic",writer,StageModels.Defaults(),4096,null);
            var reply=await model.Ask("thesis-workspace", "Return JSON", "Current text", 128,
                Path.Combine(root,"thesis-workspace",ResultStore.Hash(writer)),default);
            using var json=JsonDocument.Parse(reply);
            assert(json.RootElement.GetProperty("ok").GetBoolean(),"No answer for "+writer);

            assert(handler.Requests.Last().Url.EndsWith("/v1/chat/completions",StringComparison.Ordinal),
                "Selected provider was not used.");
            assert(handler.Requests.All(request=>request.Authorized),"Credentials went to the wrong provider.");
        });
        await test("provider_selection_and_both_retelling_methods_in_one_form",()=>{
            var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{try{
                using var form=new BookSettingsForm(false);
                using var context=new WindowsFormsSynchronizationContext();SynchronizationContext.SetSynchronizationContext(context);
                void Restored(){
                    try{
                        var clock=System.Diagnostics.Stopwatch.StartNew();
                        while(!form.ViewRestoration.IsCompleted&&clock.Elapsed<TimeSpan.FromSeconds(10)){Application.DoEvents();Thread.Sleep(1);}
                        assert(form.ViewRestoration.IsCompleted,"Saved view restoration did not finish");form.ViewRestoration.GetAwaiter().GetResult();
                    }finally{SynchronizationContext.SetSynchronizationContext(context);}
                }
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                var combo=Field<System.Windows.Forms.ComboBox>("provider");var models=Field<System.Windows.Forms.ComboBox>("llmModel");
                assert(combo.Items.Cast<object>().Select(x=>x.ToString()).SequenceEqual(new[]{"LM Studio","GPT — OpenAI API"}),"Unexpected provider list");
                foreach(string provider in new[]{"LM Studio","GPT API"}){form.SelectPreviewProvider(provider);models.Items.Add(new ModelOption(provider+"-test",provider+"-test"));models.SelectedIndex=models.Items.Count-1;}
                foreach(string provider in new[]{"LM Studio","GPT API"}){form.SelectPreviewProvider(provider);assert(form.LlmProvider==provider&&form.LlmModel==provider+"-test","Per-provider model selection lost: "+provider);}
                form.SelectPreviewProvider("Ollama");
                assert(form.LlmProvider=="LM Studio"&&form.LlmModel=="LM Studio-test","Saved Ollama provider should fall back to LM Studio");
                var modeLabels=Field<System.Windows.Forms.ComboBox>("retellingMode").Items.Cast<object>().Select(x=>x.ToString()).ToArray();
                assert(Field<System.Windows.Forms.ComboBox>("retellingMethod").Items.Count==2&&modeLabels.SequenceEqual(new[]{"25% оригинала","50% оригинала","75% оригинала","О чём эта книга — полный обзор","О чём эта книга — быстро","Научпоп — тезисы и объяснения"}),"Retelling methods/modes missing");
                // The last-results pointer belongs to Ollama; switching back must find the GPT folder, not that pointer.
                string folder=Path.Combine(root,"ui-results"),text="Анна вернулась.\n";var structure=BookStructure.FromText(text);
                var book=new BookDocument("synthetic.txt","Test","Test",text,"",structure.Paragraphs,structure.Boundaries);
                var chunk=new TextChunk(1,0,text.Length,text.Length,"test",null,text,[]);ResultStore.Write(Path.Combine(folder,"chunk-00001.json"),chunk);
                typeof(BookSettingsForm).GetProperty("LoadedBook")!.SetValue(form,book);
                typeof(BookSettingsForm).GetField("resultsFolder",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(form,folder);
                foreach(string provider in new[]{"GPT API","Ollama"}){
                    string saved=KinshipAnalysis.Folder(folder,KinshipDictionary.LoadDefault(),provider,provider+"-test");
                    var graph=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"test",provider,provider+"-test",KinshipAnalysis.ChunkHash([chunk]),0,1,false,[],[],[]);
                    ResultStore.Write(Path.Combine(saved,"relations.json"),graph);ResultStore.Write(Path.Combine(folder,"latest-kinship.json"),new{Folder=saved});
                }
                form.SelectPreviewProvider("LM Studio");Restored();assert(Field<KinshipGraph?>("kinshipGraph")==null,"Other model graph displayed");
                form.SelectPreviewProvider("GPT API");Restored();assert(Field<KinshipGraph?>("kinshipGraph")?.Provider=="GPT API","GPT result hidden by latest pointer");
                string shared=Path.Combine(root,"shared-graph-inputs");ResultStore.Write(Path.Combine(shared,"chunk-00001.json"),chunk);
                var ready=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"test","Ollama","gemma4:31b",KinshipAnalysis.ChunkHash([chunk]),1,1,true,[],[],[]){ImportanceFinal=true};
                var events=new EventGraph(EventProtocol.Version,ready.BookId,EventAnalysis.Fingerprint(ready),ready.ChunkHash,1,1,true,[],[],[],[],[],[],[],[]);
                string charactersFolder=KinshipAnalysis.Folder(shared,KinshipDictionary.LoadDefault(),ready.Provider,ready.Model),eventsFolder=EventAnalysis.Folder(shared,ready,ready.Provider,ready.Model);
                ResultStore.Write(Path.Combine(charactersFolder,"relations.json"),ready);ResultStore.Write(Path.Combine(shared,"latest-kinship.json"),new{Folder=charactersFolder});
                ResultStore.Write(Path.Combine(eventsFolder,"events.json"),events);ResultStore.Write(Path.Combine(shared,"latest-events.json"),new{Folder=eventsFolder});
                ResultStore.Write(Path.Combine(eventsFolder,"run-info.json"),new{provider=ready.Provider,model=ready.Model});
                string originalPeople=File.ReadAllText(Path.Combine(charactersFolder,"relations.json")),originalEvents=File.ReadAllText(Path.Combine(eventsFolder,"events.json"));
                typeof(BookSettingsForm).GetField("resultsFolder",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(form,shared);
                form.SelectPreviewProvider("LM Studio");Restored();assert(form.ReadyForRetelling,"Switching LLM blocked retelling with finished graphs");
                assert(Field<System.Windows.Forms.Label>("graphSources").Text.Contains("Ollama / gemma4:31b"),"Legacy input provenance hidden");
                foreach(int method in new[]{0,1}){Field<System.Windows.Forms.ComboBox>("retellingMethod").SelectedIndex=method;Restored();assert(form.ReadyForRetelling&&Field<System.Windows.Forms.Button>("createRetelling").Enabled,"Selected retelling method blocked");}
                assert(File.ReadAllText(Path.Combine(charactersFolder,"relations.json"))==originalPeople&&File.ReadAllText(Path.Combine(eventsFolder,"events.json"))==originalEvents,"Switching model modified input graphs");
                SecretStore.VerifyEncryption();completion.SetResult();
            }catch(Exception e){completion.SetException(e);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return completion.Task;
        });
    }
    sealed class Handler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage,Task<HttpResponseMessage>> respond;
        public readonly List<(string Url,string Body,bool Authorized)> Requests=[];
        public Handler(Func<HttpRequestMessage,HttpResponseMessage> respond):this(r=>Task.FromResult(respond(r))){}
        public Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> respond){this.respond=respond;}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken){
            string body=request.Content==null?"":await request.Content.ReadAsStringAsync(cancellationToken);
            lock(Requests)Requests.Add((request.RequestUri!.ToString(),body,request.Headers.Authorization!=null));
            return await respond(request);
        }
    }
}
