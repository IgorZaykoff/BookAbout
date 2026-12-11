// Собирает события по частям книги и сохраняет граф. Для восстановления связывает папку результата с
// подготовкой, моделью и исходным графом персонажей.

using System.Text.Json;
using System.Text.Encodings.Web;
namespace BookForm;

public static class EventAnalysis
{
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    public static string Fingerprint(KinshipGraph people)=>ResultStore.Hash(JsonSerializer.Serialize(new{people.BookId,people.ChunkHash,people.Version,people.Provider,people.Model,
        people.Characters,people.Redirects,people.Importance}));
    public static string Folder(string chunks,KinshipGraph people,string provider,string model)=>Path.Combine(chunks,"events",ResultStore.Hash(EventProtocol.Version+"|"+Fingerprint(people)+"|"+provider+"|"+model+PromptCatalog.Revision(PromptRoute.LiteraryTools)));
    public static async Task<EventGraph> Run(BookDocument book,IReadOnlyList<TextChunk> chunks,string chunkFolder,KinshipGraph people,
        string provider,string model,IKinshipModel llm,IProgress<string>? progress,Action<EventGraph>? updated,CancellationToken token,IProgress<ProcessingProgress>? measured=null,bool buildUnderstandingForCompleted=false,string? embedding=null)
    {
        if(!people.Complete || !people.ImportanceFinal)throw new InvalidDataException("Сначала завершите определение героев и разбор неоднозначностей.");
        if(people.BookId!=ResultStore.BookId(book)||people.ChunkHash!=KinshipAnalysis.ChunkHash(chunks))throw new InvalidDataException("Реестр персонажей относится к другому тексту или разбиению.");
        string folder=Folder(chunkFolder,people,provider,model),journal=Path.Combine(folder,"journal"),jobs=Path.Combine(folder,"jobs");
        Directory.CreateDirectory(journal);Directory.CreateDirectory(jobs);
        using var guard=new FileStream(Path.Combine(folder,"run.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        string fingerprint=Fingerprint(people);
        string meta=JsonSerializer.Serialize(new{EventProtocol.Version,people.BookId,people.ChunkHash,CharacterFingerprint=fingerprint,provider,model});
        string metadata=Path.Combine(folder,"run-info.json");
        if(File.Exists(metadata)&&ResultStore.ReadText(metadata)!=meta)throw new InvalidDataException("Параметры сохранённого анализа событий отличаются.");
        ResultStore.Text(metadata,meta);ResultStore.Write(Path.Combine(folder,"characters.json"),people);
        ResultStore.Text(Path.Combine(folder,"system-prompt.txt"),EventProtocol.Instructions);
        ResultStore.Write(Path.Combine(chunkFolder,"latest-events.json"),new{Folder=folder});
        var logical=File.Exists(Path.Combine(chunkFolder,"logical-blocks.json"))?ResultStore.Read<LogicalBlockIndex>(Path.Combine(chunkFolder,"logical-blocks.json")):LogicalBlocks.Build(book);
        string planPath=Path.Combine(folder,"plan.json");var plan=File.Exists(planPath)?ResultStore.Read<List<StoryWork>>(planPath):StoryText.Plan(book,chunks,logical);
        ResultStore.Write(planPath,plan);
        var planned=plan.ToLookup(w=>w.Key,StringComparer.Ordinal);
        var records=new Dictionary<string,EventRecord>();int sequence=0;
        var graph=new EventGraph(EventProtocol.Version,people.BookId,fingerprint,people.ChunkHash,0,plan.Count,false,[],[],[],[],[],[],[],[]);
        var seed=graph;var hashes=new List<string>();var ordered=new List<EventRecord>();
        foreach(var file in Directory.GetFiles(journal,"*.json").Order(StringComparer.Ordinal))
        {
            if(Path.GetFileName(file)!=(++sequence).ToString("D8")+".json")throw new InvalidDataException("Нарушен порядок журнала событий.");
            var record=ResultStore.Read<EventRecord>(file);
            if(record.Kind is not ("main" or "review") || !records.TryAdd(record.Key,record))throw new InvalidDataException("Нарушена уникальность событий журнала.");
            if(record.Kind=="main"){
                string savedWork=JsonSerializer.Serialize(record.Work);
                if(!planned[record.Work.Key].Any(w=>JsonSerializer.Serialize(w)==savedWork))throw new InvalidDataException("Сохранённая порция событий не соответствует плану.");
            }
            ordered.Add(record);hashes.Add(JournalCheckpoint.Next(hashes.LastOrDefault()??"",record));
        }
        int offset=0;if(JournalCheckpoint.TryRead<EventGraph>(folder,seed,hashes,out var checkpoint,out offset))graph=checkpoint;
        foreach(var record in ordered.Skip(offset))graph=EventReducer.Apply(graph,record.Delta,record.Work,book,chunks,people);
        graph=graph with{Completed=records.Values.Count(r=>r.Kind=="main")};updated?.Invoke(graph);
        // Passive reuse keeps legacy results intact. An explicit UI analysis also builds
        // the new whole-book interpretation from the existing extraction journal.
        string savedPath=Path.Combine(folder,"events.json");
        if(File.Exists(savedPath)){
            var saved=ResultStore.Read<EventGraph>(savedPath);
            bool matches=saved.BookId==graph.BookId&&saved.CharacterFingerprint==fingerprint&&saved.Completed==graph.Completed&&saved.Total==plan.Count;
            bool current=saved.Understanding is {Complete:true}&&saved.Understanding.Policy==EventUnderstandingProtocol.Policy&&saved.Understanding.GroundingPolicy==EventUnderstandingGrounding.Policy;
            if(saved.Complete&&matches&&(current||saved.Understanding==null&&!buildUnderstandingForCompleted)){
                AppLog.Write("events.analysis.reuse",new{saved.Completed,saved.Total,WholeBookUnderstanding=current});updated?.Invoke(saved);return saved;
            }
            if(saved.Complete&&matches&&buildUnderstandingForCompleted){
                string snapshot=Path.Combine(folder,"history","events-"+ResultStore.Hash(JsonSerializer.Serialize(saved))+".json");
                if(!File.Exists(snapshot))ResultStore.Write(snapshot,saved);
                AppLog.Write("events.analysis.understanding-upgrade",new{saved.Completed,saved.Total});
                progress?.Report("Все события уже сохранены. Составляется общая картина книги без повторного чтения порций.");
            }
        }
        var workPositions=plan.Select((w,i)=>(w.Key,i)).DistinctBy(k=>k.Key).ToDictionary(k=>k.Key,k=>k.i);
        SourceNeighbours? context=null;
        if(!string.IsNullOrWhiteSpace(embedding) && plan.Any(w=>!records.ContainsKey("main-"+w.Key)))
        {
            var check=new SourcePreflight(book.Text);
            var passages=plan.Select((w,i)=>new SourceNeighbours.Passage(i,w.Lines[0].Start,w.Lines[^1].End,
                check.Slice(w.Lines[0].Start,w.Lines[^1].End,w.Key))).ToArray();
            context=await SourceNeighbours.Build(passages,ResultStore.DefaultRoot,embedding,token);
        }
        int lastSnapshot=sequence;
        var prefetched=new Dictionary<string,(EventDelta? Delta,Exception? Error)>();
        try{
        ImportCachedReviews();
        ResultStore.Write(Path.Combine(folder,"review-policy.json"),new{Policy=EventUnderstandingProtocol.Policy,
            Trigger="Whole-book material uncertainty",LegacyJobs="Cached replies only; unpaid pair jobs retained without execution"});
        for(int i=0;i<plan.Count;i++)
        {
            token.ThrowIfCancellationRequested();var work=plan[i];string key="main-"+work.Key;
            if(records.ContainsKey(key))continue;
            measured?.Report(new("События: чтение текста",graph.Completed,plan.Count));
            progress?.Report($"События: чанк {work.Chunk}, порция {i+1}/{plan.Count}. В графе {graph.Events.Length} событий.");
            EventDelta delta;
            try
            {
                if(!prefetched.ContainsKey(key))await FetchWindow(i);
                var ready=prefetched[key];prefetched.Remove(key);
                if(ready.Error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ready.Error).Throw();
                delta=ready.Delta!;
            }
            catch(Exception ex)when(ex is StoryBudgetException || ex is GenerationInterruptedException{Reason:"length" or "repetition"})
            {
                var parts=StoryText.Split(work,logical);plan.RemoveAt(i);plan.InsertRange(i,parts);ResultStore.Write(planPath,plan);
                graph=graph with{Total=plan.Count};AppLog.Write("events.work.split",new{work.Key,Reason=ex.Message});i--;continue;
            }
            Append(new(key,"main",work,delta));Publish();
        }
        // No local similarity checks: only a view of the entire book can justify a return
        // to a source passage. Existing observations and review decisions stay in the journal.
        token.ThrowIfCancellationRequested();
        measured?.Report(new("События: общая картина и существенные вопросы",0,1));
        graph=graph with{Understanding=await EventUnderstanding.Run(book,chunks,people,graph,plan,folder,llm,progress,token)};
        graph=graph with{Understanding=await EventUnderstandingGrounding.Run(book,graph,graph.Understanding,folder,llm,progress,token)};
        graph=graph with{Complete=graph.Completed==plan.Count&&graph.Understanding.Complete};
        measured?.Report(new("События: чтение текста",graph.Completed,plan.Count));return graph;
        }finally{Publish(true);}

        async Task<EventDelta> Extract(StoryWork work,EventGraph snapshot){
            string key="main-"+work.Key,preparedPath=Path.Combine(folder,"prepared",key+".json");string input;
                if(File.Exists(preparedPath))input=ResultStore.Read<string>(preparedPath);
                else
                {
                    string text=string.Join('\n',work.Lines.Select(l=>l.Text));
                    var persons=StoryMemory.Candidates(people,text,work.Chunk,24);
                    var ranked=EventMemory.Ranked(snapshot,text,persons.Select(p=>p.Id));
                    var earlier=workPositions.TryGetValue(work.Key,out int position)?context?.Earlier(position):null;
                    var semantic=earlier==null?[]:ranked.Where(e=>EventEvidence.All(e)
                        .Any(line=>line.Start<earlier.End && line.End>earlier.Start)).Take(3).ToArray();
                    var events=ranked.Take(21).Concat(semantic).Concat(ranked.Skip(21)).DistinctBy(e=>e.Id).Take(24).ToArray();
                    string Input()=>JsonSerializer.Serialize(new{characters=persons,knownEvents=events.Select(EventMemory.Card),
                        current=Lines(work.Lines),context=Lines(work.Context),boundary=EpisodeBoundary.Build(work,book,people,snapshot),
                        blocks=logical.Blocks.Where(b=>b.Kind=="dialogue"&&work.Lines.Any(l=>l.Start<b.End&&l.End>b.Start)).Select(b=>new{b.Id,b.Paragraphs,b.Status})},Json);
                    string bare=JsonSerializer.Serialize(new{current=Lines(work.Lines),context=Lines(work.Context)},Json);
                    int baseCount=await llm.CountAsync(EventProtocol.Instructions,bare,token);
                    if(baseCount>StoryProtocol.InputLimit)throw new StoryBudgetException(baseCount,StoryProtocol.InputLimit);
                    input=Input();int count=await llm.CountAsync(EventProtocol.Instructions,input,token);
                    while((count>StoryProtocol.InputLimit||count-baseCount>4096)&&(events.Length>0||persons.Length>0))
                    {
                        events=events.Take(events.Length/2).ToArray();persons=persons.Take(persons.Length/2).ToArray();input=Input();count=await llm.CountAsync(EventProtocol.Instructions,input,token);
                    }
                    ResultStore.Write(preparedPath,input);
                }
            return await Request(key,EventProtocol.Instructions,input);
        }
        async Task FetchWindow(int at){
            var snapshot=graph;var window=new List<StoryWork>();var boundaries=new List<EpisodeBoundary>();
            foreach(var work in plan.Skip(at)){
                if(records.ContainsKey("main-"+work.Key))continue;
                var boundary=EpisodeBoundary.Build(work,book,people,snapshot);
                if(window.Count>0&&window.Where((w,n)=>!EpisodeBoundary.Independent(w,boundaries[n],work,boundary)).Any())break;
                window.Add(work);boundaries.Add(boundary);if(window.Count>=Math.Max(1,llm.Parallelism))break;
            }
            AppLog.Write("events.ready-window",new{Ready=window.Count,Remaining=plan.Count-at,Policy="independent-boundaries-v1"});
            var replies=await ParallelWork.Map(window,llm.Parallelism,async work=>{
                try{return (Delta:(EventDelta?)await Extract(work,snapshot),Error:(Exception?)null);}
                catch(Exception ex)when(ex is StoryBudgetException or GenerationInterruptedException{Reason:"length" or "repetition"}){return (Delta:(EventDelta?)null,Error:(Exception?)ex);}
            },token);
            for(int n=0;n<window.Count;n++)prefetched["main-"+window[n].Key]=replies[n];
        }

        object Lines(StoryLine[] lines)=>lines.Select(l=>new{sentence=l.Sentence,paragraph=l.Paragraph,text=l.Text});
        void Append(EventRecord record)
        {
            if(records.ContainsKey(record.Key))return;
            var next=EventReducer.Apply(graph,record.Delta,record.Work,book,chunks,people);
            ResultStore.Write(Path.Combine(journal,(sequence+1).ToString("D8")+".json"),record);
            hashes.Add(JournalCheckpoint.Next(hashes.LastOrDefault()??"",record));
            sequence++;records.Add(record.Key,record);graph=next with{Completed=records.Values.Count(r=>r.Kind=="main"),Total=plan.Count};
        }
        void Publish(bool force=false){
            if(force||graph.Complete||sequence-lastSnapshot>=JournalCheckpoint.Interval){
                ResultStore.Write(Path.Combine(folder,"events.json"),graph);JournalCheckpoint.Save(folder,seed,graph,sequence,hashes.LastOrDefault()??"");lastSnapshot=sequence;
            }
            updated?.Invoke(graph);
        }
        IEnumerable<EventReviewJob> Pending()=>Directory.GetFiles(jobs,"*.json").Order().Select(ResultStore.Read<EventReviewJob>).Where(j=>records.ContainsKey(j.MainKey)&&!records.ContainsKey(j.Key));
        void ImportCachedReviews()
        {
            foreach(var job in Pending()){
                token.ThrowIfCancellationRequested();
                string path=ResponsePath(job.Key,EventProtocol.IdentityInstructions,job.Input);
                if(!File.Exists(path))continue;
                try{
                    var result=EventProtocol.Parse(ResultStore.ReadText(path));
                    using var doc=JsonDocument.Parse(job.Input);var pair=doc.RootElement.GetProperty("pairs")[0];
                    string a=pair.GetProperty("left").GetString()!,b=pair.GetProperty("right").GetString()!;
                    var accepted=(result.Identities??[]).Where(d=>d!=null&&((d.Left==a&&d.Right==b)||(d.Left==b&&d.Right==a))&&d.Decision is "same" or "different" or "uncertain").ToArray();
                    if(accepted.Length>0)Append(new(job.Key,"review",job.Work,new([],[],accepted)));
                }catch(Exception ex)when(ex is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException){
                    // Keep the paid raw response for diagnosis; no automatic repeat request.
                    AppLog.Write("events.legacy-review.invalid",new{job.Key},ex);
                }
            }
            Publish();
        }
        string ResponsePath(string key,string system,string input)=>Path.Combine(folder,"requests",key+"-"+ResultStore.Hash(system+"\n"+input)[..12]+".response.json");
        async Task<EventDelta> Request(string key,string system,string input)
        {
            string path=ResponsePath(key,system,input),prefix=path[..^".response.json".Length];
            string raw=await RequestExecutor.Execute(new(key,system,input,prefix),llm,token,measured);
            return await ReadResponse(raw);
            async Task<EventDelta> ReadResponse(string answer){
                EventDelta Parse(string value){
                    try{return EventProtocol.Parse(value);}
                    catch(InvalidOperationException ex){throw new JsonException("Expected event observation object.",ex);}
                }
                try{return Parse(answer);}
                catch(JsonException){
                    // Preserve accepted legacy responses; repair only a protocol error,
                    // never turn it into new extraction requests for smaller passages.
                    string corrected=await JsonResponseRecovery.Read(answer,prefix,system,input,llm,token,
                        value=>{_ = Parse(value);},measured,key);
                    return Parse(corrected);
                }
            }
        }
    }
}
