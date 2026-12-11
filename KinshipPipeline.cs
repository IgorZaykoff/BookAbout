using System.Text.Json;
namespace BookForm;

public sealed record StoryRequest(string Stage, string System, string Input, int InputTokens, int OutputLimit, string Hash);
public sealed record StoryReviewJob(StoryWork Work, StoryPair[] Pairs);
public sealed record StoryPair(string Left, string Right);
public sealed record StoryRunInfo(string BookId, string ChunkHash, string DictionaryHash, string Provider, string Model, string Version);
public sealed record StoryMainPreparation(StoryWork Work, string System, string Input);
public sealed record StoryReviewPreparation(StoryWork Work, StoryPair[] Pairs, string System, string Input);

public static partial class KinshipAnalysis
{
    public static async Task<KinshipGraph> Run(BookDocument book, IReadOnlyList<TextChunk> chunks, string chunkFolder,
        KinshipDictionary dictionary, string provider, string model, IKinshipModel llm, IProgress<string>? progress,
        Action<KinshipGraph>? updated, CancellationToken token, string mode = "A", LogicalBlockIndex? logicalBlocks = null, IProgress<ProcessingProgress>? measured = null,bool archiveOnly=false)
    {
        string bookId = ResultStore.BookId(book), chunkHash = ChunkHash(chunks);
        string folder = Folder(chunkFolder, dictionary, provider, model, "A"), jobs = Path.Combine(folder, "jobs");
        Directory.CreateDirectory(jobs);
        using var guard = new FileStream(Path.Combine(folder, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        ResultStore.Write(Path.Combine(chunkFolder, "latest-kinship.json"), new { Folder = folder });
        string infoPath = Path.Combine(folder, "run-info.json");
        var info = new StoryRunInfo(bookId, chunkHash, dictionary.Hash, provider, model, Version);
        if (File.Exists(infoPath) && ResultStore.Read<StoryRunInfo>(infoPath) != info)
            throw new InvalidDataException("Сохранённый проход относится к другой книге, разбиению или модели.");
        ResultStore.Write(infoPath, info);
        string blocksPath = Path.Combine(folder, "logical-blocks.json");
        string chunkBlocksPath = Path.Combine(chunkFolder, "logical-blocks.json");
        var logical = logicalBlocks ?? (File.Exists(blocksPath) ? ResultStore.Read<LogicalBlockIndex>(blocksPath) :
            File.Exists(chunkBlocksPath) ? ResultStore.Read<LogicalBlockIndex>(chunkBlocksPath) : LogicalBlocks.Build(book));
        LogicalBlocks.Validate(logical, book);
        if (File.Exists(blocksPath))
        {
            var previousBlocks = ResultStore.Read<LogicalBlockIndex>(blocksPath);
            if (LogicalBlocks.Signature(previousBlocks) != LogicalBlocks.Signature(logical))
                ResultStore.Write(Path.Combine(folder, "block-history", LogicalBlocks.Signature(previousBlocks) + ".json"), previousBlocks);
        }
        ResultStore.Write(blocksPath, logical);
        string planPath = Path.Combine(folder, "plan.json");
        var plan = File.Exists(planPath) ? ResultStore.Read<List<StoryWork>>(planPath) : StoryText.Plan(book, chunks, logical);
        ResultStore.Write(planPath, plan);
        var journal = new StoryJournal(folder);
        // Completed work and prepared requests keep their exact snapshots. Only untouched
        // work acquires the preceding logical exchange, still under the 1200-character limit.
        for (int p = 0; p < plan.Count; p++)
            if (!journal.MainCommits.ContainsKey(plan[p].Key) && !File.Exists(Path.Combine(folder, "prepared", "main-" + plan[p].Key + ".json")))
                plan[p] = plan[p] with { Context = StoryText.Context(book, plan[p].Lines[0].Start, logical) };
        ResultStore.Write(planPath, plan);
        if (journal.Events.Count == 0 && Directory.GetFiles(folder, "commit-*.json").Length > 0)
            throw new InvalidDataException("Найден архив прототипа без упорядоченного журнала. Данные сохранены; этот формат не продолжается как новый проход.");
        var planned = plan.ToDictionary(w => w.Key, StringComparer.Ordinal);
        foreach (var saved in journal.MainCommits.Values)
            if (!planned.TryGetValue(saved.Work.Key, out var work) || !SameWork(saved.Work, work))
                throw new InvalidDataException("Готовая порция журнала не соответствует сохранённому плану.");
        var seed = new KinshipGraph(Version, bookId, dictionary.Hash, provider, model, chunkHash, 0, plan.Count, false, [], [], []);
        var graph = journal.Replay(seed, book, chunks, dictionary);
        measured?.Report(new("Герои и отношения", graph.CompletedUnits, plan.Count));
        updated?.Invoke(graph);
        var appliedReviews = journal.ReviewHashes.ToHashSet(StringComparer.Ordinal);
        var attemptedReviews = new HashSet<string>(StringComparer.Ordinal);
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        string mainSystem = Instructions + dictionary.Prompt;
        ResultStore.Text(Path.Combine(folder, "system-prompt.txt"), mainSystem);
        AppLog.Write("story.run", new { bookId, Version, InputLimit = StoryProtocol.InputLimit, OutputLimit = StoryProtocol.OutputLimit, folder, journalEvents = journal.Events.Count });
        bool backlogRestored = false;
        var fetched = new Dictionary<string,(string? Raw,Exception? Error)>();
        var committedGraph=graph;
        int lastSnapshot=-1;
        int i = 0;
        try{
        await RevalidateArchive();
        if(archiveOnly){Publish(true);return graph;}
        while (i < plan.Count)
        {
            token.ThrowIfCancellationRequested();
            var work = plan[i];
            if (journal.MainCommits.ContainsKey(work.Key)) { i++; continue; }
            string preparationPath = Path.Combine(folder, "prepared", "main-" + work.Key + ".json");
            // An interrupted transaction resumes its exact request before attempting unrelated jobs.
            // Otherwise completed deferred reviews are committed before this new main transaction.
            if (!backlogRestored && !File.Exists(preparationPath)) { await DrainReviews(); backlogRestored = true; }
            progress?.Report($"Чанк {work.Chunk}, порция {i + 1}/{plan.Count}. В реестре {graph.Characters.Length} персонажей.");
            string raw;
            try
            {
                if(!fetched.ContainsKey(work.Key))await FetchWindow();
                var response=fetched[work.Key];fetched.Remove(work.Key);
                if(response.Error is {} error)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                raw=response.Raw!;
            }
            catch (Exception ex) when (ex is StoryBudgetException || ex is GenerationInterruptedException { Reason: "repetition" or "length" })
            {
                SplitCurrent(ex.Message); continue;
            }
            work=StoryFactSafety.Scope(work,ResultStore.Read<StoryMainPreparation>(preparationPath).Input);
            string factWorkPath=Path.Combine(folder,"prepared","facts-"+work.Key+".json");
            if(File.Exists(factWorkPath)){var facts=ResultStore.Read<StoryWork>(factWorkPath);work=work with{FactVerdicts=facts.FactVerdicts,FactContext=facts.FactContext};}
            var delta = StoryProtocol.ReadDelta(raw);
            var before = graph;
            work=await StoryFactReview.Verify(graph,delta,work,dictionary,(system,input)=>Request("fact-check-"+work.Key,system,input),token);
            graph = StoryReducer.Apply(graph, delta, work, book, chunks, dictionary);
            var immediateReviews = new List<StoryReviewResult>();
            // One bounded repair per affected relation sense. Original observations remain in
            // the same journal transaction; repairs use fresh local IDs and source-only context.
            if(RelationSourceRepair.Conflicted(before,delta,work,dictionary).Length>0){
                string repairPath=Path.Combine(jobs,"source-repair-"+ResultStore.Hash(RelationSourceRepair.Version+StoryFactSafety.Version+JsonSerializer.Serialize(new{work.Key,delta}))[..20]+".checked.json");
                StoryReviewResult[] repairs;
                if(File.Exists(repairPath))repairs=ResultStore.Read<StoryReviewResult[]>(repairPath);
                else{
                    progress?.Report($"Порция {i+1}/{plan.Count}: восстановление участников конфликтных связей по оригиналу; модель этапа героев.");
                    repairs=await RelationSourceRepair.RepairConflicts(before,delta,work,dictionary,(system,input)=>Request("source-repair-"+work.Key,system,input),token);
                    ResultStore.Write(repairPath,repairs);
                }
                foreach(var repair in repairs){graph=StoryReducer.Apply(graph,repair.Delta,repair.Work,book,chunks,dictionary);immediateReviews.Add(repair);}
            }
            var pairs = StoryReviewCandidates.Discover(before,graph);
            await RestoreImmediate(work,immediateReviews);
            var restoredPairs=immediateReviews.SelectMany(r=>r.Delta.Identities).Select(d=>StoryReviewCandidates.Pair(graph,d.Left,d.Right)).ToHashSet();
            foreach (var batch in StoryReviewCandidates.Select(graph,pairs).Where(p=>!restoredPairs.Contains(p)).Chunk(8))
            {
                var job = new StoryReviewJob(work, batch);
                string key = "identity-" + work.Key + "-" + ResultStore.Hash(JsonSerializer.Serialize(batch))[..10];
                ResultStore.Write(Path.Combine(jobs, key + ".pending.json"), job);
                await Review(key, job, immediateReviews);
            }
            // This is the single commit point for the main delta and all immediate reviews.
            // A cancellation above leaves raw responses, preparations and review snapshots reusable.
            journal.AppendMain(new(work, delta, immediateReviews.ToArray()));
            i++;
            graph = graph with { CompletedUnits = journal.MainCommits.Count, TotalUnits = plan.Count };
            Publish();

            void SplitCurrent(string reason)
            {
                var parts = StoryText.Split(work, logical);
                plan.RemoveAt(i); plan.InsertRange(i, parts);
                ResultStore.Write(planPath, plan);
                graph = graph with { TotalUnits = plan.Count };
                AppLog.Write("story.work.split", new { work.Key, work.Chunk, Reason = reason });
            }
        }
        await DrainReviews();
        graph = await StoryImportance.Assess(graph, chunks.Count, folder, Request, token, measured,llm.Parallelism);
        graph = graph with
        {
            Complete = graph.ImportanceFinal && !Directory.GetFiles(jobs, "*.pending.json")
                .Any(p => journal.MainCommits.ContainsKey(ResultStore.Read<StoryReviewJob>(p).Work.Key) && !File.Exists(p.Replace(".pending.json", ".done.json")) && !File.Exists(p.Replace(".pending.json", ".superseded.json")))
        };
        committedGraph=graph;return graph;
        }finally{graph=committedGraph with{TotalUnits=plan.Count};Publish(true);}

        async Task RevalidateArchive()
        {
            // Upgrade cached observations, not the entire extraction. Each checked snapshot
            // is journalled; a restart reuses completed checks and cannot erase the archive.
            var legacy=journal.Events.SelectMany(e=>e.Main is {} m?new[]{new StoryReviewResult(m.Work,m.Delta)}.Concat(m.Reviews):e.Reviews)
                .Where(r=>r.Work.KnownIds==null).DistinctBy(StoryJournal.ReviewHash).ToArray();
            string oldGraph=Path.Combine(folder,"relations.json"),backup=Path.Combine(folder,"relations.before-"+StoryFactSafety.Version+".json");
            if(legacy.Length>0&&File.Exists(oldGraph)&&!File.Exists(backup))File.Copy(oldGraph,backup);
            int completed=0;
            foreach(var window in legacy.Chunk(llm.Parallelism)){
                var frozen=graph;
                var checkedRows=await ParallelWork.Map(window,llm.Parallelism,async row=>{
                    string key="archive-facts-"+StoryFactSafety.Version+"-"+StoryJournal.ReviewHash(row)[..20];
                    string done=Path.Combine(jobs,key+".checked.json");
                    if(File.Exists(done))return ResultStore.Read<StoryReviewResult>(done);
                    string[] previousKeys=new[]{"source-admission-v7","source-admission-v6","source-admission-v5","source-admission-v4","source-admission-v3","source-admission-v2"}.Select(version=>"archive-facts-"+version+"-"+StoryJournal.ReviewHash(row)[..20]).ToArray();
                    string previousKey=previousKeys.FirstOrDefault(k=>File.Exists(Path.Combine(jobs,k+".checked.json")))??previousKeys[0];
                    string previousDone=Path.Combine(jobs,previousKey+".checked.json");
                    if(File.Exists(previousDone)){
                        var cached=ResultStore.Read<StoryReviewResult>(previousDone);
                        if(!SameWork(cached.Work,row.Work)||JsonSerializer.Serialize(cached.Delta)!=JsonSerializer.Serialize(row.Delta))throw new InvalidDataException("Сохранённая проверка относится к другим наблюдениям.");
                        // Historical model decisions remain evidence; the new admission rules
                        // are reapplied independently and may veto a previous approval.
                        ResultStore.Write(done,cached);return cached;
                    }
                    string preparation=Path.Combine(folder,"prepared","main-"+row.Work.Key+".json");
                    var scoped=row.Work with{KnownIds=row.Delta.Identities.SelectMany(d=>new[]{d.Left,d.Right}).Distinct().ToArray()};
                    if((row.Delta.Characters.Length>0||row.Delta.Relations.Length>0)&&File.Exists(preparation))scoped=StoryFactSafety.Scope(row.Work,ResultStore.Read<StoryMainPreparation>(preparation).Input);
                    foreach(string prior in previousKeys)scoped=StoryFactReview.RestorePartial(scoped,folder,prior);
                    scoped=StoryFactReview.RestorePartial(scoped,folder,key);
                    var checkedWork=await StoryFactReview.Verify(frozen,row.Delta,scoped,dictionary,(system,input)=>Request(key,system,input),token);
                    var result=row with{Work=checkedWork};ResultStore.Write(done,result);return result;
                },token);
                foreach(var row in checkedRows){
                    string hash=StoryJournal.ReviewHash(row);
                    if(appliedReviews.Add(hash)){graph=StoryReducer.Apply(graph,row.Delta,row.Work,book,chunks,dictionary);journal.AppendReviews([row]);}
                    completed++;
                }
                progress?.Report($"Проверка сохранённых фактов: {completed}/{legacy.Length}. Модель этапа «Герои и отношения», до {llm.Parallelism} потоков.");
                Publish();
            }
        }

        async Task FetchWindow()
        {
            // A bounded immutable registry snapshot. All graph mutations and journal
            // commits still happen in reading order, after the workers have drained.
            var snapshot=graph;
            await llm.GetBudgetAsync(token); // Prepare the provider once before concurrent requests.
            var window=plan.Skip(i).Where(w=>!journal.MainCommits.ContainsKey(w.Key)&&!fetched.ContainsKey(w.Key))
                .Take(llm.Parallelism).ToArray();
            var replies=await ParallelWork.Map(window,llm.Parallelism,async w=>{
                try{
                    string path=Path.Combine(folder,"prepared","main-"+w.Key+".json");
                    StoryMainPreparation prepared;
                    if(File.Exists(path)){
                        prepared=ResultStore.Read<StoryMainPreparation>(path);
                        if(!SameWork(prepared.Work,w))throw new InvalidDataException("Подготовленный запрос не соответствует текущей порции.");
                    }else{
                        var ranked=StoryMemory.RankedCandidates(snapshot,string.Join('\n',w.Lines.Select(l=>l.Text)),w.Chunk);
                        var cards=ranked.Take(48).ToArray();
                        string Input(StoryCard[] selected)=>JsonSerializer.Serialize(new{known=selected,additionalRegistryCandidates=ranked.Length>selected.Length,
                            current=Lines(w.Lines),context=Lines(w.Context),blocks=Blocks(w)},PromptJson);
                        int bare=await Count(mainSystem,Input([]));var budget=await llm.GetBudgetAsync(token);
                        int limit=Math.Min(StoryProtocol.InputLimit,budget.InputLimit);
                        if(bare>limit)throw new StoryBudgetException(bare,limit);
                        while(cards.Length>0){int used=await Count(mainSystem,Input(cards));if(used<=limit&&used-bare<=4096)break;cards=cards.Take(cards.Length/2).ToArray();}
                        prepared=new(w,mainSystem,Input(cards));ResultStore.Write(path,prepared);
                    }
                    string raw=await Request("extract-"+w.Key,prepared.System,prepared.Input);
                    StoryWork checkedWork;
                    try{checkedWork=await StoryFactReview.Verify(snapshot,StoryProtocol.ReadDelta(raw),StoryFactSafety.Scope(w,prepared.Input),dictionary,
                        (system,input)=>Request("fact-check-"+w.Key,system,input),token);}
                    catch(Exception error)when(error is StoryBudgetException or GenerationInterruptedException {Reason:"length" or "repetition"}){
                        throw new InvalidDataException("Проверка фактов не завершена; исходная порция и результат извлечения сохранены без повторного дробления.",error);
                    }
                    ResultStore.Write(Path.Combine(folder,"prepared","facts-"+w.Key+".json"),checkedWork);
                    return (Raw:(string?)raw,Error:(Exception?)null);
                }catch(Exception ex)when(ex is StoryBudgetException or GenerationInterruptedException { Reason:"length" or "repetition" }){
                    return (Raw:(string?)null,Error:(Exception?)ex);
                }
            },token);
            for(int n=0;n<window.Length;n++)fetched[window[n].Key]=replies[n];
        }

        async Task RestoreImmediate(StoryWork work,List<StoryReviewResult> immediate)
        {
            // Reuse paid legacy reviews even when the new candidate scheduler produces
            // fewer/different batches. Do not send obsolete pending batches again.
            foreach(string path in Directory.GetFiles(jobs,"identity-"+work.Key+"-*.pending.json").Order(StringComparer.Ordinal)){
                string prefix=path[..^".pending.json".Length];
                string done=prefix+".done.json",partial=prefix+".partial.json",state=prefix+".request-state.json";
                var saved=File.Exists(done)?ResultStore.Read<StoryReviewResult[]>(done).ToList():
                    File.Exists(partial)?ResultStore.Read<StoryReviewResult[]>(partial).ToList():[];
                if(!File.Exists(done)&&File.Exists(state)){
                    var prepared=ResultStore.Read<StoryReviewPreparation>(state);
                    string response=ResponsePath(Path.GetFileName(prefix),prepared.System,prepared.Input);
                    if(File.Exists(response))try{
                        var delta=StoryProtocol.ReadDelta(ResultStore.ReadText(response));
                        var accepted=(delta.Identities??[]).Where(d=>prepared.Pairs.Any(p=>(p.Left==d.Left&&p.Right==d.Right)||(p.Right==d.Left&&p.Left==d.Right))).ToArray();
                        if(accepted.Length>0){var snapshot=new StoryReviewResult(StoryFactSafety.Scope(prepared.Work,prepared.Input),new([],[],accepted));
                            if(!saved.Any(r=>StoryJournal.ReviewHash(r)==StoryJournal.ReviewHash(snapshot))){saved.Add(snapshot);ResultStore.Write(partial,saved.ToArray());}}
                    }catch(JsonException){} // Preserve malformed raw data for its original recovery path.
                }
                foreach(var snapshot in saved)await ApplyReview(snapshot,immediate);
                var job=ResultStore.Read<StoryReviewJob>(path);
                if(job.Pairs.All(p=>saved.SelectMany(r=>r.Delta.Identities).Any(d=>(p.Left==d.Left&&p.Right==d.Right)||(p.Right==d.Left&&p.Left==d.Right))))
                    ResultStore.Write(done,saved.ToArray());
                else ResultStore.Write(prefix+".superseded.json",new{Reason="Replaced by evidence-aware candidate scheduling; saved observations restored",work.Key});
            }
        }

        object Lines(StoryLine[] lines) => lines.Select(l => new { sentence = l.Sentence, paragraph = l.Paragraph, text = l.Text });
        object Blocks(StoryWork work)
        {
            var lines = work.Lines.Concat(work.Context).ToArray();
            var numbers = lines.Select(l => l.Paragraph).ToHashSet();
            return logical.Blocks.Where(b => b.Kind == "dialogue" && b.Paragraphs.Any(numbers.Contains))
                .Select(b => new { id = b.Id, paragraphs = b.Paragraphs.Where(numbers.Contains), status = b.Status,
                    partial = !b.Paragraphs.All(numbers.Contains) || !lines.Any(l => l.Start == b.Start) || !lines.Any(l => l.End == b.End) });
        }
        void Publish(bool force=false)
        {
            committedGraph=graph;
            measured?.Report(new("Герои и отношения", graph.CompletedUnits, plan.Count));
            if(force||graph.Complete||lastSnapshot<0||journal.Events.Count-lastSnapshot>=JournalCheckpoint.Interval){
                SaveGraph(folder, graph);journal.Checkpoint(seed,graph);lastSnapshot=journal.Events.Count;
                ResultStore.Write(Path.Combine(folder, "registry.json"), StoryMemory.Registry(graph));
                ResultStore.Write(Path.Combine(folder, "importance.json"), new { graph.ImportanceFinal, graph.Importance });
            }
            updated?.Invoke(graph);
        }
        StoryWork ReviewWork(StoryWork work, IEnumerable<string> ids)
        {
            var extra = ids.Distinct().Select(id => graph.SourceCharacters.FirstOrDefault(c => c.Id == id) ?? graph.Characters.FirstOrDefault(c => c.Id == id)).Where(c => c != null)
                .SelectMany(c => c!.Mentions.Take(1).Concat(c.Mentions.TakeLast(1))).Select(c =>
                {
                    var s = TextIndex.For(book).Sentences[c.SentenceNumber - 1];
                    return new StoryLine(s.Number, s.ParagraphNumber, s.Start, s.End, book.Text[s.Start..s.End]);
                }).Where(l => l.Text.Length <= 1600);
            return work with { Context = work.Context.Concat(extra).DistinctBy(l => (l.Start, l.End)).Where(l => !work.Lines.Any(c => c.Start == l.Start && c.End == l.End)).ToArray() };
        }
        async Task<int> Count(string system, string input)
        {
            string hash = ResultStore.Hash(system + "\n" + input);
            if (!counts.TryGetValue(hash, out int value)) { value = await llm.CountAsync(system, input, token); counts[hash] = value; }
            return value;
        }
        string ResponsePath(string stage, string system, string input) =>
            Path.Combine(folder, stage + "-" + ResultStore.Hash(system + "\n" + input)[..12] + ".response.json");
        async Task<string> Request(string stage, string system, string input, Func<string, bool>? usable = null)
        {
            string hash = ResultStore.Hash(system + "\n" + input), responsePath = ResponsePath(stage, system, input);
            string prefix = responsePath[..^".response.json".Length];
            if (File.Exists(responsePath))
            {
                string saved = await ReadResponse(ResultStore.ReadText(responsePath));
                if (usable == null || usable(saved)) return saved;
                File.Move(responsePath, responsePath + ".incomplete-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff"));
            }
            return await RequestExecutor.Execute(new(stage,system,input,prefix),llm,token,measured,ReadResponse);

            async Task<string> ReadResponse(string raw)
            {
                void Validate(string value)
                {
                    if (system.StartsWith("STORY_DELTA_V5", StringComparison.Ordinal) || system == StoryProtocol.IdentityInstructions)
                        _ = StoryProtocol.ReadDelta(value);
                    else { using var parsed = JsonDocument.Parse(value); }
                }
                try { Validate(raw); return raw; }
                catch (JsonException)
                {
                    // The existing parser intentionally accepts older field casing and
                    // optional fields. Only rejected responses enter bounded recovery.
                    return await JsonResponseRecovery.Read(raw, prefix, system, input, llm, token, Validate, measured, stage);
                }
            }
        }
        async Task ApplyReview(StoryReviewResult snapshot, List<StoryReviewResult>? immediate)
        {
            string hash = StoryJournal.ReviewHash(snapshot);
            if (appliedReviews.Contains(hash)) return;
            var scope=snapshot.Delta.Characters.Length==0&&snapshot.Delta.Relations.Length==0?snapshot.Work with{KnownIds=snapshot.Delta.Identities.SelectMany(d=>new[]{d.Left,d.Right}).Distinct().ToArray()}:snapshot.Work;
            var checkedWork=await StoryFactReview.Verify(graph,snapshot.Delta,scope,dictionary,
                (system,input)=>Request("fact-check-review-"+snapshot.Work.Key,system,input),token);
            snapshot=snapshot with{Work=checkedWork};
            var next = StoryReducer.Apply(graph, snapshot.Delta, snapshot.Work, book, chunks, dictionary);
            if (immediate == null) journal.AppendReviews([snapshot]);
            else immediate.Add(snapshot);
            graph = next; appliedReviews.Add(hash);appliedReviews.Add(StoryJournal.ReviewHash(snapshot));
            if (immediate == null) Publish();
        }
        async Task Review(string key, StoryReviewJob job, List<StoryReviewResult>? immediate = null)
        {
            string superseded=Path.Combine(jobs,key+".superseded.json");
            if(File.Exists(superseded))File.Delete(superseded); // This job is relevant again; completion must await its answers.
            string done = Path.Combine(jobs, key + ".done.json"), partial = Path.Combine(jobs, key + ".partial.json");
            if (File.Exists(done))
            {
                foreach (var snapshot in ResultStore.Read<StoryReviewResult[]>(done)) await ApplyReview(snapshot, immediate);
                return;
            }
            if (!attemptedReviews.Add(key)) return;
            var collected = File.Exists(partial) ? ResultStore.Read<StoryReviewResult[]>(partial).ToList() : [];
            foreach (var snapshot in collected) await ApplyReview(snapshot, immediate);
            bool Has(StoryDelta result, StoryPair pair) => (result.Identities ?? []).Any(d =>
                (d.Left == pair.Left && d.Right == pair.Right) || (d.Left == pair.Right && d.Right == pair.Left));
            int pairLimit = 8;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var pending = job.Pairs.Where(p => !collected.Any(r => Has(r.Delta, p))).Take(pairLimit).ToArray();
                if (pending.Length == 0) { ResultStore.Write(done, collected.ToArray()); return; }
                string statePath = Path.Combine(jobs, key + ".request-state.json");
                StoryReviewPreparation? prepared = null;
                if (File.Exists(statePath))
                {
                    var saved = ResultStore.Read<StoryReviewPreparation>(statePath);
                    string savedResponse = ResponsePath(key, saved.System, saved.Input);
                    if (saved.Pairs.SequenceEqual(pending) && File.Exists(savedResponse))
                    {
                        try { if (pending.Any(p => Has(StoryProtocol.ReadDelta(ResultStore.ReadText(savedResponse)), p))) prepared = saved; }
                        catch (JsonException) { prepared = saved; } // Resume this exact rejected response and its bounded repair, even if the graph has since grown.
                    }
                }
                if (prepared == null)
                {
                    var sentWork = ReviewWork(job.Work, pending.SelectMany(p => new[] { p.Left, p.Right }));
                    var cards = StoryMemory.ReviewCards(graph, pending.SelectMany(p => new[] { p.Left, p.Right }));
                    string input = JsonSerializer.Serialize(new { pairs = pending, known = cards, current = Lines(sentWork.Lines), context = Lines(sentWork.Context), blocks = Blocks(sentWork) }, PromptJson);
                    prepared = new(sentWork, pending, StoryProtocol.IdentityInstructions, input);
                    ResultStore.Write(statePath, prepared);
                }
                try
                {
                    bool Progress(string answer) { try { var d = StoryProtocol.ReadDelta(answer); return pending.Any(p => Has(d, p)); } catch (JsonException) { return false; } }
                    string raw = await Request(key, prepared.System, prepared.Input, Progress);
                    var result = StoryProtocol.ReadDelta(raw);
                    var accepted = (result.Identities ?? []).Where(d => pending.Any(p =>
                        (d.Left == p.Left && d.Right == p.Right) || (d.Left == p.Right && d.Right == p.Left))).ToArray();
                    if (accepted.Length == 0)
                    {
                        if (pending.Length > 1)
                        {
                            pairLimit = Math.Max(1, pending.Length / 2);
                            continue;
                        }
                        graph = graph with { Warnings = graph.Warnings.Append("Разбор aliases не дал решения для запрошенных пар; ответ сохранён, задание отложено.").ToArray() };
                        return;
                    }
                    var reviewDelta=new StoryDelta([],[],accepted);
                    var reviewWork=await StoryFactReview.Verify(graph,reviewDelta,StoryFactSafety.Scope(prepared.Work,prepared.Input),dictionary,
                        (system,input)=>Request("fact-check-review-"+key,system,input),token);
                    var snapshot = new StoryReviewResult(reviewWork,reviewDelta);
                    if (!collected.Any(r => StoryJournal.ReviewHash(r) == StoryJournal.ReviewHash(snapshot))) collected.Add(snapshot);
                    // The exact sent ranges survive both a crash before the main commit and a
                    // later change to the character's first/last mention in the registry.
                    ResultStore.Write(partial, collected.ToArray());
                    await ApplyReview(snapshot, immediate);
                }
                catch (StoryBudgetException) when (pairLimit > 1) { pairLimit = Math.Max(1, pairLimit / 2); }
                catch (Exception ex) when (OptionalFailure(ex, token))
                {
                    AppLog.Write("story.identity.deferred", new { key }, ex);
                    graph = graph with { Warnings = graph.Warnings.Append("Разбор aliases отложен: " + ex.Message).ToArray() };
                    return;
                }
            }
        }
        async Task DrainReviews()
        {
            var paths = Directory.GetFiles(jobs, "*.pending.json").Order(StringComparer.Ordinal).ToArray();
            int reviewed = 0;
            foreach (string path in paths)
            {
                if(File.Exists(path.Replace(".pending.json",".superseded.json")))continue;
                string key = Path.GetFileName(path)[..^".pending.json".Length];
                var job = ResultStore.Read<StoryReviewJob>(path);
                if (!journal.MainCommits.ContainsKey(job.Work.Key)) continue;
                measured?.Report(new("Разбор неоднозначных aliases", reviewed, paths.Length));
                await Review(key, job);
                measured?.Report(new("Разбор неоднозначных aliases", ++reviewed, paths.Length));
            }
        }
    }
    private static bool SameWork(StoryWork left, StoryWork right) => JsonSerializer.Serialize(left with{KnownIds=null,FactVerdicts=null,FactContext=null}) == JsonSerializer.Serialize(right with{KnownIds=null,FactVerdicts=null,FactContext=null});
    private static bool OptionalFailure(Exception ex, CancellationToken token) =>
        ex is IOException or System.Net.Http.HttpRequestException or JsonException || ex is OperationCanceledException && !token.IsCancellationRequested;
}
public sealed class StoryBudgetException(int count, int limit) : IOException($"Вход {count} токенов, бюджет {limit}.");
