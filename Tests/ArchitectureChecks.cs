// Проверяет зависимости артефактов и совместное выполнение одинаковых запросов. Отмена одного
// ожидающего не должна уничтожить результат другого.

using BookForm;
using BookForm.Providers;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class ArchitectureChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("artifact_dependencies_legacy_adoption_and_history",()=>{
            string path=Path.Combine(root,"manifest","ratings.json");ResultStore.Write(path,new[]{"paid"});
            assert(Artifacts.TryRead<string[]>(path,new{Input="a",Policy="v1"},r=>r.Length==1,out _),"Legacy lost");
            assert(ResultStore.Read<ArtifactManifest>(path+".manifest").Legacy,"Legacy provenance missing");
            assert(!Artifacts.TryRead<string[]>(path,new{Input="b",Policy="v1"},_=>true,out _),"Changed input accepted");
            Artifacts.Write(path,new[]{"new"},new{Input="b",Policy="v1"});
            assert(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!,"history")).Any(f=>File.ReadAllText(f).Contains("paid")),"Old paid artifact discarded");
            ResultStore.Write(path,new[]{"tampered"});assert(!Artifacts.TryRead<string[]>(path,new{Input="b",Policy="v1"},_=>true,out _),"Content digest ignored");return Task.CompletedTask;
        });
        await test("executor_singleflight_raw_revalidation_and_cancelled_waiter",async()=>{
            var model=new Model();var request=new GenerationRequest("fixture","system","{}",Path.Combine(root,"executor","one"));
            var owner=RequestExecutor.Execute(request,model,default);using var stop=new CancellationTokenSource();
            var waiter=RequestExecutor.Execute(request,model,stop.Token);var other=RequestExecutor.Execute(request,model,default);
            stop.Cancel();try{await waiter;throw new Exception("Cancelled waiter accepted");}catch(OperationCanceledException){}
            model.Release.SetResult();await Task.WhenAll(owner,other);assert(model.Calls==1,"Duplicate generation");
            int validations=0;await RequestExecutor.Execute(request,model,default,read:r=>{validations++;return Task.FromResult(r);});
            assert(model.Calls==1&&validations==1,"Policy change regenerated raw answer");
            var failure=new Model{Fail=true};var failed=request with{Prefix=Path.Combine(root,"executor","failure")};
            var attempts=Enumerable.Range(0,5).Select(_=>RequestExecutor.Execute(failed,failure,default)).ToArray();failure.Release.SetResult();
            foreach(var attempt in attempts)try{await attempt;throw new Exception("Error hidden");}catch(IOException){}
            assert(failure.Calls==1,"Failed concurrent call retried by waiters");
        });
        await test("context_pack_lossless_and_smaller",()=>{
            string quote=string.Concat(Enumerable.Repeat("Подлинный русский текст свидетельства. ",45));
            string original=SignificanceSession.Serialize(new{source=new[]{new{id="r1",text=quote},new{id="r2",text=quote}},evidence=new{Quote=quote,SourceSentence=quote,MatchedText=quote}});
            string packed=ContextPack.Pack(original);var tree=JsonNode.Parse(packed)!.AsObject();var table=tree["_sourceTable"]!.AsObject();tree.Remove("_sourceTable");
            JsonNode? Expand(JsonNode? n){if(n is JsonObject o){if(o["$source"] is {} id)return table[id.GetValue<string>()]!.DeepClone();foreach(var p in o.ToArray())o[p.Key]=Expand(p.Value)?.DeepClone();}else if(n is JsonArray a)for(int i=0;i<a.Count;i++)a[i]=Expand(a[i])?.DeepClone();return n;}
            assert(JsonNode.DeepEquals(JsonNode.Parse(original),Expand(tree)),"Source or positions changed");
            assert(Encoding.UTF8.GetByteCount(packed)<Encoding.UTF8.GetByteCount(original)/2,"No useful traffic reduction");
            ResultStore.Write(Path.Combine(root,"context-pack-measurement.json"),new{OriginalBytes=Encoding.UTF8.GetByteCount(original),PackedBytes=Encoding.UTF8.GetByteCount(packed)});return Task.CompletedTask;
        });
        await test("normalized_evidence_shared_exact_and_legacy_readable",()=>{
            string text=string.Concat(Enumerable.Repeat("Герой посмотрел на море. ",60));var st=BookStructure.FromText(text);
            var book=new BookDocument("fixture.txt","Таблица","Автор",text,"",st.Paragraphs,st.Boundaries);
            string folder=ResultStore.SaveBook(Path.Combine(root,"evidence"),book);
            var citation=new KinshipCitation(ResultStore.BookId(book),1,1,1,1,0,text.Length,text){SourceSentence=text,MatchedText=text,CheckStatus="exact"};
            var value=new RetellingResult("test",citation.BookId,"fixture","50",text.Length,10,1,1,false,[new("part","",10,[new("Текст.",["s1"])],[],false)],[],Enumerable.Repeat(citation,50).ToArray(),[]);
            string first=Path.Combine(folder,"result.json"),second=Path.Combine(folder,"history","saved.json");
            ResultStore.Write(first,value);ResultStore.Write(second,value);
            assert(File.ReadLines(Path.Combine(folder,"evidence.jsonl")).Count()==1,"Evidence duplicated across results/history");
            assert(JsonSerializer.Serialize(ResultStore.Read<RetellingResult>(second))==JsonSerializer.Serialize(value),"Normalized roundtrip lost content");
            using var stored=JsonDocument.Parse(File.ReadAllText(first));assert(!stored.RootElement.TryGetProperty("Text",out _)&&!stored.RootElement.TryGetProperty("Actual",out _),"Computed prose persisted twice");
            string legacy=Path.Combine(folder,"legacy.json");File.WriteAllText(legacy,JsonSerializer.Serialize(value));assert(ResultStore.Read<RetellingResult>(legacy).Citations[0]==citation,"Legacy citations lost");
            long old=Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value,ResultStore.Json)),compact=new FileInfo(first).Length+new FileInfo(Path.Combine(folder,"evidence.jsonl")).Length;
            assert(compact<old/3,"No useful storage reduction");ResultStore.Write(Path.Combine(root,"evidence-measurement.json"),new{LegacyBytes=old,NormalizedWithTableBytes=compact});
            File.AppendAllText(Path.Combine(folder,"evidence.jsonl"),"{\"broken");ResultStore.Write(second,value);assert(ResultStore.Read<RetellingResult>(second).Citations.Length==50,"Interrupted tail not recovered");return Task.CompletedTask;
        });
        await test("checkpoint_requires_matching_journal_prefix",()=>{
            string folder=Path.Combine(root,"checkpoint");string[] hashes=[JournalCheckpoint.Next("",new{Value=1})];var seed=new{Book="test",Policy="v1"};
            JournalCheckpoint.Save(folder,seed,new{Completed=1},1,hashes[0]);
            assert(JournalCheckpoint.TryRead<JsonElement>(folder,seed,hashes,out var graph,out int offset)&&offset==1&&graph.GetProperty("Completed").GetInt32()==1,"Snapshot unavailable");
            assert(!JournalCheckpoint.TryRead<JsonElement>(folder,seed,new[]{"changed"},out _,out _),"Wrong journal snapshot accepted");
            assert(!JournalCheckpoint.TryRead<JsonElement>(folder,new{Book="other",Policy="v1"},hashes,out _,out _),"Wrong book snapshot accepted");return Task.CompletedTask;
        });
        await test("native_schema_legacy_cache_and_cloud_singleflight",async()=>{
            var handler=new Handler();using var http=new HttpClient(handler);using var cloud=new CloudModelClient(http){OpenAiKey="synthetic"};
            var model=new ModelInfo("openai/"+StageModels.Luna,StageModels.Luna,StageModels.Luna,65536,Provider:"openai");
            string path=Path.Combine(root,"strict","run");object schema=new{type="object",properties=new{ok=new{type="boolean"}},required=new[]{"ok"},additionalProperties=false};
            using var meter=new MelloMeter(new("test","about",0,"",null,0,5,StageModels.Luna,100,0,0,""));
            meter.Report("Обзор","Проверка счётчика");
            Task<ModelReply> Call(string system,object? contract)=>cloud.Complete(model,system,"{}",100,"fixture",path,null,default,false,null,false,contract);
            await Call("legacy",null);await Call("legacy",schema);
            await cloud.Complete(model,"short contract","{}",100,"fixture",path,null,default,false,null,false,schema,legacySystem:"legacy",legacyUser:"{}");
            assert(handler.Bodies.Count==1,"Native schema discarded compatible paid cache");
            await Task.WhenAll(Enumerable.Range(0,5).Select(_=>Call("strict",schema)));assert(handler.Bodies.Count==2,"Concurrent transport sent duplicates");
            var usage=meter.Snapshot().Stages.Single(s=>s.Title=="Обзор");
            assert(usage.Requests==2&&usage.PaidRequests==2&&usage.Dollars>0&&usage.Unpriced==0,"Desktop counted a cached call or lost reported Luna usage");
            using var body=JsonDocument.Parse(handler.Bodies.Last());assert(body.RootElement.GetProperty("response_format").GetProperty("type").GetString()=="json_schema","Native schema unused");
        });
        await test("cloud_idle_timeout_keeps_partial_without_retry",async()=>{
            var handler=new StallHandler();using var http=new HttpClient(handler);using var cloud=new CloudModelClient(http){OpenAiKey="synthetic",StreamIdleTimeout=TimeSpan.FromMilliseconds(50)};
            string folder=Path.Combine(root,"cloud-idle","run");
            try{await cloud.Complete(new("openai/"+StageModels.Luna,StageModels.Luna,StageModels.Luna,65536,Provider:"openai"),"system","{}",100,"idle",folder,null,default,false,null,false);throw new Exception("Idle stream did not stop");}
            catch(OperationCanceledException){}
            assert(handler.Calls==1&&Directory.GetFiles(folder,"*.partial.txt",SearchOption.AllDirectories).Any(p=>File.ReadAllText(p)=="{\"partial\":"),"Partial output lost or generation retried");
        });
        await test("provider_queue_bounds_limits_and_cancellation",async()=>{
            var queue=new ProviderQueue(2);using var a=await queue.Enter(100,default);using var b=await queue.Enter(100,default);
            using var stop=new CancellationTokenSource();var blocked=queue.Enter(100,stop.Token);assert(!blocked.IsCompleted,"Unbounded queue");stop.Cancel();try{await blocked;throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
            assert(ProviderQueue.Duration("1m2.5s")==TimeSpan.FromSeconds(62.5),"Reset interval parsed incorrectly");
            var quota=new ProviderQueue(2);using var response=new HttpResponseMessage(HttpStatusCode.OK);response.Headers.Add("x-ratelimit-remaining-tokens","0");response.Headers.Add("x-ratelimit-reset-tokens","250ms");quota.Observe(response.Headers,200);
            var waiting=quota.Enter(10,default);assert(!waiting.IsCompleted,"Exhausted token budget ignored");using var released=await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        });
        await test("rating_dependencies_reuse_and_changed_context",async()=>{
            string folder=Path.Combine(root,"rating-deps");var fake=new RatingModel();var session=new SignificanceSession(folder,fake,default);
            var objects=Enumerable.Range(1,35).Select(i=>new SignificanceObject("o"+i,"fact","Смысл "+i,[],[])).ToArray();
            var first=await SignificancePreparation.Rate(objects,[new("outline","Контекст",[])],[],folder,session,null,default);int calls=fake.Calls;
            assert(first.Length==35&&calls==2,"Output-budget batching not applied");
            await SignificancePreparation.Rate(objects,[new("outline","Контекст",[])],[],folder,session,null,default);assert(fake.Calls==calls,"Saved ratings regenerated");
            await SignificancePreparation.Rate(objects,[new("outline","Другой контекст",[])],[],folder,session,null,default);assert(fake.Calls>calls,"Changed outline reused stale ratings");
        });
        await test("episode_boundaries_block_shared_actors_and_causes",async()=>{
            var a=new EpisodeBoundary("a",0,10,1,["anna"],["e1"],[],["утро"]);
            var b=new EpisodeBoundary("b",20,30,2,["petr"],["e2"],[],["вечер"]);
            assert(a.Independent(b)&&!a.Independent(b with{Actors=["anna"]})&&!a.Independent(b with{Causes=["e1"]}),"Unsafe independence");
            int active=0,peak=0;var gate=new object();var ordered=await ParallelWork.Map(new[]{a,b},2,async boundary=>{lock(gate){active++;peak=Math.Max(peak,active);}await Task.Delay(boundary.Work=="a"?60:20);lock(gate)active--;return boundary.Work;},default);
            assert(peak==2&&ordered.SequenceEqual(new[]{"a","b"}),"Independent work not concurrent or publication reordered");
        });
        await test("independent_event_window_commits_in_order_and_replays_without_generation",async()=>{
            string text="Анна открыла дверь.\n\nПётр остановил поезд.\n\nМария закрыла окно.";
            var st=BookStructure.FromText(text);var paragraphs=st.Paragraphs;
            var boundaries=paragraphs.Select((p,i)=>new NaturalBoundary(p.Start,"глава","Глава "+i)).ToArray();
            var book=new BookDocument("episodes.txt","Эпизоды","Автор",text,"",paragraphs,boundaries);var index=TextIndex.For(book);
            var chunks=paragraphs.Select((p,i)=>new TextChunk(i+1,p.Start,p.End,p.End,"test",null,text[p.Start..p.End],[])).ToArray();
            var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"fixture","Fixture","fake",KinshipAnalysis.ChunkHash(chunks),3,3,true,
                index.Sentences.Select((line,i)=>new KinshipCharacter("p"+i,new[]{"Анна","Пётр","Мария"}[i],"unknown",[new(ResultStore.BookId(book),i+1,i+1,i+1,1,line.Start,line.End,text[line.Start..line.End])])).ToArray(),[],[]){ImportanceFinal=true};
            string chunkFolder=Path.Combine(root,"episode-window"),folder=EventAnalysis.Folder(chunkFolder,people,"Fixture","fake");
            var works=index.Sentences.Select((line,i)=>new StoryWork("episode"+i,i+1,[new(line.Number,line.ParagraphNumber,line.Start,line.End,text[line.Start..line.End])],[])).ToList();
            ResultStore.Write(Path.Combine(folder,"plan.json"),works);var model=new EpisodeModel();
            try{await EventAnalysis.Run(book,chunks,chunkFolder,people,"Fixture","fake",model,null,null,default);}catch(IOException e)when(e.Message=="stop before synthesis"){}
            assert(model.Peak==3&&model.Extractions==3,"Independent episodes did not overlap");
            var commits=Directory.GetFiles(Path.Combine(folder,"journal"),"*.json").Order().Select(ResultStore.Read<EventRecord>).ToArray();
            assert(commits.Select(c=>c.Work.Key).SequenceEqual(works.Select(w=>w.Key)),"Publication order changed");
            var saved=ResultStore.Read<EventGraph>(Path.Combine(folder,"events.json"));assert(saved.Completed==3&&!saved.Complete,"Failure published completed synthesis");
            try{await EventAnalysis.Run(book,chunks,chunkFolder,people,"Fixture","fake",model,null,null,default);}catch(IOException e)when(e.Message=="stop before synthesis"){}
            assert(model.Extractions==3,"Resume repeated paid extraction");
        });
        await test("literary_evidence_includes_ending_and_preserves_budget",()=>{
            string text=string.Join("\n\n",Enumerable.Range(0,120).Select(i=>$"Глава {i}. "+string.Concat(Enumerable.Repeat("Герой вспоминал дорогу и разговаривал с другом. ",20))));
            var st=BookStructure.FromText(text);var book=new BookDocument("sample.txt","Тест","Автор",text,"",st.Paragraphs,st.Boundaries);var evidence=LiteraryAbout.Evidence(book);
            assert(evidence.Length<=16&&evidence.Sum(e=>e.Text.Length)<=22400&&evidence.Min(e=>e.Start)==0&&evidence.Max(e=>e.End)>text.Length-1500,"Coverage/budget regression");
            assert(evidence.All(e=>e.Text==text[e.Start..e.End]),"Evidence no longer exact");return Task.CompletedTask;
        });
    }
    sealed class Model:IKinshipModel
    {
        public int Calls;public bool Fail;public readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(10);
        public async Task<string> ExtractAsync(string s,string i,CancellationToken t){Interlocked.Increment(ref Calls);await Release.Task.WaitAsync(t);if(Fail)throw new IOException("fixture");return "{}";}
    }
    sealed class RatingModel:IKinshipModel
    {
        public int Calls;public int Parallelism=>4;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(i.Length/2);
        public Task<string> ExtractAsync(string s,string i,CancellationToken t){Interlocked.Increment(ref Calls);using var data=JsonDocument.Parse(i);return Task.FromResult(JsonSerializer.Serialize(new{ratings=data.RootElement.GetProperty("objects").EnumerateArray().Select(o=>new{id=o.GetProperty("Id").GetString(),weight=5,reason="Существенно",essential=false,requires=Array.Empty<string>()}).ToArray()}));}
    }
    sealed class EpisodeModel:IKinshipModel
    {
        public int Extractions,Peak;private int active;private readonly object gate=new();public int Parallelism=>4;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(100);
        public async Task<string> ExtractAsync(string s,string input,CancellationToken t){
            if(s!=EventProtocol.Instructions)throw new IOException("stop before synthesis");
            lock(gate){Extractions++;active++;Peak=Math.Max(Peak,active);}await Task.Delay(80,t);lock(gate)active--;
            return "{\"events\":[],\"links\":[],\"identities\":[]}";
        }
    }
    sealed class StallHandler:HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Calls++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new StallStream())});}
    }
    sealed class StallStream:Stream
    {
        private readonly MemoryStream first=new(Encoding.UTF8.GetBytes("data: "+JsonSerializer.Serialize(new{choices=new[]{new{index=0,delta=new{content="{\"partial\":"}}}})+"\n\n"));
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){if(first.Position<first.Length)return await first.ReadAsync(buffer,token);await Task.Delay(Timeout.Infinite,token);return 0;}
        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)=>ReadAsync(buffer.AsMemory(offset,count),token).AsTask();
        public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();public override void Flush(){}public override long Seek(long o,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long v)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int c)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing)first.Dispose();base.Dispose(disposing);}
    }
    sealed class Handler:HttpMessageHandler
    {
        public readonly List<string> Bodies=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Bodies.Add(await request.Content!.ReadAsStringAsync(token));await Task.Delay(25,token);
            string packet=JsonSerializer.Serialize(new{choices=new[]{new{index=0,delta=new{content="{\"ok\":true}"},finish_reason="stop"}},usage=new{prompt_tokens=10,completion_tokens=5}});
            return new(HttpStatusCode.OK){Content=new StringContent("data: "+packet+"\n\ndata: [DONE]\n\n",Encoding.UTF8,"text/event-stream")};}
    }
}
