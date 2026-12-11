// Организует полный художественный пересказ и сохранение частей. Отпечаток исходной подготовки
// определяет, какой результат подходит для продолжения.

using System.Text.Json;
using System.Text.Encodings.Web;
namespace BookForm;

public static class RetellingAnalysis
{
    static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    static string Serialize(object value)=>JsonSerializer.Serialize(value,Json);
    public static string Fingerprint(KinshipGraph people,EventGraph events,string version=RetellingProtocol.Version)=>ResultStore.Hash(Serialize(new{Version=version,Characters=EventAnalysis.Fingerprint(people),Events=events}));
    public static string Folder(string chunks,KinshipGraph people,EventGraph events,string provider,string model,LibraryStage[]? stages=null)=>LibraryCatalog.SelectRunFolder(Path.Combine(chunks,"retelling",ResultStore.Hash(Fingerprint(people,events)+"|"+provider+"|"+model+PromptCatalog.Revision(PromptRoute.LiteraryTools))),stages);
    public static async Task<RetellingResult> Run(BookDocument book,IReadOnlyList<TextChunk> chunks,string chunkFolder,KinshipGraph people,EventGraph events,
        string provider,string model,string mode,IKinshipModel llm,IProgress<string>? progress,Action<RetellingResult>? updated,CancellationToken token,IProgress<ProcessingProgress>? measured=null,LibraryStage[]? stages=null,bool revise=false)
    {
        if(!RetellingProtocol.Modes.Contains(mode))throw new InvalidDataException("Неизвестный режим пересказа.");
        if(!people.Complete||!events.Complete||!people.ImportanceFinal)throw new InvalidDataException("Сначала завершите анализ героев и событий.");
        string bookId=ResultStore.BookId(book),fingerprint=Fingerprint(people,events);
        if(people.BookId!=bookId||events.BookId!=bookId||people.ChunkHash!=KinshipAnalysis.ChunkHash(chunks)||events.ChunkHash!=people.ChunkHash||events.CharacterFingerprint!=EventAnalysis.Fingerprint(people))throw new InvalidDataException("Графы не соответствуют книге или друг другу.");
        string folder=Folder(chunkFolder,people,events,provider,model,stages),variant=Path.Combine(folder,mode),prepared=Path.Combine(folder,"preparation");
        Directory.CreateDirectory(prepared);Directory.CreateDirectory(variant);
        using var guard=new FileStream(Path.Combine(folder,"run.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        // Preparation protocol is unchanged. Reuse its exact saved work without modifying v1.
        string legacy=Path.Combine(chunkFolder,"retelling",ResultStore.Hash(Fingerprint(people,events,"retelling-v1")+"|"+provider+"|"+model),"preparation");
        if(!File.Exists(Path.Combine(prepared,"work.json"))&&File.Exists(Path.Combine(legacy,"work.json"))){
            foreach(string file in Directory.GetFiles(legacy,"*.json"))File.Copy(file,Path.Combine(prepared,Path.GetFileName(file)),false);
            ResultStore.Write(Path.Combine(prepared,"reused-from.json"),new{Folder=legacy,Protocol=RetellingProtocol.Prepare});
        }
        ResultStore.Write(Path.Combine(chunkFolder,"latest-retelling.json"),new{Folder=folder});
        ResultStore.Write(Path.Combine(folder,"run-info.json"),new{RetellingProtocol.Version,BookId=bookId,Fingerprint=fingerprint,provider,model,SourceLength=book.Text.Length,Stages=stages??LibraryCatalog.DescribeStages(chunkFolder,people,null,provider,model)});
        foreach(var (name,prompt) in new[]{("prepare",RetellingProtocol.Prepare),("write",RetellingProtocol.Write),("digest",RetellingProtocol.Digest),("about",RetellingProtocol.About),("review",RetellingProtocol.Review),("repair",RetellingProtocol.Repair),("variant-audit",RetellingIntegrityProtocol.Audit),("final-audit",RetellingIntegrityProtocol.Final),("overview-outline",RetellingIntegrityProtocol.Outline)})ResultStore.Text(Path.Combine(folder,"prompts",name+".txt"),prompt);
        var logical=File.Exists(Path.Combine(chunkFolder,"logical-blocks.json"))?ResultStore.Read<LogicalBlockIndex>(Path.Combine(chunkFolder,"logical-blocks.json")):LogicalBlocks.Build(book);
        string workPath=Path.Combine(prepared,"work.json");List<StoryWork> work;
        if(File.Exists(workPath))work=ResultStore.Read<List<StoryWork>>(workPath);
        else{
            work=StoryText.Plan(book,chunks,logical);
            for(int i=0;i<work.Count;i++)if(work[i].Lines.Sum(l=>l.Text.Length)>6000){var split=StoryText.Split(work[i],logical);work.RemoveAt(i);work.InsertRange(i,split);i--;}
            ResultStore.Write(workPath,work);
        }
        var cards=new List<RetellingCard>();
        var references=new Dictionary<string,RetellingReference>();var citations=new Dictionary<string,KinshipCitation>();
        var warnings=new List<string>();var parts=new List<RetellingPart>();int plannedTotal=0;
        var result=new RetellingResult(RetellingProtocol.Version,bookId,fingerprint,mode,book.Text.Length,RetellingProtocol.Target(mode,book.Text.Length),0,0,false,[],[],[],[]){PlanCoveragePolicy=PlanCoverage.Policy};
        // A completed result is immutable for this exact input/model/version snapshot.
        string resultPath=Path.Combine(variant,"result.json");
        object resultDependencies=new{bookId,fingerprint,mode,provider,model,Prompt=RetellingProtocol.Write,Review=MaterialRetellingReview.Prompt,Policy=MaterialRetellingReview.Policy,Volume=RetellingVolume.PlanPolicy,Plan=PlanCoverage.Policy};
        bool currentResult=!File.Exists(resultPath)||Artifacts.TryRead<RetellingResult>(resultPath,resultDependencies,r=>r.BookId==bookId&&r.Fingerprint==fingerprint&&r.Mode==mode&&r.PlanCoveragePolicy==PlanCoverage.Policy,out _);
        if(File.Exists(resultPath)){
            var saved=ResultStore.Read<RetellingResult>(resultPath);
            if(!currentResult)ResultStore.Write(Path.Combine(variant,"revisions","result-"+ResultStore.Hash(Serialize(saved))+".json"),saved);
            if(saved.BookId!=bookId||saved.Fingerprint!=fingerprint||saved.Mode!=mode)throw new InvalidDataException("Сохранённый пересказ относится к другой версии данных.");
            bool volumeReady=mode=="about"||RetellingProtocol.InRange(mode,saved.Actual,saved.Target);
            if(!volumeReady&&saved.Complete){
                ResultStore.Write(Path.Combine(variant,"revisions","result-"+ResultStore.Hash(Serialize(saved))+".json"),saved);
                saved=saved with{Complete=false,Warnings=[..saved.Warnings.Where(w=>!w.StartsWith("Объём вне допуска:")),VolumeWarning(saved.Actual,saved.Target)]};
                ResultStore.Write(resultPath,saved);
            }
            if(currentResult&&volumeReady&&ResultReadiness.Ready(saved)&&saved.Parts.All(PartReady)){updated?.Invoke(saved);return saved;}
            updated?.Invoke(saved);
            if(currentResult&&ResultReadiness.TransitionsCurrent(saved)&&mode!="about"&&saved.IntegrityPolicy==MaterialRetellingReview.Policy&&saved.Integrity?.Complete==true&&!saved.Parts.Any(p=>MaterialRetellingReview.NeedsCorrection(p.Issues)&&p.CorrectionPolicy!=PlanCoverage.CorrectionPolicy)&&
                (saved.Integrity.Passed==false&&saved.Completed==saved.Total&&saved.Parts.Length==saved.Total||volumeReady||saved.Completed==saved.Total&&saved.Parts.Length==saved.Total&&saved.Total>0&&saved.Parts.All(p=>p.VolumePolicy==RetellingVolume.PlanPolicy)))return saved;
        }
        string auditPath=Path.Combine(folder,"preparation-source-preflight.json");
        var sourceCheck=new SourcePreflight(book.Text,auditPath);
        foreach(var unit in work)foreach(var line in unit.Lines)
            sourceCheck.Resolve(new(line.Start,line.End,line.Text),line.Start,line.End,unit.Key);
        sourceCheck.Save(auditPath);
        int restored=work.Count(w=>File.Exists(Path.Combine(prepared,w.Key+".json")));
        measured?.Report(new("Пересказ: подготовка эпизодов",restored,work.Count,WorkflowPhase.Selection){Step="prepare"});
        object preparedGate=new();int finishedPreparation=restored;
        var preparedGroups=await ParallelWork.Map(work.Select((w,i)=>(w,i)).ToArray(),llm.Parallelism,async entry=>{
            bool cached=File.Exists(Path.Combine(prepared,entry.w.Key+".json"));
            var rows=await PrepareCard(entry.w,entry.i);
            if(!cached)lock(preparedGate){measured?.Report(new("Пересказ: подготовка эпизодов",++finishedPreparation,work.Count,WorkflowPhase.Selection){Step="prepare"});}
            return rows;
        },token);
        // Inspect every scene structurally; audit risky scenes and a stable sample
        // against the original before selecting/compressing any narrative notes.
        var originalCards=preparedGroups.SelectMany(x=>x).ToArray();
        ResultStore.Write(workPath,originalCards.Select(c=>c.Work).ToArray());
        var verifiedCards=SourcePreflight.PrepareCards(originalCards,book.Text,folder);
        var coveredCards=await PlanCoverage.Run(verifiedCards,events,folder,Request,token,measured,llm.Parallelism);
        foreach(var card in coveredCards){
            cards.Add(card);warnings.AddRange(card.Warnings);AddSources(card.Work);
            foreach(var fact in card.Facts)references[fact.Id]=new(fact.Id,fact.Text,card.Work.Lines.Where(l=>fact.Evidence.Contains(l.Sentence)).Select(RetellingProtocol.SourceId).ToArray());
        }
        ResultStore.Write(workPath,cards.Select(c=>c.Work).ToArray());
        async Task<RetellingCard[]> PrepareCard(StoryWork w,int i){
            token.ThrowIfCancellationRequested();string path=Path.Combine(prepared,w.Key+".json"),splitPath=Path.Combine(prepared,"splits",w.Key+".json");RetellingCard card;
            if(!File.Exists(path)&&File.Exists(splitPath))return await Children(ResultStore.Read<StoryWork[]>(splitPath));
            if(File.Exists(path))card=ResultStore.Read<RetellingCard>(path);
            else if(RetellingProtocol.StructuralCard(w) is {} separator){card=separator;ResultStore.Write(path,card);AppLog.Write("retelling.preparation.separator",new{w.Key,w.Chunk});}
            else try{
                progress?.Report($"Подготовка пересказа: порция {i+1}/{work.Count}, чанк {w.Chunk}.");
                var relevant=events.Events.Where(e=>EventEvidence.All(e).Any(c=>w.Lines.Any(l=>l.Start<c.End&&l.End>c.Start))).ToArray();
                var eventIds=relevant.Select(e=>e.Id).ToHashSet();
                var edges=events.Links.Where(e=>eventIds.Contains(e.From)||eventIds.Contains(e.To)).ToArray();
                var ids=relevant.SelectMany(e=>e.Participants).Select(p=>p.PersonId).Concat(people.Characters.Where(p=>p.Mentions.Any(c=>w.Lines.Any(l=>l.Start<c.End&&l.End>c.Start))).Select(p=>p.Id)).ToHashSet();
                var neighborIds=edges.SelectMany(e=>new[]{e.From,e.To}).Where(id=>!eventIds.Contains(id)).ToHashSet();
                var input=new{current=Lines(w.Lines),sourceContext=Lines(w.Context),events=relevant.Select(EventMemory.Card),relatedEvents=events.Events.Where(e=>neighborIds.Contains(e.Id)).Select(EventMemory.Card),
                    dependencies=edges.Select(e=>new{e.From,e.To,e.Type,e.Certainty,e.Reason}),
                    characters=people.Characters.Where(p=>ids.Contains(p.Id)).Select(p=>new{p.Id,p.Name,importance=people.Importance.FirstOrDefault(x=>x.CharacterId==p.Id)?.Status}),
                    narrativePosition=new{part=i+1,total=work.Count}};
                var contextualInput=EventUnderstandingContext.With(input,events.Understanding,eventIds);
                string raw=await Request("prepare-"+w.Key,RetellingProtocol.Prepare,contextualInput);
                var reply=RetellingProtocol.ParseCard(raw,w);
                if(reply.Facts==null||reply.Facts.Length==0)throw new JsonException("Нет смысловых заметок эпизода.");
                var allowed=w.Lines.Select(l=>l.Sentence).ToHashSet();var notes=new List<RetellingFact>();var notices=new List<string>(reply.ReferenceWarnings);
                foreach(var fact in reply.Facts){
                    if(fact==null||string.IsNullOrWhiteSpace(fact.Text))continue;
                    var evidence=(fact.Evidence??[]).Where(allowed.Contains).Distinct().ToArray();
                    if(evidence.Length==0){notices.Add("Заметка без исходного основания оставлена в ответе модели: "+fact.Text);continue;}
                    notes.Add(fact with{Id="f:"+w.Key+":"+(notes.Count+1),Level=fact.Level is 25 or 50 or 75?fact.Level:75,
                        Events=(fact.Events??[]).Where(id=>events.Events.Any(e=>e.Id==id)).Distinct().ToArray(),Evidence=evidence});
                }
                if(notes.Count==0)throw new JsonException("Нет заметок с адресами исходного текста.");
                card=new(w.Key,w,reply.Title??"Эпизод",reply.Synopsis??"",notes.ToArray(),notices.ToArray());ResultStore.Write(path,card);
            }catch(JsonException ex){
                AppLog.Write("retelling.preparation.invalid_response",new{w.Key,w.Chunk},ex);
                throw new InvalidDataException($"Некорректный ответ для фрагмента {w.Key}: {ex.Message} Исходник не дробился; ответ сохранён для исправления.",ex);
            }catch(Exception ex)when(Splittable(ex)){
                var split=StoryText.Split(w,logical);ResultStore.Write(splitPath,split);AppLog.Write("retelling.prepare.split",new{w.Key,Reason=ex.Message});return await Children(split);
            }

            return [card];
            async Task<RetellingCard[]> Children(StoryWork[] children){var rows=new List<RetellingCard>();foreach(var child in children)rows.AddRange(await PrepareCard(child,i));return rows.ToArray();}
        }
        RetellingReference[] overview=[];
        if(mode=="about"){
            overview=await Overview(cards.ToArray());
            // Keep this method's own narrative notes and provenance; share only the
            // literary assessment/writing/checking stage, with its advisory length.
            return await LiteraryAbout.Run(book,chunks,overview,folder,new SignificanceSession(folder,llm,token,measured),result,progress,updated,token,events.Understanding,revise);
        }
        List<RetellingTask> tasks;
        string tasksPath=Path.Combine(variant,"tasks.json");
        object taskDependencies=new{mode,Cards=cards,events,Length=book.Text.Length,Policy=PlanCoverage.Policy};
        if(Artifacts.TryRead<List<RetellingTask>>(tasksPath,taskDependencies,t=>t.All(x=>cards.Any(c=>c.Key==x.Card)),out var savedTasks))tasks=savedTasks;
        else{
            string plansPath=Path.Combine(folder,"plans.json");
            object planDependencies=new{Cards=cards,events,Length=book.Text.Length,Policy=PlanCoverage.Policy};
            var plans=Artifacts.TryRead<RetellingPlan[]>(plansPath,planDependencies,p=>RetellingProtocol.Modes.Where(m=>m!="about").All(m=>p.Any(x=>x.Mode==m)),out var savedPlans)?savedPlans:RetellingPlanning.Build(cards.ToArray(),events,book.Text.Length);
            Artifacts.Write(plansPath,plans,planDependencies);tasks=plans.Single(p=>p.Mode==mode).Tasks.ToList();
            Artifacts.Write(tasksPath,tasks,taskDependencies);
        }
        string contractPath=Path.Combine(variant,"obligations.json");NarrativeObligation[] obligations;
        object contractDependencies=new{Cards=cards,tasks,events,Policy="obligations-v1"};
        if(Artifacts.TryRead<NarrativeObligation[]>(contractPath,contractDependencies,o=>o.Select(r=>r.Id).Distinct().Count()==o.Length,out var savedObligations))obligations=savedObligations;
        else{
            obligations=RetellingContracts.Build(cards.ToArray(),tasks.ToArray(),events);
            Artifacts.Write(contractPath,obligations,contractDependencies);
        }
        foreach(var r in obligations)if(!references.ContainsKey(r.Id))references[r.Id]=new(r.Id,r.Text,r.Sources);
        PlanCoverage.VerifyAssignments(obligations,tasks.ToArray());
        foreach(var c in events.Links.SelectMany(e=>e.Evidence))citations[$"s:{c.SentenceNumber}:{c.Start}:{c.End}"]=c;
        foreach(var c in events.Events.SelectMany(EventEvidence.All))citations[$"s:{c.SentenceNumber}:{c.Start}:{c.End}"]=c;
        result=result with{IntegrityPolicy=MaterialRetellingReview.Policy};
        var factMap=cards.SelectMany(c=>c.Facts).ToDictionary(f=>f.Id);
        var materialRatings=obligations.ToDictionary(o=>o.Id,o=>new SignificanceRating(o.Id,
            factMap.TryGetValue(o.Id,out var fact)?(fact.Level==25?9:fact.Level==50?7:3):9,
            factMap.ContainsKey(o.Id)?"Сохранённый смысловой план: существенное развитие.":"Необходимая причинная связь или предпосылка.",false,[]));
        plannedTotal=tasks.Count;
        int already=tasks.Count(t=>File.Exists(Path.Combine(variant,"parts",t.Key+".json")));
        measured?.Report(new("Пересказ: написание и проверка",already,tasks.Count,WorkflowPhase.Writing){Step="write"});
        // First reuse/write the planned text. Only an out-of-range, semantically ready
        // whole result justifies volume work; stop extra requests as soon as it fits.
        var predecessorBaseline=RetellingContinuity.Baseline(variant,tasks.Select(t=>t.Key));
        int projectedLength=0;
        for(int pass=0;pass<2;pass++){
        bool volumePass=pass==1;
        if(volumePass){projectedLength=result.Actual;parts.Clear();}
        for(int i=0;i<tasks.Count;i++){
            token.ThrowIfCancellationRequested();var task=tasks[i];string path=Path.Combine(variant,"parts",task.Key+".json");
            var stored=File.Exists(path)?ResultStore.Read<RetellingPart>(path):null;
            object partDependencies=new{task,Requirements=RetellingContracts.ForTask(obligations,task),Prompt=RetellingProtocol.Write,Review=MaterialRetellingReview.Prompt,Policy=MaterialRetellingReview.Policy,Plan=PlanCoverage.Policy,provider,model};
            bool currentArtifact=stored==null||Artifacts.TryRead<RetellingPart>(path,partDependencies,p=>p.Key==task.Key,out _);
            string predecessorHash=RetellingContinuity.Hash(parts.LastOrDefault());
            bool contextChanged=stored!=null&&(stored.PredecessorHash??predecessorBaseline.GetValueOrDefault(task.Key,predecessorHash))!=predecessorHash;
            int StoredLength()=>stored==null?0:string.Join("\n\n",stored.Paragraphs.Select(p=>p.Text)).Length;
            if(stored!=null&&currentArtifact&&!contextChanged&&PartReady(stored)&&(!volumePass||!RetellingVolume.ShouldAdjust(mode,projectedLength,result.Target,StoredLength(),task.Target)||
                stored.VolumePolicy==RetellingVolume.PlanPolicy)){parts.Add(stored);Publish(false);continue;}
            try{
                if(stored!=null&&!volumePass)task=task with{Target=stored.Target};
                if(mode!="about")AddSources(task.Work);
                if(mode!="about"&&!volumePass&&stored==null){
                    int written=string.Join("\n\n",parts.SelectMany(p=>p.Paragraphs).Select(p=>p.Text)).Length;
                    int remaining=Math.Max(0,result.Target-written-(parts.Count>0?2:0));
                    int remainingWeight=tasks.Skip(i).Sum(t=>t.Target);
                    int requested=remainingWeight==0?task.Target:(int)Math.Round((double)remaining*task.Target/remainingWeight);
                    task=task with{Target=Math.Clamp(requested,Math.Max(1,task.Target/2),Math.Max(1,Math.Min(task.Target*3/2,task.Work.Lines[^1].End-task.Work.Lines[0].Start)))};
                    ResultStore.Write(Path.Combine(variant,"effective-tasks",task.Key+".json"),task);
                }
                string tail=string.Join("\n\n",parts.LastOrDefault()?.Paragraphs.Select(p=>p.Text)??[]);if(tail.Length>1200)tail=tail[^1200..];
                var localRequirements=RetellingContracts.ForTask(obligations,task);
                var selected=localRequirements.Select(r=>references[r.Id]).ToArray();
                var currentEventIds=cards.Where(c=>c.Key==task.Card).SelectMany(c=>c.Facts).SelectMany(f=>f.Events).ToHashSet();
                var predecessorIds=events.Links.Where(e=>currentEventIds.Contains(e.To)&&e.Type is "cause" or "motivation").Select(e=>e.From).ToHashSet();
                var actors=events.Events.Where(e=>currentEventIds.Contains(e.Id)).SelectMany(e=>e.Participants).Select(p=>p.PersonId).Where(id=>id.Length>0).ToHashSet();
                var relatedPastIds=events.Events.Where(e=>e.Participants.Any(p=>actors.Contains(p.PersonId))).Select(e=>e.Id).ToHashSet();
                var continuity=mode=="about"?[]:cards.Where(c=>c.Work.Lines[^1].End<=task.Work.Lines[0].Start).Reverse().SelectMany(c=>c.Facts)
                    .Where(f=>f.Events.Any(id=>predecessorIds.Contains(id)||relatedPastIds.Contains(id))).OrderByDescending(f=>f.Events.Any(predecessorIds.Contains)).ThenBy(f=>f.Level).Take(12).Select(f=>references[f.Id]).ToArray();
                var dependencyIds=localRequirements.SelectMany(r=>r.Dependencies).ToHashSet();
                continuity=continuity.Concat(obligations.Where(r=>dependencyIds.Contains(r.Id)).Select(r=>references[r.Id])).DistinctBy(r=>r.Id).ToArray();
                var aliases=task.Work.Lines.Concat(task.Work.Context).Select(RetellingProtocol.SourceId).Concat(selected.Concat(continuity).Select(n=>n.Id)).Distinct().Select((id,n)=>new{id,alias="r"+(n+1)}).ToDictionary(x=>x.id,x=>x.alias);
                var originals=aliases.ToDictionary(p=>p.Value,p=>p.Key);var allowed=originals.Keys.ToHashSet();
                var localCatalog=obligations.Where(r=>aliases.ContainsKey(r.Id)).Select(r=>r with{Id=aliases[r.Id],Dependencies=r.Dependencies.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray()}).ToArray();
                var available=parts.SelectMany(p=>p.Paragraphs).Where(p=>p.IntegrityChecked).SelectMany(p=>p.Covered).Where(aliases.ContainsKey).Select(id=>aliases[id]).Distinct().ToArray();
                int paragraphCount=File.Exists(path)?ResultStore.Read<RetellingPart>(path).Paragraphs.Length:Math.Max(1,(int)Math.Round(task.Target/650.0));
                if(!File.Exists(path)&&mode!="about"&&selected.Length>0)paragraphCount=Math.Min(paragraphCount,selected.Length);
                int paragraphTargetCharacters=Math.Max(1,(task.Target-2*(paragraphCount-1))/paragraphCount);
                var assignments=Enumerable.Range(0,paragraphCount).Select(n=>localRequirements.Where((_,j)=>Math.Min(paragraphCount-1,j*paragraphCount/Math.Max(1,localRequirements.Length))==n)
                    .Select(r=>localCatalog.Single(x=>x.Id==aliases[r.Id])).ToArray()).ToArray();
                var paragraphPlan=assignments.Select((requirements,n)=>new{paragraph=n+1,targetCharacters=paragraphTargetCharacters,targetWords=Math.Max(1,paragraphTargetCharacters/7),requiredNotes=requirements.Select(r=>r.Id).ToArray()}).ToArray();
                var input=EventUnderstandingContext.With(new{mode,outputTarget=task.Target,targetWords=Math.Max(1,task.Target/7),paragraphCount,paragraphTargetCharacters,
                    source=Lines(task.Work.Lines,aliases),sourceContext=Lines(task.Work.Context,aliases),previousTail=tail,continuityNotes=continuity.Select(n=>new{Id=aliases[n.Id],n.Text}),
                    selectedNotes=selected.Select(n=>new{Id=aliases[n.Id],n.Text}),paragraphPlan,obligations=localCatalog,
                    planQuality=new{policy=PlanCoverage.Policy,writing=PlanCoverage.WritingGuidance,review=PlanCoverage.ReviewGuidance},
                    instruction=mode=="about"?"Обзор всей книги, 5000–6000 символов":"Порядок изложения как в оригинале"},events.Understanding,currentEventIds);
                progress?.Report($"{RetellingProtocol.Label(mode)}: фрагмент {i+1}/{tasks.Count}, ориентир {task.Target:N0} символов.");
                var risks=MaterialRetellingReview.Risks(localRequirements,materialRatings,events.Understanding,currentEventIds.ToArray());
                if(contextChanged)risks=[..risks,RetellingContinuity.Risk];
                if(!currentArtifact)risks=[..risks,new("artifact","Изменён текст фрагмента или зависимости его проверки; перепроверь содержание по оригиналу.")];
                var critical=localRequirements.Where(o=>risks.Any(r=>r.Id==o.Id)).Select(o=>localCatalog.Single(c=>c.Id==aliases[o.Id])).ToArray();
                string raw;
                if(File.Exists(path)){
                    var saved=ResultStore.Read<RetellingPart>(path);
                    raw=Serialize(new{paragraphs=saved.Paragraphs.Select(p=>new{text=p.Text,sources=p.Sources.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray()})});
                }else raw=await Request(mode+"-write-"+task.Key,RetellingProtocol.Write,input);
                // A saved semantic verdict remains valid for unchanged prose. Audit only
                // the proposed volume edit, not the old text again.
                var draft=stored!=null&&currentArtifact&&!contextChanged&&PartReady(stored)?new RetellingDraft(stored.Paragraphs.Select(p=>p with{
                    Sources=p.Sources.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray(),
                    Covered=p.Covered.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray()}).ToArray()){SourceRefutations=stored.SourceRefutations.Select(r=>r with{Id=aliases.GetValueOrDefault(r.Id,r.Id)}).ToArray()}:await Select(raw,"initial");
                var issues=CheckSources(draft,allowed);issues.AddRange(draft.IntegrityIssues);bool reviewed=true;
                int Length(RetellingDraft d)=>string.Join("\n\n",d.Paragraphs.Select(p=>p.Text)).Length;
                if(MaterialRetellingReview.NeedsCorrection(issues)){
                    SaveRevision("initial",new{Draft=draft,Issues=issues,Target=task.Target,Actual=Length(draft)});
                    try{
                        string attemptPath=Path.Combine(variant,"revisions",task.Key+"-attempt.json");int attempt=File.Exists(attemptPath)?ResultStore.Read<int>(attemptPath):1;ResultStore.Write(attemptPath,attempt);
                        var repaired=await Select(await Request(mode+"-repair-"+task.Key,RetellingProtocol.Repair+"\n"+MaterialRetellingReview.CorrectionGuidance,new{original=input,candidate=draft,issues,sourceEvidence=SourceEvidence(draft),actual=Length(draft),outputTarget=task.Target,attempt}),"repair-"+attempt);
                        var repairIssues=CheckSources(repaired,allowed);repairIssues.AddRange(repaired.IntegrityIssues);bool repairReviewed=true;
                        int errors=issues.Count(x=>x.Severity=="error"),newErrors=repairIssues.Count(x=>x.Severity=="error");
                        SaveRevision("repaired",new{Draft=repaired,Issues=repairIssues,Target=task.Target,Actual=Length(repaired)});
                        int bad=draft.Paragraphs.Count(p=>!p.IntegrityChecked),newBad=repaired.Paragraphs.Count(p=>!p.IntegrityChecked);
                        if(newBad<bad||(newBad==bad&&(repairReviewed||!reviewed)&&(newErrors<errors||newErrors==errors&&Math.Abs(Length(repaired)-task.Target)<Math.Abs(Length(draft)-task.Target)))){draft=repaired;issues=repairIssues;reviewed=repairReviewed;}
                    }catch(Exception ex)when(ReviewFailure(ex,token)){issues.Add(new(0,"uncertain","Исправление не завершено; исходный фрагмент сохранён: "+AppLog.Redact(ex.Message)));}
                }
                if(MaterialRetellingReview.NeedsCorrection(issues)){
                    try{
                        var affected=issues.Any(x=>x.Paragraph==0)?Enumerable.Range(0,draft.Paragraphs.Length).ToArray():issues.Where(x=>x.Paragraph>0&&x.Paragraph<=draft.Paragraphs.Length).Select(x=>x.Paragraph-1).Distinct().Order().ToArray();
                        var patchRaw=await Request(mode+"-critical-repair-"+task.Key,RetellingProtocol.Repair+"\n"+MaterialRetellingReview.CriticalCorrectionMarker+"\n"+MaterialRetellingReview.CorrectionGuidance+
                            PromptSupplement.ParagraphPatch.Text,
                            new{original=input,candidate=draft,patchParagraphs=affected.Select(n=>new{paragraph=n+1,draft.Paragraphs[n].Text}),issues,sourceEvidence=SourceEvidence(draft),outputTarget=Math.Max(task.Target,affected.Sum(n=>draft.Paragraphs[n].Text.Length)),policy=PlanCoverage.CorrectionPolicy});
                        var patch=RetellingVariantGate.Read(patchRaw,ignoreEmptyParagraphs:true);
                        if(patch.Length!=affected.Length||patch.Any(p=>p.Length!=1))throw new InvalidDataException("Ответственное исправление вернуло неверное число абзацев; исходный текст сохранён.");
                        var merged=draft.Paragraphs.ToArray();for(int n=0;n<affected.Length;n++)merged[affected[n]]=new(patch[n][0].Text,patch[n][0].Sources);
                        var corrected=await Select(Serialize(new{paragraphs=merged}),"critical-repair");
                        var remaining=CheckSources(corrected,allowed);remaining.AddRange(corrected.IntegrityIssues);
                        SaveRevision("critical-repaired",new{Draft=corrected,Issues=remaining});
                        if(!MaterialRetellingReview.NeedsCorrection(remaining)){draft=corrected;issues=remaining;}
                    }catch(Exception ex)when(ReviewFailure(ex,token)){issues.Add(new(0,"uncertain","Ответственное исправление не завершено: "+AppLog.Redact(ex.Message)));}
                }
                string volumePolicy=stored?.VolumePolicy??"";
                if(volumePass&&RetellingVolume.ShouldAdjust(mode,projectedLength,result.Target,Length(draft),task.Target)&&!MaterialRetellingReview.NeedsCorrection(issues)&&volumePolicy!=RetellingVolume.PlanPolicy){
                    progress?.Report($"Объём: фрагмент {i+1}/{tasks.Count}, {Length(draft):N0} → {task.Target:N0} символов.");
                    SaveRevision("before-volume",new{Draft=draft,Target=task.Target,Actual=Length(draft)});
                    var adjusted=await Select(await Request(mode+"-volume-"+task.Key,RetellingProtocol.Repair+"\n"+RetellingVolume.Guidance,
                        new{original=input,candidate=draft,outputTarget=task.Target,volume=new{actual=Length(draft),minimum=(int)Math.Ceiling(task.Target*.85),maximum=(int)Math.Floor(task.Target*1.15)}}),"volume");
                    SaveRevision("volume",new{Draft=adjusted,Issues=adjusted.IntegrityIssues,Target=task.Target,Actual=Length(adjusted)});
                    if(!MaterialRetellingReview.NeedsCorrection(adjusted.IntegrityIssues)&&Math.Abs(Length(adjusted)-task.Target)<Math.Abs(Length(draft)-task.Target)){draft=adjusted;issues=adjusted.IntegrityIssues.ToList();}
                    volumePolicy=RetellingVolume.PlanPolicy;
                }
                if(volumePass)projectedLength+=Length(draft)-StoredLength();
                if(!RetellingProtocol.InRange(mode,Length(draft),task.Target))issues.Add(new(0,"length",$"Объём {Length(draft):N0}, ориентир {task.Target:N0}. Текст не дополнен искусственно."));
                string title=mode=="about"?"О чём эта книга":cards.First(c=>c.Key==task.Card).Title;
                var part=new RetellingPart(task.Key,title,task.Target,draft.Paragraphs.Select(p=>p with{Sources=p.Sources.Select(id=>originals.GetValueOrDefault(id,id)).Distinct().ToArray(),Covered=p.Covered.Select(id=>originals.GetValueOrDefault(id,id)).ToArray(),Needs=p.Needs.Select(id=>originals.GetValueOrDefault(id,id)).ToArray()}).ToArray(),issues.Distinct().ToArray(),reviewed)
                    {PredecessorHash=predecessorHash,IntegrityVerified=draft.Paragraphs.All(p=>p.IntegrityChecked),VolumePolicy=volumePolicy,Obligations=localRequirements.Select(r=>r.Id).ToArray(),CorrectionPolicy=PlanCoverage.CorrectionPolicy,ReviewPolicy=MaterialRetellingReview.Policy,ReviewReasons=risks.Select(r=>r.Reason).ToArray(),CriticalObligations=critical.Select(r=>originals[r.Id]).ToArray(),SourceRefutations=draft.SourceRefutations.Select(r=>r with{Id=originals[r.Id]}).ToArray()};
                if(File.Exists(path))SaveRevision("saved",ResultStore.Read<RetellingPart>(path));
                Artifacts.Write(path,part,partDependencies);parts.Add(part);Publish(false);
                void SaveRevision(string name,object value)=>ResultStore.Write(Path.Combine(variant,"revisions",task.Key+"-"+name+"-"+ResultStore.Hash(Serialize(value))[..16]+".json"),value);
                Task<RetellingDraft> Select(string raw,string revision){
                    progress?.Report(risks.Length==0?$"Фрагмент {i+1}/{tasks.Count}: локальная проверка без запроса к модели.":$"Фрагмент {i+1}/{tasks.Count}: проверка ключевых и спорных моментов.");
                    return MaterialRetellingReview.Check(raw,paragraphCount,mode+"-"+task.Key+"-"+revision,input,critical,risks,allowed,Request,token);
                }
                object[] SourceEvidence(RetellingDraft candidate){
                    if(mode!="about")return []; // Percentage modes already include their original passage.
                    var snapshot=result with{References=references.Values.ToArray(),Citations=citations.Values.ToArray()};
                    var evidence=new List<object>();int quota=12000/Math.Max(1,candidate.Paragraphs.Length);
                    for(int p=0;p<candidate.Paragraphs.Length;p++){
                        var paragraph=candidate.Paragraphs[p];int left=quota;var seen=new HashSet<(int,int)>();
                        var words=System.Text.RegularExpressions.Regex.Matches(paragraph.Text.ToLowerInvariant(),@"\p{L}{4,}").Select(m=>m.Value[..Math.Min(5,m.Value.Length)]).ToHashSet();
                        var groups=paragraph.Sources.Select(id=>new{id,quotes=RetellingPlanning.Evidence(snapshot,[originals.GetValueOrDefault(id,id)])
                            .OrderByDescending(c=>words.Count(w=>c.Quote.Contains(w,StringComparison.OrdinalIgnoreCase))/Math.Sqrt(Math.Max(1,c.Quote.Length))).ToArray()}).ToArray();
                        for(int n=0;n<groups.Select(g=>g.quotes.Length).DefaultIfEmpty(0).Max();n++)foreach(var group in groups){
                            if(n>=group.quotes.Length)continue;var c=group.quotes[n];if(c.Quote.Length>left||!seen.Add((c.Start,c.End)))continue;
                            evidence.Add(new{paragraph=p+1,note=group.id,c.ChunkNumber,c.ParagraphNumber,c.SentenceNumber,text=c.Quote});left-=c.Quote.Length;
                        }
                    }
                    return evidence.ToArray();
                }
            }catch(Exception ex)when(mode!="about"&&!volumePass&&Splittable(ex)){
                var split=StoryText.Split(task.Work,logical);var amounts=RetellingPlanning.Allocate(task.Target,split.Select(w=>w.Lines.Sum(l=>l.Text.Length)).ToArray(),split.Select(w=>(double)w.Lines.Sum(l=>l.Text.Length)).ToArray());
                tasks.RemoveAt(i);tasks.InsertRange(i,split.Select((w,n)=>new RetellingTask(w.Key,task.Card,w,task.Facts,amounts[n])));Artifacts.Write(tasksPath,tasks,taskDependencies);plannedTotal=tasks.Count;AppLog.Write("retelling.write.split",new{task.Key,Reason=ex.Message});i--;continue;
            }
            measured?.Report(new("Пересказ: написание и проверка",parts.Count,tasks.Count,WorkflowPhase.Writing){Step="write"});
        }
        Publish(false);
        token.ThrowIfCancellationRequested();
        progress?.Report("Итог: объединение проверок значимых моментов без повторного прохода по абзацам.");
        result=result with{Integrity=MaterialRetellingReview.Finish(result,obligations.Where(o=>materialRatings[o.Id].Essential||materialRatings[o.Id].Weight>=7).ToArray(),variant)};
        bool semanticReady=result.Integrity is {Complete:true,Passed:true}&&parts.All(PartReady);
        Publish(semanticReady);
        if(pass==1||!semanticReady||RetellingProtocol.InRange(mode,result.Actual,result.Target))break;
        }
        return result;

        object Lines(StoryLine[] lines,Dictionary<string,string>? aliases=null)=>lines.Select(l=>new{id=aliases?.GetValueOrDefault(RetellingProtocol.SourceId(l))??RetellingProtocol.SourceId(l),sentence=l.Sentence,paragraph=l.Paragraph,text=l.Text});
        void AddSources(StoryWork w){foreach(var c in EventEvidence.Get(book,chunks,w,w.Lines.Concat(w.Context).Select(l=>l.Sentence).ToArray(),"retelling"))citations[$"s:{c.SentenceNumber}:{c.Start}:{c.End}"]=c;}
        void Publish(bool complete){
            var notices=warnings.ToList();string text=string.Join("\n\n",parts.SelectMany(p=>p.Paragraphs).Select(p=>p.Text));
            if(complete&&!RetellingProtocol.InRange(mode,text.Length,result.Target)){
                notices.Add(VolumeWarning(text.Length,result.Target));complete=false;
            }
            result=result with{Completed=parts.Count,Total=plannedTotal,Complete=complete,Parts=parts.ToArray(),References=references.Values.ToArray(),Citations=citations.Values.ToArray(),Warnings=notices.Distinct().ToArray()};
            ResultStore.Write(resultPath,result);Artifacts.Record(resultPath,resultDependencies);ResultStore.Text(Path.Combine(variant,"retelling.txt"),result.Text);updated?.Invoke(result);
        }
        async Task<RetellingReference[]> Overview(RetellingCard[] all){
            string digestFolder=Path.Combine(folder,"overview");Directory.CreateDirectory(digestFolder);
            // A thematic overview needs character development and the closing perspective,
            // not just the shortest sequence of external actions.
            var current=all.Where(c=>c.Facts.Length>0).SelectMany(c=>c.Facts.Where(f=>f.Level<=50||f.Kind is "theme" or "thought" or "relationship" or "motive").DefaultIfEmpty(c.Facts[0])).DistinctBy(f=>f.Id).Select(f=>references[f.Id]).ToArray();int level=0;
            while(await llm.CountAsync(RetellingProtocol.About,Serialize(new{notes=current.Select(n=>new{n.Id,n.Text})}),token)>10000){
                var groups=new List<RetellingReference[]>();var batch=new List<RetellingReference>();
                foreach(var note in current){
                    var candidate=batch.Append(note).ToArray();
                    if(batch.Count>0&&await llm.CountAsync(RetellingProtocol.Digest,Serialize(new{notes=candidate.Select(n=>new{n.Id,n.Text})}),token)>7000){groups.Add(batch.ToArray());batch.Clear();}
                    batch.Add(note);
                }
                if(batch.Count>0)groups.Add(batch.ToArray());var next=new List<RetellingReference>();int done=0;object digestGate=new();
                void DigestDone(){lock(digestGate)measured?.Report(new("Пересказ: общий план книги",++done,groups.Count,WorkflowPhase.Selection){Step="outline"});}
                measured?.Report(new("Пересказ: общий план книги",0,groups.Count,WorkflowPhase.Selection){Step="outline"});
                var summaries=await ParallelWork.Map(groups,llm.Parallelism,async group=>{
                    token.ThrowIfCancellationRequested();
                    if(group.Length==1&&await llm.CountAsync(RetellingProtocol.Digest,Serialize(new{notes=group.Select(n=>new{n.Id,n.Text})}),token)<=7000){DigestDone();return new[]{group[0]};}
                    string key="digest-"+ResultStore.Hash(Serialize(group))[..24],path=Path.Combine(digestFolder,key+".json");RetellingReference[] notes;
                    if(File.Exists(path))notes=ResultStore.Read<RetellingReference[]>(path);
                    else{
                        var aliases=group.Select((n,i)=>new{id=n.Id,alias="r"+(i+1)}).ToDictionary(x=>x.alias,x=>x.id);
                        string rejected=path+".rejected.json";int attempt=File.Exists(rejected)?ResultStore.Read<int>(rejected):0;
                        string raw=await Request(key,RetellingProtocol.Digest,new{notes=group.Select((n,i)=>new{Id="r"+(i+1),n.Text}),attempt,
                            feedback=attempt>0?PromptSupplement.ShrinkSynopsis.Text:""});
                        using var doc=JsonDocument.Parse(raw);
                        notes=RetellingProtocol.Parse<RetellingReference[]>(doc.RootElement.GetProperty("notes").GetRawText());
                        var allowed=aliases.Keys.ToHashSet();notes=notes.Where(n=>n!=null&&!string.IsNullOrWhiteSpace(n.Text)&&n.Sources?.Any(allowed.Contains)==true).Select((n,i)=>n with{Id=key+":"+i,Sources=n.Sources.Where(allowed.Contains).Select(id=>aliases[id]).Distinct().ToArray()}).ToArray();
                        if(notes.Length==0){ResultStore.Write(rejected,attempt);throw new InvalidDataException("Модель вернула пустой общий план; заметки и ответ сохранены. Повторный запуск использует этот ответ без нового платного запроса.");}
                        ResultStore.Write(path,notes);
                    }
                    DigestDone();return notes;
                },token);
                foreach(var note in summaries.SelectMany(x=>x)){references[note.Id]=note;next.Add(note);}
                // Check the whole level: a small, already concise tail need not shrink
                // at the same rate as the large batches that dominate the overview.
                if(next.Sum(n=>n.Text.Length)>=current.Sum(n=>n.Text.Length)*.85)
                    throw new InvalidDataException("Общий план книги не сократился достаточно. Заметки и ответы сохранены; повторный запуск использует кеш.");
                current=next.ToArray();if(++level>12)throw new InvalidDataException("Не удалось подготовить ограниченный общий план. Промежуточные заметки сохранены.");
            }
            ResultStore.Write(Path.Combine(digestFolder,"plan.json"),current);return current;
        }
        async Task<string> Request(string stage,string system,object input){
            if(system==RetellingProtocol.Write)system=PlanCoverage.WritePrompt;
            if(system==MaterialRetellingReview.Prompt)system=PlanCoverage.ReviewPrompt;
            token.ThrowIfCancellationRequested();string serialized=Serialize(input);
            string Prefix(string prompt)=>Path.Combine(folder,"requests",stage+"-"+ResultStore.Hash(prompt+"\n"+serialized)[..16]);
            // Keep old paid write/repair replies addressable without changing preparation,
            // plan versions or raw response files. Validate each under its own protocol.
            string? cachedLegacy=stage.Contains("-write-")&&system==PlanCoverage.WritePrompt?RetellingProtocol.LegacyWrite:
                stage.Contains("-repair-")&&system.StartsWith(RetellingProtocol.Repair)?system.Replace(RetellingProtocol.Repair,RetellingProtocol.LegacyRepair):null;
            var cached=new[]{system,cachedLegacy}.Where(p=>p!=null).SelectMany(p=>new[]{p!,p!.ReplaceLineEndings("\n"),p!.ReplaceLineEndings("\r\n")}.Distinct().Select(alias=>new{Prompt=p!,Prefix=Prefix(alias)}))
                .FirstOrDefault(p=>File.Exists(p.Prefix+".response.json"));
            string prefix=cached?.Prefix??Prefix(system.ReplaceLineEndings("\n"));
            string prompt=cached?.Prompt??system;
            return await RequestExecutor.Execute(new(stage,prompt,serialized,prefix),llm,token,measured,
                raw=>JsonResponseRecovery.Read(raw,prefix,prompt,serialized,llm,token,measured:measured,stage:stage));
        }
    }
    static string VolumeWarning(int actual,int target)=>$"Объём вне допуска: {actual:N0} символов при цели {target:N0}; требуется {Math.Ceiling(target*.85):N0}–{Math.Floor(target*1.15):N0}. Готовность не подтверждена; сохранённые этапы и текст доступны для продолжения.";
    // Решает, можно ли продолжить с уже сохранённой части. Простого наличия текста недостаточно, когда её
    // проверка осталась незавершённой.
    internal static bool PartReady(RetellingPart part)=>part.Reviewed&&part.IntegrityVerified&&part.Paragraphs.Length>0&&
        part.Paragraphs.All(p=>p.IntegrityChecked)&&!part.Issues.Any(i=>i.Severity is "error" or "uncertain");
    static bool Splittable(Exception e)=>e is StoryBudgetException||e is GenerationInterruptedException{Reason:"length" or "repetition"};
    static bool ReviewFailure(Exception e,CancellationToken token)=>e is IOException or InvalidDataException or JsonException or System.Net.Http.HttpRequestException||e is OperationCanceledException&&!token.IsCancellationRequested;
    // Проверяет адреса свидетельств в тексте задачи. Дальнейшие замечания и читательские переходы должны
    // вести к исходному фрагменту.
    static List<RetellingIssue> CheckSources(RetellingDraft draft,HashSet<string> allowed)=>draft.Paragraphs.Select((p,i)=>new{p,i}).Where(x=>x.p.Sources.Length==0||x.p.Sources.Any(s=>!allowed.Contains(s))).Select(x=>new RetellingIssue(x.i+1,"error","У абзаца отсутствуют корректные ссылки на исходные материалы.")).ToList();
}
