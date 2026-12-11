using System.Diagnostics;
using System.Text.Json;
using System.Text.Encodings.Web;
using BookForm.Providers;

namespace BookForm;

internal static partial class SceneRetelling
{
    private const string PlotReview = "Сюжетная проверка";
    private const string ActorReview = "Действия и реплики персонажей";
    private const string Assembly = "Ссылки и сборка";

    internal static IEnumerable<string> ProgressStages(bool quality) =>
        ["Подготовка текста", "Герои и сцены", "Связи событий", "Отбор содержания", "Написание",
            PlotReview, .. (quality ? new[] { ActorReview } : []), Assembly];
    internal const string Version="scene-retelling-v1";
    internal const string Model = QuickAbout.DefaultLocalModel;
    internal static bool Supports(string mode)=>mode is "25" or "50" or "75";
    internal const string CompactMethod = "retelling-compact-plan";
    internal const string CompactLabel = "Сжатый пересказ по плану";
    internal static string Folder(string bookFolder,bool significance,string model,bool compact=false,string profileKey="") =>
        Path.Combine(bookFolder,"chunks",Version,compact?CompactMethod:significance?"retelling-significance":"retelling",
            ResultStore.Hash(model)+(profileKey.Length==0?"":"-"+ResultStore.Hash(profileKey)[..12]));
    internal static string MapPath(string run,bool compact)
    {
        string shared=Path.Combine(Directory.GetParent(run)!.Parent!.FullName,"maps",Path.GetFileName(run).Split('-')[0],"graph.json");
        string routeMap=Path.Combine(run,"graph.json");
        return (compact || Path.GetFileName(run).Contains('-')) && (File.Exists(routeMap) || !File.Exists(shared)) ? routeMap : shared;
    }
    internal delegate Task<string?> Ask(string instruction,string input,object schema,CancellationToken token);
    internal sealed record Passage(int Id,string Text);
    internal sealed record Finding(int Id,string Problem,string Correction);
    internal static string Operation(object schema) => ReferenceEquals(schema,Cards)?"scene-map":ReferenceEquals(schema,Review)?"scene-review":
        ReferenceEquals(schema,ActorAudit)?"scene-actors":ReferenceEquals(schema,CompactResponse)?"scene-map-write":"scene-write";
    private static readonly JsonSerializerOptions Wire=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNameCaseInsensitive=true};
    static object Str=>new {type="string"};
    static object Num=>new {type="integer"};
    static object ArrayOf(object items)=>new {type="array",items};
    static object ObjectOf(Dictionary<string,object> properties)=>new {type="object",properties,required=properties.Keys.ToArray(),additionalProperties=false};
    static readonly object Cards=ArrayOf(ObjectOf(new(){["id"]=Num,["event"]=Str,["actors"]=ArrayOf(Str),["thread"]=Str,["consequence"]=Str,["weight"]=Num,["causeId"]=Num,["aliases"]=ArrayOf(Str),["perspective"]=Str}));
    static readonly object Prose=ArrayOf(ObjectOf(new(){["id"]=Num,["text"]=Str}));
    static readonly object Review=ArrayOf(ObjectOf(new(){["id"]=Num,["problem"]=Str,["correction"]=Str}));
    internal static Ask Local(NonfictionLocalModel model,Action? onGeneration=null)=>async (system,input,schema,token)=>{
        var budget=await model.GetBudgetAsync(token);
        if(await model.CountAsync(system,input,token)>budget.AvailableInput) return null;
        onGeneration?.Invoke();
        return await model.ExtractAsync(system,input,token,schema);
    };

    // A context overflow divides a batch before generation. A malformed answer never triggers a replay.
    static async Task<T[]> Query<T>(Scene[] batch,Func<Scene,object> payload,string prompt,object schema,Ask ask,CancellationToken token)
    {
        if(batch.Length==0)return [];
        string input=JsonSerializer.Serialize(batch.Select(payload),Wire);
        string? reply;
        try { reply=await ask(prompt,input,schema,token); }
        catch(GenerationInterruptedException ex) when(ex.Reason is "length" or "repetition" && schema!=Review)
        { return []; }
        catch(IncompleteResponseException ex) when(ex.Reason=="length" && batch.Length>1)
        {
            reply=null; // Use smaller batches. The paid limit applies to every new request.
        }
        if(reply==null && batch.Length>1)
        {
            int half=batch.Length/2;
            return [..await Query<T>(batch[..half],payload,prompt,schema,ask,token),..await Query<T>(batch[half..],payload,prompt,schema,ask,token)];
        }
        if(reply==null && schema==Review)throw new InvalidDataException("Сцена не помещается в контекст выборочной проверки.");
        if(reply==null)return [];
        try{return JsonSerializer.Deserialize<T[]>(reply,Wire)??throw new JsonException();}
        catch(JsonException) when(schema!=Review){return [];}
    }

    // Preserve the opening and the outcome when a writer overshoots its scene quota.
    static string FitProse(string text,int target)
    {
        if(text.Length<=target*1.12)return text;
        var sentences=System.Text.RegularExpressions.Regex.Split(text.Trim(),@"(?<=[.!?…])\s+(?=[А-ЯЁA-Z«—–])").ToList();
        int length=text.Length;
        while(sentences.Count>2 && length>target*1.08)
        {
            int index=Enumerable.Range(1,sentences.Count-2).MinBy(i=>Math.Abs(length-sentences[i].Length-1-target));
            int reduced=length-sentences[index].Length-1;
            if(Math.Abs(reduced-target)>=Math.Abs(length-target))break;
            sentences.RemoveAt(index);length=reduced;
        }
        return string.Join(" ",sentences);
    }

    internal static async Task<RetellingResult> Run(string root,BookDocument book,string mode,bool significance,string model,int workers,
        Ask ask,IProgress<ProcessingProgress>? progress,CancellationToken token,bool compact=false,
        string profileKey="",LibraryStage[]? assignedStages=null,bool auditActors=false, Func<string,int>? workersFor=null)
    {
        if(!Supports(mode))throw new ArgumentException("Неизвестный объём пересказа.",nameof(mode));
        Directory.CreateDirectory(root);
        using var guard=ThesisProcessing.Acquire(root);
        var watch=Stopwatch.StartNew();
        var elapsed=new Dictionary<string,double>();
        double since=0;
        void End(string name){double now=watch.Elapsed.TotalSeconds;elapsed[name]=now-since;since=now;}
        void Report(WorkflowPhase phase,int done,int total,string label)
        {
            string title = phase == WorkflowPhase.Writing ? "Написание" : label;
            string unit = label == ActorReview ? "сцен" : phase is WorkflowPhase.Characters or WorkflowPhase.Writing ? "пакетов сцен" : "действий";
            MelloMeter.Current?.Report(title, label, done, total, unit);
            progress?.Report(new(label,done,total,phase));
        }
        Report(WorkflowPhase.Preparation,0,1,"Подготовка текста");
        var index=TextIndex.For(book);
        string bookDir=Path.Combine(root,"books",index.BookId);
        if(!File.Exists(Path.Combine(bookDir,"library-book.json"))) ResultStore.SaveBook(root,book);
        string folder=Folder(bookDir,significance,model,compact,profileKey), edition=Path.Combine(folder,mode), output=Path.Combine(edition,"result.json");
        if(File.Exists(output) && LibraryCatalog.ReadResult(output) is {} saved && ResultReadiness.Ready(saved) &&
            (!auditActors || ActorAuditCompleted(saved)))return saved;
        using var accounting=RetellingAccounting.Begin(edition);
        var scenes=SceneMapping.Split(index);
        if(scenes.Length==0)throw new InvalidDataException("В книге нет текста.");
        var planningPackets=SceneMapping.Pack(scenes,14000);
        var packets=compact?SceneMapping.Pack(scenes,21000):planningPackets;
        var shared=Path.Combine(bookDir,"chunks",Version,"maps",ResultStore.Hash(model));
        var graphFile=MapPath(folder,compact);
        bool cachedMap=File.Exists(graphFile);
        bool combined=compact&&!cachedMap;
        LibraryStage[] stages=assignedStages??[new("notes","Карта сцен","LM Studio",model),new("writing","Художественный пересказ","LM Studio",model),new("verification","Выборочная проверка","LM Studio",model)];
        ResultStore.Write(Path.Combine(folder,"run-info.json"),new{Version,Provider=stages.Any(s=>s.Provider=="GPT API")?"Профиль моделей":"LM Studio",Model=model,Stages=stages});
        string Source(Scene s)=>book.Text[s.Start..s.End].Trim();
        ParallelOptions Options(string operation) => new() { MaxDegreeOfParallelism = workersFor?.Invoke(operation) ?? Math.Max(1,workers), CancellationToken = token };
        End("Подготовка текста");
        if (!combined) Report(WorkflowPhase.Characters,0,packets.Length,"Герои и сцены");
        SceneMap? graph=null;
        int imported=0;
        if(cachedMap)
        {
            graph=ResultStore.Read<SceneMap>(graphFile);
            End("Герои и сцены (кэш)");
            MelloMeter.Current?.Finish("Герои и сцены", true);
            Report(WorkflowPhase.Events,1,1,"Связи событий");
            MelloMeter.Current?.Finish("Связи событий", true);
        }
        else if(!combined)
        {
            var old=SceneMapping.Import(bookDir,book.Text,scenes,token);
            imported=old.Count;
            var notes=new SceneNote[scenes.Length];
            int done=0;
            await Parallel.ForEachAsync(packets,Options("scene-map"),async (packet,ct)=>{
                string path=Path.Combine(shared,"cards",packet[0].Id+".json");
                SceneNote[] rows;
                if(File.Exists(path))rows=ResultStore.Read<SceneNote[]>(path);
                else
                {
                    var missing=packet.Where(s=>!s.Heading&&!old.ContainsKey(s.Id)).ToArray();
                    var found=await Query<SceneNote>(missing,s=>new{id=s.Id,text=Source(s)},
                        "Для каждой сцены дай id, главное событие, канонические имена участников, краткое имя сюжетной линии, явное последствие и значимость 1–5. perspective: кто сообщает событие и это факт рассказчика, слух, воспоминание или намерение; пусто, если различие несущественно. causeId — id более ранней сцены пакета с явной причиной, иначе 0. aliases — только явные варианты имени в виде прозвище=имя из actors.",Cards,ask,ct);
                    rows=packet.Select(s=>old.GetValueOrDefault(s.Id)??found.FirstOrDefault(n=>n?.Id==s.Id&&!string.IsNullOrWhiteSpace(n.Event)&&n.Actors!=null)
                        ??new SceneNote(s.Id,Source(s)[..Math.Min(200,Source(s).Length)],[],"","",2)).ToArray();
                    rows=rows.Select(n=>n.CauseId>=packet[0].Id && n.CauseId<n.Id?n:n with{CauseId=0}).ToArray();
                    ResultStore.Write(path,rows);
                }
                foreach(var row in rows)notes[row.Id-1]=row;
                Report(WorkflowPhase.Characters,Interlocked.Increment(ref done),packets.Length,"Герои и сцены");
            });
            End("Герои и сцены");
            Report(WorkflowPhase.Events,0,1,"Связи событий");
            graph=SceneMapping.Graph(notes);ResultStore.Write(graphFile,graph);
        }
        End("Карта событий");
        Report(WorkflowPhase.Selection,0,1,"Отбор содержания");
        int target=RetellingProtocol.Target(mode,book.Text.Length);
        var notesById=graph?.Scenes.ToDictionary(n=>n.Id);
        var turns=graph?.Scenes.Where(n=>!string.IsNullOrWhiteSpace(n.Thread)).GroupBy(n=>n.Thread,StringComparer.OrdinalIgnoreCase)
            .SelectMany(g=>new[]{g.First().Id,g.Last().Id}).ToHashSet();
        var degree=graph?.Links.GroupBy(e=>e.To).ToDictionary(g=>g.Key,g=>g.Count());
        double Weight(Scene s)=>significance?0.78+0.085*Math.Clamp(notesById![s.Id].Weight,1,5)+0.035*Math.Min(4,degree!.GetValueOrDefault(s.Id))+(turns!.Contains(s.Id)?0.12:0):1;
        var quotas=new int[scenes.Length];
        foreach(var packet in planningPackets)
        {
            var narrative=packet.Where(s=>!s.Heading).ToArray();
            double pool=Math.Max(0,(packet[^1].End-packet[0].Start)*int.Parse(mode)/100.0-packet.Where(s=>s.Heading).Sum(s=>Source(s).Length));
            double weights=narrative.Sum(s=>(s.End-s.Start)*Weight(s));
            foreach(var s in packet)quotas[s.Id-1]=s.Heading?Source(s).Length:Math.Max(1,(int)Math.Round(pool*(s.End-s.Start)*Weight(s)/weights));
        }
        ResultStore.Write(Path.Combine(edition,"plan.json"),quotas);
        End("Отбор содержания");
        int written=0;
        var paragraphs=new RetellingParagraph[scenes.Length];
        string Ref(Scene s)=>"scene:"+s.Id;
        RetellingParagraph Paragraph(Scene s,string value)=>new(value,[Ref(s)]){Heading=s.Heading,IntegrityChecked=true};
        string Exact(Scene s,int limit,bool end)
        {
            var lines=end?s.Lines.Reverse():s.Lines.AsEnumerable();
            int lo=end?s.End:s.Start,hi=lo;
            foreach(var line in lines)
            {
                int nextLo=Math.Min(lo,line.Start),nextHi=Math.Max(hi,line.End);
                if(hi>lo && Math.Abs(nextHi-nextLo-limit)>=Math.Abs(hi-lo-limit))break;
                lo=nextLo;hi=nextHi;
            }
            return book.Text[lo..hi].Trim();
        }
        var combinedNotes=combined?new SceneNote[scenes.Length]:null;
        int verbatimCharacters=0, covered=0, outputCharacters=0;
        Report(WorkflowPhase.Writing,0,packets.Length,combined?"Написание и карта сцен":"Написание по сценам");
        MelloMeter.Current?.Volume(input: scenes.Sum(s => s.End - s.Start), covered: 0, output: 0);
        await Parallel.ForEachAsync(packets,Options(compact ? "scene-map-write" : "scene-write"),async (packet,ct)=>{
            string path=Path.Combine(edition,"parts",packet[0].Id+".json");
            RetellingParagraph[] rows;
            if(compact)
            {
                var savedPacket=File.Exists(path)?ResultStore.Read<CompactPacket>(path):
                    await WriteCompact(packet,book.Text,quotas,notesById,Exact,ask,ct);
                if(!File.Exists(path))ResultStore.Write(path,savedPacket);
                rows=savedPacket.Paragraphs;
                if(combinedNotes!=null)
                    foreach(var note in savedPacket.Notes)combinedNotes[note.Id-1]=note;
                Interlocked.Add(ref verbatimCharacters,savedPacket.VerbatimCharacters);
            }
            else if(File.Exists(path))rows=ResultStore.Read<RetellingParagraph[]>(path);
            else
            {
                bool hybrid=mode=="75";
                var missing=packet.Where(s=>!s.Heading).ToArray();
                var tails=missing.ToDictionary(s=>s.Id,s=>hybrid?Exact(s,(int)(quotas[s.Id-1]*0.79),true):"");
                var requested=missing.Where(s=>!hybrid||tails[s.Id].Length<Source(s).Length && quotas[s.Id-1]-tails[s.Id].Length>45).ToArray();
                object Payload(Scene s){
                    var note=notesById![s.Id];
                    string tail=tails[s.Id],text=Source(s);
                    return new{id=s.Id,target=Math.Max(1,quotas[s.Id-1]-tail.Length),previous=s.Id>1?notesById[s.Id-1].Event:"",note.Event,note.Consequence,note.Perspective,
                        original=hybrid?text[..Math.Max(0,text.Length-tail.Length)]:text,continues=tail[..Math.Min(100,tail.Length)]};
                }
                var drafts=await Query<Passage>(requested,Payload,hybrid?
                    "Для каждой сцены напиши связующее начало длиной target знаков по original. Далее читатель увидит continues. Не повторяй его. Верни id и text.":
                    "Для каждого id перескажи original художественной прозой по-русски, примерно target ЗНАКОВ, сохраняя действия, причины и развязку. previous дан для перехода. Слух, воспоминание и намерение оставь в точке раскрытия и сохрани их носителя. Верни id и text.",Prose,ask,ct);
                rows=packet.Select(s=>{
                    if(s.Heading)return Paragraph(s,Source(s));
                    int quota=quotas[s.Id-1];
                    string draft=drafts.FirstOrDefault(x=>x?.Id==s.Id)?.Text?.Trim()??"";
                    draft=FitProse(draft,hybrid?Math.Max(1,quota-tails[s.Id].Length):quota);
                    if(hybrid)draft=(draft+" "+tails[s.Id]).Trim();
                    string fallback=Exact(s,quota,s.Id==packet[^1].Id);
                    if(draft.Length==0 || Math.Abs(draft.Length-quota)>quota*.18 && Math.Abs(fallback.Length-quota)<Math.Abs(draft.Length-quota))draft=fallback;
                    return Paragraph(s,draft);
                }).ToArray();
                ResultStore.Write(path,rows);
            }
            for(int i=0;i<packet.Length;i++)paragraphs[packet[i].Id-1]=rows[i];
            MelloMeter.Current?.Volume(covered: Interlocked.Add(ref covered, packet.Sum(s => s.End - s.Start)),
                output: Interlocked.Add(ref outputCharacters, rows.Sum(r => r.Text.Length)));
            Report(WorkflowPhase.Writing,Interlocked.Increment(ref written),packets.Length,combined?"Написание и карта сцен":"Написание по сценам");
        });
        End("Написание");
        if(combinedNotes!=null)
        {
            graph=SceneMapping.Graph(combinedNotes);
            ResultStore.Write(graphFile,graph);
            notesById=graph.Scenes.ToDictionary(n=>n.Id);
            End("Сборка карты");
            MelloMeter.Current?.Finish("Герои и сцены", false);
            MelloMeter.Current?.Finish("Связи событий", false);
        }
        Report(WorkflowPhase.Verification,0,1,PlotReview);
        var sample=scenes.Where(s=>!s.Heading).ToArray();
        var selected=sample.Length==0?[]:new[]{sample[0],sample[sample.Length/2],sample[^1]}.DistinctBy(s=>s.Id).ToArray();
        string reviewPath=Path.Combine(edition,"review.json");
        var findings=File.Exists(reviewPath)?ResultStore.Read<Finding[]>(reviewPath):await Query<Finding>(selected,
            s=>new{id=s.Id,original=Source(s),draft=paragraphs[s.Id-1].Text},
            "Сравни original и draft. Верни только серьёзные сюжетные ошибки: id, problem и полный исправленный текст correction сопоставимой длины. Если ошибок нет, верни [].",Review,ask,token);
        ResultStore.Write(reviewPath,findings);
        var issues=new List<IntegrityFinding>();
        foreach(var f in findings.Where(f=>f!=null&&selected.Any(s=>s.Id==f.Id)))
        {
            var s=scenes[f.Id-1];
            string correction=FitProse(f.Correction?.Trim()??"",quotas[f.Id-1]);
            paragraphs[f.Id-1]=Paragraph(s,correction.Length>0 && Math.Abs(correction.Length-quotas[f.Id-1])<quotas[f.Id-1]*.13?correction:Exact(s,quotas[f.Id-1],true));
        }
        int[] auditedScenes = [];
        int actorEdits = 0;
        if(auditActors)
        {
            End("Сюжетная проверка");
            Report(WorkflowPhase.Verification,0,sample.Length,ActorReview);
            (auditedScenes,actorEdits)=await AuditActors(scenes,book.Text,paragraphs,edition,ask,Options("scene-actors"),
                (done,total)=>Report(WorkflowPhase.Verification,done,total,ActorReview),
                stages.FirstOrDefault(stage => stage.Key == "scene-actors")?.Model ?? model);
            End("Сверка действий персонажей");
        }
        Report(WorkflowPhase.Verification,0,1,Assembly);
        string integrityPolicy = auditActors ? ActorAuditPolicy : Version;
        var references=new List<RetellingReference>();
        var citations=new List<KinshipCitation>();
        foreach(var s in scenes)
        {
            token.ThrowIfCancellationRequested();
            var ids=new List<string>();
            foreach(var l in s.Lines)
            {
                ids.Add($"s:{l.Number}:{l.Start}:{l.End}");
                citations.Add(new(index.BookId,0,l.ParagraphNumber,l.Number,l.NumberInParagraph,l.Start,l.End,book.Text[l.Start..l.End],"scene"));
            }
            references.Add(new(Ref(s),notesById![s.Id].Event,ids.ToArray()));
            if(string.IsNullOrWhiteSpace(paragraphs[s.Id-1].Text)||!paragraphs[s.Id-1].Sources.Contains(Ref(s))||s.Id>1&&s.Start<scenes[s.Id-2].End)
                issues.Add(new("error",[s.Id],"Нарушены порядок или привязка сцены.",[]));
        }
        IEnumerable<RetellingParagraph> ReadingParagraphs(Scene scene)
        {
            var paragraph=paragraphs[scene.Id-1];
            int cursor=scene.Start;
            foreach(string line in paragraph.Text.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                int at=book.Text.IndexOf(line,cursor,scene.End-cursor,StringComparison.Ordinal);
                if(at<0){yield return paragraph with{Text=line};continue;}
                cursor=at+line.Length;
                var exact=scene.Lines.Where(l=>l.Start<cursor && l.End>at).Select(l=>$"s:{l.Number}:{l.Start}:{l.End}").ToArray();
                yield return paragraph with{Text=line,Sources=exact.Length>0?exact:paragraph.Sources};
            }
        }
        var parts=packets.Select((packet,i)=>new RetellingPart("packet-"+i,packet[0].Chapter is {Length:>0} chapter?chapter:"Часть "+(i+1),
            packet.Sum(s=>quotas[s.Id-1]),packet.SelectMany(ReadingParagraphs).ToArray(),[],true){IntegrityVerified=packet.All(s=>!issues.Any(f=>f.Paragraphs.Contains(s.Id))),ReviewPolicy=integrityPolicy}).ToArray();
        var result=new RetellingResult(Version,index.BookId,ResultStore.Hash(Version+mode+significance+model+(compact?CompactMethod:"")+profileKey+(auditActors?ActorAuditPolicy:"")),mode,book.Text.Length,target,
            parts.Length,parts.Length,true,parts,references.ToArray(),citations.ToArray(),[]);
        if(!RetellingProtocol.InRange(mode,result.Actual,target))issues.Add(new("error",[],$"Объём {result.Actual} при ориентире {target}.",[]));
        CoherenceCheck[] checks =
            [new("structure","source-order",scenes.Select(s=>s.Id).ToArray(),"Проверены источники и порядок всех сцен.",[],true),
             new("sample","model-sample",selected.Select(s=>s.Id).ToArray(),$"Модель сопоставила с оригиналом {selected.Length} сцен. Замечаний обработано: {findings.Length}.",[],true)];
        if(auditActors)checks=[..checks,new("actor-attribution","actor-attribution",auditedScenes,
            $"Luna сверила действия и реплики в {auditedScenes.Length} сценах. Исправлений: {actorEdits}.",[],true)];
        result=result with{Complete=issues.Count==0,IntegrityPolicy=integrityPolicy,Integrity=new(true,issues.Count==0,
            parts.Sum(p=>p.Paragraphs.Length),parts.Sum(p=>p.Paragraphs.Length),[],checks,issues.ToArray())};
        End(auditActors?"Проверка привязок и объёма":"Проверка");
        ResultStore.Write(Path.Combine(edition,"timing.json"),new{Seconds=elapsed,ImportedScenes=imported,CachedMap=cachedMap,
            VerbatimCharacters=verbatimCharacters,Scenes=scenes.Length,Packets=packets.Length,Sample=selected.Select(s=>s.Id),AuditedScenes=auditedScenes,ActorEdits=actorEdits,Model=model});
        ResultStore.Write(output,result);
        MelloMeter.Current?.Volume(output: result.Actual, final: true);
        Report(WorkflowPhase.Verification,1,1,Assembly);
        return result;
    }
}
