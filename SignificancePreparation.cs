namespace BookForm;

public static class SignificancePreparation
{
    public static async Task<RetellingCard[]> Load(BookDocument book,IReadOnlyList<TextChunk> chunks,string chunkFolder,string folder,
        KinshipGraph people,EventGraph graph,string provider,string model,LogicalBlockIndex logical,SignificanceSession session,IProgress<ProcessingProgress>? progress,CancellationToken token)
    {
        string prepared=Path.Combine(folder,"preparation"),workPath=Path.Combine(prepared,"work.json");Directory.CreateDirectory(prepared);
        if(!File.Exists(workPath)){
            // Reuse paid extraction from the previous fragment implementation.
            // Never copy its selection, prose, verification or cost into the new run.
            string legacy=LibraryCatalog.SelectRunFolder(Path.Combine(chunkFolder,"retelling-significance",ResultStore.Hash(RetellingAnalysis.Fingerprint(people,graph,"retelling-significance-v1")+"|"+provider+"|"+model)),null);
            string legacyPreparation=Path.Combine(legacy,"preparation");
            if(File.Exists(Path.Combine(legacyPreparation,"work.json"))){
                foreach(string file in Directory.GetFiles(legacyPreparation,"*.json"))File.Copy(file,Path.Combine(prepared,Path.GetFileName(file)),false);
                session.Save("preparation/reused-from.json",new{Folder=legacyPreparation,Version="retelling-significance-v1"});
            }
        }
        if(!File.Exists(workPath)){
            string[] versions=[RetellingProtocol.Version,"retelling-v1"];
            foreach(string version in versions){
                string source=Path.Combine(chunkFolder,"retelling",ResultStore.Hash(RetellingAnalysis.Fingerprint(people,graph,version)+"|"+provider+"|"+model),"preparation");
                if(!File.Exists(Path.Combine(source,"work.json")))continue;
                foreach(string file in Directory.GetFiles(source,"*.json"))if(!File.Exists(Path.Combine(prepared,Path.GetFileName(file))))File.Copy(file,Path.Combine(prepared,Path.GetFileName(file)));
                session.Save("preparation/reused-from.json",new{Folder=source,Version=version});break;
            }
        }
        var work=File.Exists(workPath)?ResultStore.Read<List<StoryWork>>(workPath):StoryText.Plan(book,chunks,logical);
        work=RestoreReusablePlan(folder,prepared,work,session);
        for(int i=0;i<work.Count;i++)if(work[i].Lines.Sum(l=>l.Text.Length)>6000){var split=StoryText.Split(work[i],logical);work.RemoveAt(i);work.InsertRange(i,split);i--;}
        ResultStore.Write(workPath,work);
        var restored=work.Where(w=>File.Exists(Path.Combine(prepared,w.Key+".json"))).Select(w=>w.Key).ToHashSet();
        int completed=restored.Count;object progressGate=new();
        progress?.Report(new("Отбор: подготовка эпизодов",completed,work.Count,WorkflowPhase.Selection){Step="prepare"});
        var groups=await ParallelWork.Map(work.Select((w,i)=>(w,i)).ToArray(),session.Parallelism,async item=>{
            var result=await Prepare(item.w,item.i);
            if(!restored.Contains(item.w.Key))lock(progressGate){progress?.Report(new("Отбор: подготовка эпизодов",++completed,work.Count,WorkflowPhase.Selection){Step="prepare"});}return result;
        },token);
        var cards=groups.SelectMany(x=>x).ToArray();ResultStore.Write(workPath,cards.Select(c=>c.Work).ToArray());return cards;
        async Task<RetellingCard[]> Prepare(StoryWork w,int i){
            token.ThrowIfCancellationRequested();string path=Path.Combine(prepared,w.Key+".json");
            if(File.Exists(path))return [ResultStore.Read<RetellingCard>(path)];
            string splitPath=Path.Combine(prepared,"splits",w.Key+".json");
            if(File.Exists(splitPath))return await Children(ResultStore.Read<StoryWork[]>(splitPath));
            if(RetellingProtocol.StructuralCard(w) is {} separator){ResultStore.Write(path,separator);AppLog.Write("retelling.preparation.separator",new{w.Key,w.Chunk});return [separator];}
            try{
                var relevant=graph.Events.Where(e=>EventEvidence.All(e).Any(c=>w.Lines.Any(l=>l.Start<c.End&&l.End>c.Start))).ToArray();var ids=relevant.Select(e=>e.Id).ToHashSet();
                var links=graph.Links.Where(l=>ids.Contains(l.From)||ids.Contains(l.To)).ToArray();var neighbors=links.SelectMany(l=>new[]{l.From,l.To}).ToHashSet();
                var input=new{current=w.Lines.Select(l=>new{id=RetellingProtocol.SourceId(l),sentence=l.Sentence,paragraph=l.Paragraph,text=l.Text}),sourceContext=w.Context,
                    events=relevant.Select(EventMemory.Card),relatedEvents=graph.Events.Where(e=>neighbors.Contains(e.Id)&&!ids.Contains(e.Id)).Select(EventMemory.Card),dependencies=links.Select(l=>new{l.From,l.To,l.Type,l.Certainty,l.Reason}),
                    characters=people.Characters.Where(p=>relevant.Any(e=>e.Participants.Any(a=>a.PersonId==p.Id))).Select(p=>new{p.Id,p.Name}),narrativePosition=new{part=i+1,total=work.Count}};
                var reply=RetellingProtocol.ParseCard(await session.Request("prepare-"+w.Key,RetellingProtocol.Prepare,EventUnderstandingContext.With(input,graph.Understanding,ids)),w);
                var allowed=w.Lines.Select(l=>l.Sentence).ToHashSet();
                var notes=(reply.Facts??[]).Where(f=>f!=null&&!string.IsNullOrWhiteSpace(f.Text)&&f.Evidence?.Any(allowed.Contains)==true)
                    .Select((f,n)=>f with{Id="f:"+w.Key+":"+(n+1),Evidence=f.Evidence.Where(allowed.Contains).Distinct().ToArray(),Events=(f.Events??[]).Where(id=>graph.Events.Any(e=>e.Id==id)).Distinct().ToArray(),Level=f.Level is 25 or 50 or 75?f.Level:75}).ToArray();
                if(notes.Length==0)throw new System.Text.Json.JsonException("Нет заметок с адресами исходного текста.");
                var card=new RetellingCard(w.Key,w,reply.Title??"Эпизод",reply.Synopsis??"",notes,reply.ReferenceWarnings);ResultStore.Write(path,card);return [card];
            }catch(System.Text.Json.JsonException ex){
                AppLog.Write("retelling.preparation.invalid_response",new{w.Key,w.Chunk},ex);
                throw new InvalidDataException($"Некорректный ответ для фрагмента {w.Key}: {ex.Message} Исходник не дробился; ответ сохранён для исправления.",ex);
            }catch(Exception ex)when(SignificanceSession.Splittable(ex)){
                AppLog.Write("retelling.preparation.split",new{w.Key,w.Chunk,Reason=ex.Message});
                var split=StoryText.Split(w,logical).ToArray();ResultStore.Write(splitPath,split);return await Children(split);
            }
            async Task<RetellingCard[]> Children(StoryWork[] children){var rows=new List<RetellingCard>();foreach(var child in children)rows.AddRange(await Prepare(child,i));return rows.ToArray();}
        }
    }

    // If a parser fix makes a saved parent response usable, retry its original plan through
    // the normal request cache. Never discard an already materialized child card.
    internal static List<StoryWork> RestoreReusablePlan(string folder,string prepared,List<StoryWork> current,SignificanceSession session)
    {
        string snapshots=Path.Combine(prepared,"plans"),requests=Path.Combine(folder,"requests");
        if(!Directory.Exists(snapshots)||!Directory.Exists(requests))return current;
        var completed=Directory.GetFiles(prepared,"*.json").Select(Path.GetFileNameWithoutExtension).Where(k=>k is not ("work" or "reused-from")).ToHashSet();
        var lines=current.SelectMany(w=>w.Lines).ToArray();var currentKeys=current.Select(w=>w.Key).ToHashSet();
        foreach(string path in Directory.GetFiles(snapshots,"*.json").OrderByDescending(File.GetLastWriteTimeUtc)){
            var previous=ResultStore.Read<List<StoryWork>>(path);
            if(previous.Count>=current.Count||!lines.SequenceEqual(previous.SelectMany(w=>w.Lines))||completed.Except(previous.Select(w=>w.Key)).Any())continue;
            bool reusable=false;
            foreach(var parent in previous.Where(w=>!currentKeys.Contains(w.Key))){
                var allowed=parent.Lines.Select(l=>l.Sentence).ToHashSet();
                foreach(string response in Directory.GetFiles(requests,"prepare-"+parent.Key+"-*.response.json"))try{
                    var reply=RetellingProtocol.ParseCard(ResultStore.ReadText(response),parent);
                    if(reply.Facts?.Any(f=>f!=null&&!string.IsNullOrWhiteSpace(f.Text)&&f.Evidence?.Any(allowed.Contains)==true)==true){reusable=true;break;}
                }catch(System.Text.Json.JsonException){}
                if(reusable)break;
            }
            if(!reusable)continue;
            session.Snapshot("preparation/plans",current);
            AppLog.Write("retelling.preparation.plan.restored",new{Snapshot=path,PreviousParts=current.Count,Parts=previous.Count,Reason="saved_response_now_parseable"});
            return previous;
        }
        return current;
    }

    public static async Task<RetellingReference[]> Outline(RetellingCard[] cards,SignificanceSession session,CancellationToken token,IProgress<ProcessingProgress>? progress=null)
    {
        var current=cards.Select(c=>new RetellingReference(c.Key,c.Title+". "+c.Synopsis,c.Facts.Select(f=>f.Id).ToArray())).ToArray();int level=0;
        while(current.Sum(c=>c.Text.Length)>6000){
            var next=new List<RetellingReference>();var batches=new List<RetellingReference[]>();var batch=new List<RetellingReference>();int size=0;
            foreach(var n in current){if(batch.Count>0&&size+n.Text.Length>6500){batches.Add(batch.ToArray());batch.Clear();size=0;}batch.Add(n);size+=n.Text.Length;}if(batch.Count>0)batches.Add(batch.ToArray());
            int completed=0;object progressGate=new();string stage=$"Отбор: общий обзор книги, уровень {level+1}";
            progress?.Report(new(stage,0,batches.Count,WorkflowPhase.Selection){Step="outline"});
            var summaries=await ParallelWork.Map(batches,session.Parallelism,async group=>{
                token.ThrowIfCancellationRequested();var aliases=group.Select((n,i)=>(Alias:"n"+(i+1),Note:n)).ToDictionary(x=>x.Alias,x=>x.Note);
                string key="outline-"+SignificanceSession.Hash(group)[..16];
                string raw=await session.Request(key,RetellingProtocol.Digest,new{notes=aliases.Select(p=>new{Id=p.Key,p.Value.Text}),instruction="Compress to at most one third of input length, covering this entire span. Preserve main developments, inner changes and uncertainty."});
                using var doc=System.Text.Json.JsonDocument.Parse(raw);var result=RetellingProtocol.Parse<RetellingReference[]>(doc.RootElement.GetProperty("notes").GetRawText());
                if(result.Length==0||result.Any(n=>string.IsNullOrWhiteSpace(n.Text)||n.Sources.Length==0||n.Sources.Any(id=>!aliases.ContainsKey(id))))
                    throw new InvalidDataException("Не удалось сократить обзор для оценки значимости. Ответы сохранены.");
                var normalized=result.Select((n,i)=>n with{Id=key+":"+i,Sources=n.Sources.Select(id=>aliases[id].Id).ToArray()}).ToArray();session.Save("outline/"+key+".json",normalized);
                lock(progressGate){progress?.Report(new(stage,++completed,batches.Count,WorkflowPhase.Selection){Step="outline"});}return normalized;
            },token);
            next.AddRange(summaries.SelectMany(x=>x));
            // A short final batch may already be concise. Require convergence of the
            // complete level, not the same compression ratio from every small remainder.
            if(next.Sum(n=>n.Text.Length)>=current.Sum(n=>n.Text.Length)*.85)
                throw new InvalidDataException("Общий обзор книги не сократился достаточно. Ответы сохранены; повторный запуск использует кеш.");
            current=next.ToArray();if(++level>12)throw new InvalidDataException("Слишком много уровней общего обзора. Сохранённые материалы доступны.");
        }
        if(level==0)progress?.Report(new("Отбор: общий обзор книги",cards.Length,cards.Length,WorkflowPhase.Selection){Step="outline"});
        session.Save("outline/final.json",current);return current;
    }

    public static async Task<SignificanceRating[]> Rate(SignificanceObject[] objects,RetellingReference[] outline,KinshipCitation[] citations,string folder,SignificanceSession session,IProgress<ProcessingProgress>? progress,CancellationToken token,EventUnderstandingReport? understanding=null)
    {
        object dependencies=new{objects,outline,citations,understanding,Prompt=SignificanceProtocol.Rate,Schema="ratings-v1",Model=session.ModelIdentity};
        bool Valid(SignificanceRating[] rows,SignificanceObject[] batch)=>rows.Length==batch.Length&&rows.Select(r=>r.Id).Order().SequenceEqual(batch.Select(o=>o.Id).Order())&&rows.All(r=>r.Weight is >=1 and <=10&&!string.IsNullOrWhiteSpace(r.Reason)&&r.Requires.All(id=>objects.Any(o=>o.Id==id)));
        string final=Path.Combine(folder,"ratings.json");if(Artifacts.TryRead<SignificanceRating[]>(final,dependencies,r=>Valid(r,objects),out var saved)){progress?.Report(new("Отбор: оценка значимости",saved.Length,objects.Length,WorkflowPhase.Selection){Step="rate"});return saved;
        }
        var byId=objects.ToDictionary(o=>o.Id);var quotes=citations.ToDictionary(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}");var ratings=new List<SignificanceRating>();
        // Existing partitions retain their exact keys, including incomplete paid requests.
        // New runs budget by actual prompt tokens and an explicit per-rating output reserve.
        string partitionPath=Path.Combine(folder,"rating-partitions.json");
        SignificanceObject[][] planned;
        if(File.Exists(partitionPath)){
            var ids=ResultStore.Read<string[][]>(partitionPath);
            planned=ids.Select(batch=>batch.Where(byId.ContainsKey).Select(id=>byId[id]).ToArray()).Where(b=>b.Length>0).ToArray();
            if(!planned.SelectMany(b=>b).Select(o=>o.Id).Order().SequenceEqual(objects.Select(o=>o.Id).Order()))planned=objects.Chunk(12).ToArray();
        }else if(Directory.Exists(Path.Combine(folder,"ratings"))||Directory.Exists(Path.Combine(folder,"requests"))&&Directory.GetFiles(Path.Combine(folder,"requests"),"rate-*.request.json").Length>0)planned=objects.Chunk(12).ToArray();
        else{
            int limit=await session.InputLimit(SignificanceProtocol.Rate);var partitions=new List<SignificanceObject[]>();
            var current=new List<SignificanceObject>();
            foreach(var item in objects){
                var candidate=current.Append(item).ToArray();
                // Count the same evidence-rich envelope that will be sent below.
                if(current.Count>0&&(candidate.Length>Math.Min(32,StoryProtocol.OutputLimit/2/220)||await session.Count(SignificanceProtocol.Rate,Input(candidate,1))>limit*9/10)){
                    partitions.Add(current.ToArray());current.Clear();
                }
                current.Add(item);
            }
            if(current.Count>0)partitions.Add(current.ToArray());planned=partitions.ToArray();
            ResultStore.Write(partitionPath,planned.Select(b=>b.Select(o=>o.Id).ToArray()).ToArray());
        }
        var restored=planned.Where(batch=>File.Exists(Path.Combine(folder,"ratings",SignificanceSession.Hash(batch)[..24]+".json"))).Select(batch=>SignificanceSession.Hash(batch)[..24]).ToHashSet();
        int completed=planned.Where(batch=>restored.Contains(SignificanceSession.Hash(batch)[..24])).Sum(batch=>batch.Length);object progressGate=new();
        progress?.Report(new("Отбор: оценка значимости",completed,objects.Length,WorkflowPhase.Selection){Step="rate"});
        var batches=await ParallelWork.Map(planned,session.Parallelism,async batch=>{
            var rows=await Batch(batch);if(!restored.Contains(SignificanceSession.Hash(batch)[..24]))lock(progressGate){completed+=rows.Length;progress?.Report(new("Отбор: оценка значимости",completed,objects.Length,WorkflowPhase.Selection){Step="rate"});}return rows;
        },token);
        ratings.AddRange(batches.SelectMany(x=>x));
        Artifacts.Write(final,ratings.ToArray(),dependencies);return ratings.ToArray();
        object Input(SignificanceObject[] batch,int attempt){
            var ids=batch.Select(o=>o.Id).ToHashSet();
            return EventUnderstandingContext.With(new{outline=outline.Select(n=>n.Text),objects=batch.Select(o=>new{o.Id,o.Kind,o.Text,o.Requires,
                evidence=o.Sources.Where(quotes.ContainsKey).Take(4).Select(id=>new{id,Text=quotes[id].Quote.Length<=1200?quotes[id].Quote:quotes[id].Quote[..1200],Excerpt=quotes[id].Quote.Length>1200})}),
                neighbors=batch.SelectMany(o=>o.Requires).Distinct().Where(id=>byId.ContainsKey(id)&&!ids.Contains(id)).Select(id=>new{byId[id].Id,byId[id].Kind,byId[id].Text}),attempt},understanding);
        }
        object BatchDependencies(SignificanceObject[] batch)=>new{Input=Input(batch,1),Prompt=SignificanceProtocol.Rate,Schema="ratings-v1",Model=session.ModelIdentity};
        bool HasSavedPart(SignificanceObject[] batch){
            string key=SignificanceSession.Hash(batch)[..24];
            return Artifacts.TryRead<SignificanceRating[]>(Path.Combine(folder,"ratings",key+".json"),BatchDependencies(batch),r=>Valid(r,batch),out _)||File.Exists(Path.Combine(folder,"rating-splits",key+".json"))||
                batch.Length>1&&(HasSavedPart(batch[..(batch.Length/2)])||HasSavedPart(batch[(batch.Length/2)..]));
        }
        async Task<SignificanceRating[]> Batch(SignificanceObject[] batch){
            token.ThrowIfCancellationRequested();string key=SignificanceSession.Hash(batch)[..24],path=Path.Combine(folder,"ratings",key+".json");if(Artifacts.TryRead<SignificanceRating[]>(path,BatchDependencies(batch),r=>Valid(r,batch),out var cached))return cached;
            string partialPath=Path.Combine(folder,"ratings",key+".partial.json");
            if(Artifacts.TryRead<SignificanceRating[]>(partialPath,BatchDependencies(batch),r=>r.Length>0&&r.Length<batch.Length&&r.Select(x=>x.Id).Distinct().Count()==r.Length&&r.All(x=>batch.Any(o=>o.Id==x.Id))&&Valid(r,batch.Where(o=>r.Any(x=>x.Id==o.Id)).ToArray()),out var partial))
                return await CompletePartial(partial);
            // Resume saved child batches, including legacy runs without a parent checkpoint.
            // Never ask the model to re-rate objects already completed before an interruption.
            if(batch.Length>1&&HasSavedPart(batch))return await Split();
            var batchIds=batch.Select(o=>o.Id).ToHashSet();var neighbors=batch.SelectMany(o=>o.Requires).Distinct().Where(id=>byId.ContainsKey(id)&&!batchIds.Contains(id)).Select(id=>byId[id]).ToArray();
            var allowed=batch.Select(o=>o.Id).Concat(neighbors.Select(o=>o.Id)).ToHashSet();
            // Keep pending request identity stable across restarts so its raw response
            // and bounded protocol repair are replayed instead of generating new ratings.
            string attempts=Path.Combine(folder,"ratings",key+".attempt.json");int attempt=File.Exists(attempts)?ResultStore.Read<int>(attempts):1;ResultStore.Write(attempts,attempt);
            try{
                var input=Input(batch,attempt);
                void Validate(string raw){
                    if(RetellingProtocol.Parse<SignificanceRatings>(raw).Ratings==null)
                        throw new System.Text.Json.JsonException("Отсутствует массив ratings.");
                }
                string raw=await session.Request("rate-"+key,SignificanceProtocol.Rate,input,Validate,allowPartial:true);
                var answer=RetellingProtocol.Parse<SignificanceRatings>(raw);
                using var parsed=System.Text.Json.JsonDocument.Parse(raw);
                var rawRows=parsed.RootElement.EnumerateObject().First(p=>p.Name.Equals("ratings",StringComparison.OrdinalIgnoreCase)).Value;
                var incompleteIds=rawRows.EnumerateArray().Where(r=>r.ValueKind==System.Text.Json.JsonValueKind.Object&&
                    new[]{"id","weight","reason","essential","requires"}.Any(name=>!r.EnumerateObject().Any(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase))))
                    .Select(r=>r.EnumerateObject().FirstOrDefault(p=>p.Name.Equals("id",StringComparison.OrdinalIgnoreCase)).Value)
                    .Where(id=>id.ValueKind==System.Text.Json.JsonValueKind.String).Select(id=>id.GetString()).ToHashSet();
                var result=answer.Ratings.Where(r=>r!=null&&batchIds.Contains(r.Id)&&!incompleteIds.Contains(r.Id)).GroupBy(r=>r.Id)
                    .Where(g=>g.All(r=>r.Weight is >=1 and <=10&&!string.IsNullOrWhiteSpace(r.Reason)&&r.Requires!=null)&&g.Select(SignificanceSession.Serialize).Distinct().Count()==1).Select(g=>g.First()).ToArray();
                if(result.Length==0){
                    if(batch.Length>1)return await Split();
                    throw new InvalidDataException("Не получена непротиворечивая оценка объекта "+batch[0].Id+". Исходный ответ сохранён; повтор без изменения запроса не выполняется.");
                }
                // Model-suggested edges are optional. An out-of-scope reference
                // cannot establish a dependency; retain all source-derived edges.
                int ignored = result.Sum(r => r.Requires.Count(id => !allowed.Contains(id)));
                if (ignored > 0) AppLog.Write("rating.dependencies.ignored", new { Batch = key, Count = ignored });
                result = result.Select(r => r with {
                    Requires = r.Requires.Where(allowed.Contains).Concat(byId[r.Id].Requires)
                        .Where(id => id != r.Id).Distinct().ToArray()
                }).ToArray();
                if(result.Length<batch.Length){
                    Artifacts.Write(partialPath,result,BatchDependencies(batch));
                    AppLog.Write("rating.partial.saved",new{Batch=key,Accepted=result.Length,Pending=batch.Length-result.Length});
                    return await CompletePartial(result);
                }
                Artifacts.Write(path, result, BatchDependencies(batch));
                return result;
            }catch(Exception ex)when(batch.Length>1&&SignificanceSession.Splittable(ex)){
                return await Split();
            }
            async Task<SignificanceRating[]> CompletePartial(SignificanceRating[] accepted){
                var pending=batch.Where(o=>!accepted.Any(r=>r.Id==o.Id)).ToArray();
                var remaining=await Batch(pending);
                var combined=batch.Select(o=>accepted.Concat(remaining).Single(r=>r.Id==o.Id)).ToArray();
                Artifacts.Write(path,combined,BatchDependencies(batch));return combined;
            }
            async Task<SignificanceRating[]> Split(){
                session.Save("rating-splits/"+key+".json",true);
                var left=await Batch(batch[..(batch.Length/2)]);var right=await Batch(batch[(batch.Length/2)..]);
                SignificanceRating[] combined=[..left,..right];Artifacts.Write(path,combined,BatchDependencies(batch));return combined;
            }
        }
    }
}
