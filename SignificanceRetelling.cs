using System.Text.Json;
namespace BookForm;

public static class SignificanceRetelling
{
    public static string Folder(string chunks,KinshipGraph people,EventGraph events,string provider,string model,LibraryStage[]? stages=null)=>LibraryCatalog.SelectRunFolder(Path.Combine(chunks,"retelling-significance",ResultStore.Hash(RetellingAnalysis.Fingerprint(people,events,SignificanceProtocol.Version)+"|"+provider+"|"+model)),stages);
    public static async Task<RetellingResult> Run(BookDocument book,IReadOnlyList<TextChunk> chunks,string chunkFolder,KinshipGraph people,EventGraph events,
        string provider,string model,string mode,IKinshipModel llm,IProgress<string>? progress,Action<RetellingResult>? updated,CancellationToken token,IProgress<ProcessingProgress>? measured=null,LibraryStage[]? stages=null,bool revise=false)
    {
        if(!RetellingProtocol.Modes.Contains(mode)||!people.Complete||!events.Complete||!people.ImportanceFinal)throw new InvalidDataException("Нужны завершённые графы и допустимый режим пересказа.");
        string bookId=ResultStore.BookId(book),fingerprint=RetellingAnalysis.Fingerprint(people,events,SignificanceProtocol.Version);
        if(people.BookId!=bookId||events.BookId!=bookId||people.ChunkHash!=KinshipAnalysis.ChunkHash(chunks)||events.ChunkHash!=people.ChunkHash||events.CharacterFingerprint!=EventAnalysis.Fingerprint(people))throw new InvalidDataException("Графы не соответствуют книге и чанкам.");
        string folder=Folder(chunkFolder,people,events,provider,model,stages),variant=Path.Combine(folder,mode);Directory.CreateDirectory(variant);
        using var guard=new FileStream(Path.Combine(folder,"run.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var session=new SignificanceSession(folder,llm,token,measured);string resultPath=Path.Combine(variant,"result.json");
        var result=new RetellingResult(SignificanceProtocol.Version,bookId,fingerprint,mode,book.Text.Length,RetellingProtocol.Target(mode,book.Text.Length),0,0,false,[],[],[],[]);
        session.Save("run-info.json",new{Version=SignificanceProtocol.Version,BookId=bookId,Fingerprint=fingerprint,provider,model,SourceLength=book.Text.Length,Stages=stages??LibraryCatalog.DescribeStages(chunkFolder,people,null,provider,model)});
        ResultStore.Write(Path.Combine(chunkFolder,"latest-retelling-significance.json"),new{Folder=folder});
        foreach(var (name,prompt) in new[]{("rate",SignificanceProtocol.Rate),("edit",SignificanceProtocol.Edit),("audit",RetellingIntegrityProtocol.Audit),("final",RetellingIntegrityProtocol.Final)})ResultStore.Text(Path.Combine(folder,"prompts",name+".txt"),prompt);
        object resultDependencies=new{bookId,fingerprint,mode,provider,model,Prompt=SignificanceProtocol.Edit,Rate=SignificanceProtocol.Rate,Review=MaterialRetellingReview.Prompt,Policy=MaterialRetellingReview.Policy};
        bool currentResult=!File.Exists(resultPath)||Artifacts.TryRead<RetellingResult>(resultPath,resultDependencies,r=>r.BookId==bookId&&r.Fingerprint==fingerprint&&r.Mode==mode,out _);
        if(File.Exists(resultPath)){var saved=ResultStore.Read<RetellingResult>(resultPath);if(saved.BookId!=bookId||saved.Fingerprint!=fingerprint||saved.Mode!=mode)throw new InvalidDataException("Несовместимый сохранённый пересказ.");if(mode!="about"||saved.Version==LiteraryAbout.Version)updated?.Invoke(saved);if(currentResult&&ResultReadiness.Ready(saved)&&saved.IntegrityPolicy!=FragmentProtocol.VerificationPolicy)return saved;if(currentResult&&ResultReadiness.TransitionsCurrent(saved)&&mode!="about"&&saved.IntegrityPolicy==MaterialRetellingReview.Policy&&saved.Integrity?.Complete==true&&!MaterialRetellingReview.PendingCorrection(saved)&&(saved.Integrity.Passed==false&&saved.Completed==saved.Total&&saved.Parts.Length==saved.Total||RetellingProtocol.InRange(mode,saved.Actual,saved.Target)||!saved.Parts.Any(p=>p.VolumePolicy!=RetellingVolume.Policy||!p.VolumeSelectionExpanded)))return saved;}
        if(mode!="about"&&File.Exists(resultPath)){
            var ready=ResultStore.Read<RetellingResult>(resultPath);
            if(ready.IntegrityPolicy==FragmentProtocol.VerificationPolicy&&ResultReadiness.Ready(ready)){
                string savedBlocks=Path.Combine(chunkFolder,"logical-blocks.json");
                var sourceBlocks=File.Exists(savedBlocks)?ResultStore.Read<LogicalBlockIndex>(savedBlocks):LogicalBlocks.Build(book);
                var finished=await FragmentFinishing.Run(book,sourceBlocks,ready,variant,session,progress,token);
                updated?.Invoke(finished);return finished;
            }
        }
        string savedOutline=Path.Combine(folder,"outline","final.json");
        if(mode=="about"&&File.Exists(resultPath)&&File.Exists(savedOutline)&&ResultStore.Read<RetellingResult>(resultPath).Version==LiteraryAbout.Version)
            return await LiteraryAbout.Run(book,chunks,ResultStore.Read<RetellingReference[]>(savedOutline),folder,session,result,progress,updated,token,events.Understanding,revise);
        string blockPath=Path.Combine(chunkFolder,"logical-blocks.json");var logical=File.Exists(blockPath)?ResultStore.Read<LogicalBlockIndex>(blockPath):LogicalBlocks.Build(book);
        var cards=await SignificancePreparation.Load(book,chunks,chunkFolder,folder,people,events,provider,model,logical,session,measured,token);
        var (objects,units,citations)=await Task.Run(()=>SignificancePlanning.Catalog(book,chunks,cards,people,events,logical),token);
        string objectPath=Path.Combine(folder,"objects.json"),unitPath=Path.Combine(folder,"units.json");
        if(File.Exists(objectPath)&&SignificanceSession.Hash(ResultStore.Read<SignificanceObject[]>(objectPath))!=SignificanceSession.Hash(objects))session.Snapshot("catalog-history/objects",ResultStore.Read<SignificanceObject[]>(objectPath));
        if(File.Exists(unitPath)&&SignificanceSession.Hash(ResultStore.Read<SelectionUnit[]>(unitPath))!=SignificanceSession.Hash(units))session.Snapshot("catalog-history/units",ResultStore.Read<SelectionUnit[]>(unitPath));
        session.Save("objects.json",objects);session.Save("units.json",units);session.Save("citations.json",citations);
        if(mode!="about"){
            var drafted=await FragmentRetelling.Run(book,logical,objects,citations,folder,session,result,progress,updated,token,measured);
            var finished=await FragmentFinishing.Run(book,logical,drafted,variant,session,progress,token);
            updated?.Invoke(finished);return finished;
        }
        progress?.Report("Отбор по значимости: подготовка обзора всей книги и оценка событий, отношений и смысловых фрагментов.");
        var outline=await SignificancePreparation.Outline(cards,session,token,measured);
        if(mode=="about")return await LiteraryAbout.Run(book,chunks,outline,folder,session,result,progress,updated,token,events.Understanding,revise);
        var ratings=await SignificancePreparation.Rate(objects,outline,citations,folder,session,measured,token,events.Understanding);
        string planPath=Path.Combine(variant,"selection.json");SignificancePlan plan;
        object selectionDependenciesStamp=new{mode,book.Text.Length,objects,units,ratings,Policy="selection-v1"};
        if(Artifacts.TryRead<SignificancePlan>(planPath,selectionDependenciesStamp,p=>p.Mode==mode&&p.Kept.All(id=>objects.Any(o=>o.Id==id))&&p.Units.All(id=>units.Any(u=>u.Id==id)),out var storedSelection))plan=storedSelection;
        else{
            plan=await Task.Run(()=>SignificancePlanning.Select(mode,book.Text.Length,objects,units,ratings,p=>{
                ResultStore.Write(Path.Combine(variant,"selection-progress.json"),p);ResultStore.Write(Path.Combine(variant,"decisions",p.Decisions[^1].Step.ToString("D6")+".json"),p.Decisions[^1]);
                measured?.Report(new("Отбор: сокращение исходного материала",Math.Max(0,SignificancePlanning.Length(units)-p.Actual),Math.Max(1,SignificancePlanning.Length(units)-p.Target),WorkflowPhase.Selection){Step="selection"});
            },token),token);Artifacts.Write(planPath,plan,selectionDependenciesStamp);
        }
        var active=plan.Kept.ToHashSet();var kept=objects.Where(o=>active.Contains(o.Id)).ToArray();var selected=units.Where(u=>plan.Units.Contains(u.Id)).ToArray();
        ResultStore.Text(Path.Combine(variant,"selected-source.txt"),SignificancePlanning.Assemble(book,selected));
        var quotes=citations.ToDictionary(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}");var scoreMap=ratings.ToDictionary(r=>r.Id);
        var positions=kept.ToDictionary(o=>o.Id,o=>o.Sources.Select(id=>quotes[id].End).Max());
        var selectionDependencies=kept.ToDictionary(o=>o.Id,o=>o.Requires.Concat(scoreMap[o.Id].Requires).Distinct().ToArray());
        if(selectionDependencies.Values.SelectMany(x=>x).Any(id=>!active.Contains(id)))throw new InvalidDataException("Выборка потеряла необходимую предпосылку.");
        // Selection dependencies protect content, not chronological order. In particular,
        // event -> explanation -> event is a valid selection cycle, never a prose prerequisite cycle.
        var dependencies=kept.ToDictionary(o=>o.Id,o=>o.Kind is "cause" or "motivation"?o.Requires.Where(id=>id.StartsWith("event:")).ToArray():
            o.Requires.Where(id=>id.StartsWith("intro:")&&positions[id]<=positions[o.Id]).ToArray());
        foreach(var o in kept.Where(o=>o.Kind is "cause" or "motivation"))positions[o.Id]=dependencies[o.Id].Select(id=>positions[id]).Append(positions[o.Id]).Max();
        var obligations=kept.Select(o=>new NarrativeObligation(o.Id,o.Kind,o.Text,dependencies[o.Id],o.Sources,positions[o.Id],"selection")).OrderBy(o=>o.Position).ThenBy(o=>o.Kind is "cause" or "motivation"?1:0).ToArray();
        ResultStore.Write(Path.Combine(variant,"obligations.json"),obligations);
        var references=objects.Select(o=>new RetellingReference(o.Id,o.Text,o.Sources)).ToArray();var parts=new List<RetellingPart>();
        string taskPath=Path.Combine(variant,"edit-plan.json");object editDependencies=new{plan,selected,kept,citations,Policy="editing-v1"};
        bool reuseTasks=Artifacts.TryRead<List<SelectionEdit>>(taskPath,editDependencies,t=>t.All(e=>e.Required.All(id=>obligations.Any(o=>o.Id==id))),out var storedTasks);
        var tasks=reuseTasks?storedTasks:SignificancePlanning.EditingPlan(book,selected,kept,citations,plan.Target).ToList();
        // Move an explanatory obligation only as far as its latest necessary revelation.
        if(!reuseTasks){
            tasks=tasks.Select((t,i)=>t with{Required=obligations.Where(o=>i==tasks.FindIndex(x=>x.Slices[^1].End>=o.Position)).Select(o=>o.Id).ToArray()}).ToList();Artifacts.Write(taskPath,tasks,editDependencies);
        }
        result=result with{References=references,Citations=citations,Warnings=plan.Warnings,Total=tasks.Count,IntegrityPolicy=MaterialRetellingReview.Policy};Publish(false);
        measured?.Report(new("Отбор: литературная редактура",0,tasks.Count,WorkflowPhase.Writing){Step="write"});
        var predecessorBaseline=RetellingContinuity.Baseline(variant,tasks.Select(t=>t.Key));
        int projectedLength=0;
        for(int pass=0;pass<2;pass++){
        bool volumePass=pass==1;
        if(volumePass){projectedLength=result.Actual;parts.Clear();}
        for(int i=0;i<tasks.Count;i++){
            token.ThrowIfCancellationRequested();var task=tasks[i];string partPath=Path.Combine(variant,"parts",task.Key+".json");
            foreach(var slice in task.Slices)references=[..references.Where(r=>r.Id!=slice.Id),new(slice.Id,"Исходный фрагмент",citations.Where(c=>c.Start<slice.End&&c.End>slice.Start).Select(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}").ToArray())];
            // Keep ready saved fragments. Their completed checks are reusable; review only unfinished text.
            string tail=Tail(string.Join("\n\n",parts.LastOrDefault()?.Paragraphs.Select(p=>p.Text)??[]));
            var local=obligations.Where(o=>task.Required.Contains(o.Id)).ToArray();var needed=local.SelectMany(o=>o.Dependencies).ToHashSet();
            var context=obligations.Where(o=>needed.Contains(o.Id)&&!task.Required.Contains(o.Id)).ToArray();
            string previousOriginal=i>0?Tail(SliceText(tasks[i-1])):"",nextOriginal=i+1<tasks.Count?Head(SliceText(tasks[i+1])):"";
            var previouslyCovered=parts.SelectMany(p=>p.Paragraphs).Where(p=>p.IntegrityChecked).SelectMany(p=>p.Covered).Distinct().Order().ToArray();
            string contextHash=SignificanceSession.Hash(new{task,tail,local,context,previousOriginal,nextOriginal,previouslyCovered});string stamp=partPath+".context.json";
            string predecessorHash=RetellingContinuity.Hash(parts.LastOrDefault());
            bool contextChanged=predecessorBaseline.TryGetValue(task.Key,out var prior)&&(File.Exists(partPath)?ResultStore.Read<RetellingPart>(partPath).PredecessorHash??prior:prior)!=predecessorHash;
            object partDependencies=new{task,local,context,Prompt=SignificanceProtocol.Edit,Review=MaterialRetellingReview.Prompt,Policy=MaterialRetellingReview.Policy,provider,model};
            if(StructuralRetelling.Headings(book,task) is {} headings){
                var structural=new RetellingPart(task.Key,"Заголовок оригинала",task.Target,headings,[],true){
                    PredecessorHash=predecessorHash,IntegrityVerified=true,ReviewPolicy="source-heading-v1",
                    VolumePolicy=RetellingVolume.Policy,VolumeSelectionExpanded=true,CorrectionPolicy=MaterialRetellingReview.CorrectionPolicy};
                Artifacts.Write(partPath,structural,partDependencies);ResultStore.Write(stamp,contextHash);
                parts.Add(structural);Publish(false);
                measured?.Report(new("Отбор: литературная редактура",parts.Count,tasks.Count,WorkflowPhase.Writing){Step="write"});
                continue;
            }
            bool currentArtifact=!File.Exists(partPath)||Artifacts.TryRead<RetellingPart>(partPath,partDependencies,p=>p.Key==task.Key,out _);
            if(!currentArtifact)contextChanged=true;
            if(File.Exists(stamp)&&ResultStore.Read<string>(stamp)!=contextHash)contextChanged=true;
var excluded=objects.Where(o=>!active.Contains(o.Id)&&o.Sources.Any(id=>task.Slices.Any(s=>quotes[id].Start<s.End&&quotes[id].End>s.Start))).Select(o=>o.Text).ToArray();
            if(File.Exists(partPath)){var saved=ResultStore.Read<RetellingPart>(partPath);if(!contextChanged&&saved.IntegrityVerified&&saved.Reviewed&&!saved.Issues.Any(x=>x.Severity is "error" or "uncertain")&&(!volumePass||!RetellingVolume.ShouldAdjust(mode,projectedLength,plan.Target,string.Join("\n\n",saved.Paragraphs.Select(p=>p.Text)).Length,task.Target)||!RetellingVolume.NeedsPass(saved,excluded.Length>0))){parts.Add(saved);Publish(false);measured?.Report(new("Отбор: литературная редактура",parts.Count,tasks.Count,WorkflowPhase.Writing){Step="write"});continue;}}
            try{
                progress?.Report($"Отбор по значимости — {RetellingProtocol.Label(mode)}: литературная редактура {i+1}/{tasks.Count}.");
                var aliases=local.Concat(context).Select(o=>o.Id).Concat(task.Slices.Select(s=>s.Id)).Distinct().Select((id,n)=>(id,alias:"r"+(n+1))).ToDictionary(x=>x.id,x=>x.alias);var originals=aliases.ToDictionary(p=>p.Value,p=>p.Key);
                var catalog=local.Concat(context).DistinctBy(o=>o.Id).Select(o=>o with{Id=aliases[o.Id],Dependencies=o.Dependencies.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray(),Sources=[]}).ToArray();
                int count=Math.Max(1,Math.Min(Math.Max(1,local.Length),(int)Math.Round(task.Target/650.0)));
                var assignments=Enumerable.Range(0,count).Select(n=>local.Where((_,j)=>Math.Min(count-1,j*count/Math.Max(1,local.Length))==n).Select(o=>catalog.Single(c=>c.Id==aliases[o.Id])).ToArray()).ToArray();
                var available=parts.SelectMany(p=>p.Paragraphs).Where(p=>p.IntegrityChecked).SelectMany(p=>p.Covered).Where(aliases.ContainsKey).Select(id=>aliases[id]).Distinct().ToArray();
                var paragraphPlan=assignments.Select((r,n)=>new{paragraph=n+1,targetCharacters=Math.Max(1,task.Target/count),requiredNotes=r.Select(o=>o.Id).ToArray()}).ToArray();
                var source=task.Slices.Select(s=>new{id=aliases[s.Id],start=s.Start,end=s.End,text=book.Text[s.Start..s.End]}).ToArray();
                var obligationEvidence=Evidence(book.Text,local,task.Slices,quotes)
                    .Select(e=>e with{Id=aliases[e.Id]}).ToArray();

                var input=new{mode,outputTarget=task.Target,paragraphCount=count,paragraphPlan,source,previousOriginal,nextOriginal,previousTail=tail,
                    obligations=catalog.Select(o=>new{o.Id,o.Kind,o.Text,o.Dependencies}),obligationEvidence,alreadyCovered=available,excluded,aspectOnly=task.Key.Contains("-aspect")};
                string revisionPath=Path.Combine(variant,"revisions",task.Key+"-attempt.json");int attempt=File.Exists(revisionPath)?ResultStore.Read<int>(revisionPath):1;
                if(File.Exists(partPath)&&!ResultStore.Read<RetellingPart>(partPath).IntegrityVerified)attempt++;ResultStore.Write(revisionPath,attempt);
                var currentEventIds=local.Concat(context).SelectMany(o=>o.Dependencies.Append(o.Id)).Where(id=>id.StartsWith("event:",StringComparison.Ordinal)).Select(id=>id["event:".Length..]).ToArray();
                var contextualInput=EventUnderstandingContext.With(input,events.Understanding,currentEventIds);
                var risks=MaterialRetellingReview.Risks(local,scoreMap,events.Understanding,currentEventIds);
                if(contextChanged)risks=[..risks,currentArtifact?RetellingContinuity.Risk:new MaterialRetellingReview.Risk("artifact","Изменён текст фрагмента или зависимости его проверки; перепроверь содержание по оригиналу.")];
                var critical=local.Where(o=>risks.Any(r=>r.Id==o.Id)).Select(o=>catalog.Single(c=>c.Id==aliases[o.Id])).ToArray();
                var reviewInput=new{sourceContext=contextualInput,wholeBookOutline=outline,
                    extractedClaimEvidence=local.Where(o=>critical.Any(c=>c.Id==aliases[o.Id])).Select(o=>new{Id=aliases[o.Id],Complete=true,Quotes=o.Sources.Select(id=>quotes[id].Quote).ToArray()}).ToArray()};
                string raw;
                if(File.Exists(partPath)){
                    var saved=ResultStore.Read<RetellingPart>(partPath);
                    raw=SignificanceSession.Serialize(new{paragraphs=saved.Paragraphs.Select(p=>new{text=p.Text,sources=p.Sources.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray()})});
                }else raw=await session.Request(mode+"-"+task.Key+"-write",SignificanceProtocol.Edit,contextualInput);
                var stored=File.Exists(partPath)?ResultStore.Read<RetellingPart>(partPath):null;
                var draft=!contextChanged&&stored?.IntegrityVerified==true?new RetellingDraft(stored.Paragraphs.Select(p=>p with{Sources=p.Sources.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray(),Covered=p.Covered.Select(id=>aliases.GetValueOrDefault(id,id)).ToArray()}).ToArray()){SourceRefutations=stored.SourceRefutations.Select(r=>r with{Id=aliases.GetValueOrDefault(r.Id,r.Id)}).ToArray()}:await Select(raw,"initial");
                var issues=draft.IntegrityIssues.ToList();SaveRevision("initial",draft,issues);
                int written=string.Join("\n\n",parts.SelectMany(p=>p.Paragraphs).Select(p=>p.Text)).Length;
                if(MaterialRetellingReview.NeedsCorrection(issues)){
                    try{
                        // Retain the same plan and context. Only the current central text is revised.
                        var revision=new{input.mode,input.outputTarget,input.paragraphCount,input.paragraphPlan,input.source,input.previousOriginal,input.nextOriginal,input.previousTail,input.obligations,input.obligationEvidence,input.alreadyCovered,input.excluded,input.aspectOnly,
                            revision=new{draft,issues,actual=Length(draft),remainingTarget=Math.Max(1,plan.Target-written-(parts.Count>0?2:0))}};
                        var repaired=await Select(await session.Request(mode+"-"+task.Key+"-repair-"+attempt,SignificanceProtocol.Edit+"\n"+MaterialRetellingReview.CorrectionGuidance,EventUnderstandingContext.With(revision,events.Understanding,currentEventIds)),"repair-"+attempt);var newIssues=repaired.IntegrityIssues.ToList();SaveRevision("repaired",repaired,newIssues);
                        int bad=draft.Paragraphs.Count(p=>!p.IntegrityChecked),newBad=repaired.Paragraphs.Count(p=>!p.IntegrityChecked);
                        if(newBad<bad||newBad==bad&&(newIssues.Count(x=>x.Severity=="error")<issues.Count(x=>x.Severity=="error")||newIssues.Count(x=>x.Severity=="error")==issues.Count(x=>x.Severity=="error")&&Math.Abs(Length(repaired)-task.Target)<Math.Abs(Length(draft)-task.Target))){draft=repaired;issues=newIssues;}
                    }catch(Exception ex)when(Failure(ex,token)){issues.Add(new(0,"uncertain","Редакция не завершена; предыдущий текст сохранён: "+AppLog.Redact(ex.Message)));}
                }
                if(MaterialRetellingReview.NeedsCorrection(issues)){
                    try{
                        AppLog.Write("retelling.correction.escalated",new{mode,task.Key,Policy=MaterialRetellingReview.CorrectionPolicy,Issues=issues.Count});
                        var revision=new{input.mode,input.outputTarget,input.paragraphCount,input.paragraphPlan,input.source,input.previousOriginal,input.nextOriginal,input.previousTail,input.obligations,input.obligationEvidence,input.alreadyCovered,input.excluded,input.aspectOnly,
                            revision=new{draft,issues,actual=Length(draft),remainingTarget=Math.Max(1,plan.Target-written-(parts.Count>0?2:0))}};
                        var repaired=await Select(await session.Request(mode+"-"+task.Key+"-critical-repair",MaterialRetellingReview.CriticalCorrectionPrompt,EventUnderstandingContext.With(revision,events.Understanding,currentEventIds)),"critical-repair");
                        SaveRevision("critical-repaired",repaired,repaired.IntegrityIssues.ToList());
                        // A stronger editor is not trusted without the same source-aware check.
                        if(!MaterialRetellingReview.NeedsCorrection(repaired.IntegrityIssues)){draft=repaired;issues=repaired.IntegrityIssues.ToList();}
                    }catch(Exception ex)when(Failure(ex,token)){issues.Add(new(0,"uncertain","Ответственная редакция не завершена; предыдущий текст сохранён: "+AppLog.Redact(ex.Message)));}
                }
                if(MaterialRetellingReview.NeedsCorrection(issues)){
                    try{
                        var candidate=await RepairFragment(draft,"targeted-repair-v2");
                        if(!MaterialRetellingReview.NeedsCorrection(candidate.IntegrityIssues)){draft=candidate;issues=candidate.IntegrityIssues.ToList();}
                    }catch(Exception ex)when(Failure(ex,token)){issues.Add(new(0,"uncertain","Точечная правка не подтверждена; прежний текст сохранён: "+AppLog.Redact(ex.Message)));}
                }
                string volumePolicy=stored?.VolumePolicy??"";bool volumeSelectionExpanded=stored?.VolumeSelectionExpanded??false;
                if(volumePass&&RetellingVolume.ShouldAdjust(mode,projectedLength,plan.Target,Length(draft),task.Target)&&!MaterialRetellingReview.NeedsCorrection(issues)&&(volumePolicy!=RetellingVolume.Policy||!volumeSelectionExpanded&&excluded.Length>0)){
                    progress?.Report($"Объём: фрагмент {i+1}/{tasks.Count}, {Length(draft):N0} → {task.Target:N0} знаков. Восстановление содержательных деталей по исходнику.");
                    object VolumeInput()=>new{input.mode,input.outputTarget,input.paragraphCount,input.paragraphPlan,input.source,input.previousOriginal,input.nextOriginal,input.previousTail,input.obligations,input.obligationEvidence,input.alreadyCovered,excluded=Array.Empty<string>(),lowerPriorityNotes=input.excluded,input.aspectOnly,
                        volume=new{actual=Length(draft),charactersToTarget=task.Target-Length(draft),minimum=(int)Math.Ceiling(task.Target*.85),maximum=(int)Math.Floor(task.Target*1.15),paragraphMeasurements=draft.Paragraphs.Select((p,n)=>new{paragraph=n+1,characters=p.Text.Length}).ToArray(),draft}};
                    // Earlier persisted passes already attempted ordinary editing.
                    if(string.IsNullOrEmpty(volumePolicy)||!volumeSelectionExpanded){
                        var adjusted=await Select(await session.Request(mode+"-"+task.Key+"-volume",SignificanceProtocol.Edit+"\n"+RetellingVolume.Guidance,EventUnderstandingContext.With(VolumeInput(),events.Understanding,currentEventIds)),"volume");
                        await AcceptVolume("volume",adjusted);
                    }
                    if(!RetellingProtocol.InRange(mode,Length(draft),task.Target)){
                        progress?.Report($"Объём: ответственная редактура фрагмента {i+1}/{tasks.Count}; обычная правка не достигла диапазона.");
                        var adjusted=await Select(await session.Request(mode+"-"+task.Key+"-volume-critical-v2",RetellingVolume.CriticalPrompt,EventUnderstandingContext.With(VolumeInput(),events.Understanding,currentEventIds)),"volume-critical-v2");
                        await AcceptVolume("volume-critical-v2",adjusted);
                    }
                    async Task AcceptVolume(string kind,RetellingDraft adjusted){
                        SaveRevision(kind,adjusted,adjusted.IntegrityIssues.ToList());
                        // Preserve useful source-based expansion: try bounded factual repair before rejection.
                        // Only the responsible volume candidate merits this extra work.
                        if(kind=="volume-critical-v2"&&Math.Abs(Length(adjusted)-task.Target)<Math.Abs(Length(draft)-task.Target)&&MaterialRetellingReview.NeedsCorrection(adjusted.IntegrityIssues)){
                            try{adjusted=await RepairFragment(adjusted,"volume-targeted-v3");}
                            catch(Exception ex)when(Failure(ex,token)){AppLog.Write("retelling.volume.repair-rejected",new{task.Key},error:ex);}
                        }
                        AppLog.Write("retelling.volume.correction",new{task.Key,Kind=kind,Before=Length(draft),After=Length(adjusted),task.Target,Verified=!MaterialRetellingReview.NeedsCorrection(adjusted.IntegrityIssues)});
                        if(!MaterialRetellingReview.NeedsCorrection(adjusted.IntegrityIssues)&&Math.Abs(Length(adjusted)-task.Target)<Math.Abs(Length(draft)-task.Target)){draft=adjusted;issues=adjusted.IntegrityIssues.ToList();}
                    }
                    volumePolicy=RetellingVolume.Policy;volumeSelectionExpanded=true;
                }
                if(volumePass)projectedLength+=Length(draft)-(stored==null?0:string.Join("\n\n",stored.Paragraphs.Select(p=>p.Text)).Length);
                var normalized=draft.Paragraphs.Select(p=>p with{Sources=p.Sources.Select(id=>originals.GetValueOrDefault(id,id)).ToArray(),Covered=p.Covered.Select(id=>originals.GetValueOrDefault(id,id)).ToArray(),Needs=p.Needs.Select(id=>originals.GetValueOrDefault(id,id)).ToArray()}).ToArray();
                var part=new RetellingPart(task.Key,"Отобранный фрагмент "+(i+1),task.Target,normalized,issues.ToArray(),true){PredecessorHash=predecessorHash,IntegrityVerified=normalized.All(p=>p.IntegrityChecked),Obligations=task.Required,VolumePolicy=volumePolicy,VolumeSelectionExpanded=volumeSelectionExpanded,CorrectionPolicy=MaterialRetellingReview.CorrectionPolicy,ReviewPolicy=MaterialRetellingReview.Policy,ReviewReasons=risks.Select(r=>r.Reason).ToArray(),CriticalObligations=critical.Select(o=>originals[o.Id]).ToArray(),SourceRefutations=draft.SourceRefutations.Select(r=>r with{Id=originals[r.Id]}).ToArray()};
                if(File.Exists(partPath))session.Snapshot(mode+"/revisions",ResultStore.Read<RetellingPart>(partPath));Artifacts.Write(partPath,part,partDependencies);ResultStore.Write(stamp,contextHash);parts.Add(part);Publish(false);
                async Task<RetellingDraft> Select(string raw,string revision){
                    progress?.Report(risks.Length==0?$"Фрагмент {i+1}/{tasks.Count}: локальная проверка, без запроса к модели.":$"Фрагмент {i+1}/{tasks.Count}: проверка ключевых и спорных моментов ({risks.Length} оснований).");
                    return await MaterialRetellingReview.Check(raw,count,mode+"-"+task.Key+"-"+revision,reviewInput,critical,risks,originals.Keys.ToHashSet(),session.Request,token);
                }
                async Task<RetellingDraft> RepairFragment(RetellingDraft candidate,string key){
                    object? rejectedPatch=null;
                    // Paragraph zero denotes a missing meaning / whole-fragment defect.
                    for(int round=1;round<=3&&MaterialRetellingReview.NeedsCorrection(candidate.IntegrityIssues);round++){
                        var findings=candidate.IntegrityIssues;
                        var allowedParagraphs=AboutRepair.FragmentScope(candidate.Paragraphs.Length,findings);
                        var editInput=new{allowedParagraphs,paragraphs=candidate.Paragraphs,findings=findings.Select(x=>new AboutRepairFinding(x.Paragraph>0?[x.Paragraph]:[],x.Message)),
                            sourceEvidence=reviewInput,actualCharacters=Length(candidate),outputRange=new{minimum=(int)(task.Target*.85),maximum=(int)(task.Target*1.15)},rejectedPatch};
                        string revision=key+"-"+round;
                        var edits=RetellingProtocol.Parse<AboutTextEdits>(await session.Request(mode+"-"+task.Key+"-"+revision,AboutRepair.FragmentPrompt,editInput));
                        RetellingParagraph[] patched;
                        try{patched=AboutRepair.Apply(candidate.Paragraphs,edits,allowedParagraphs,enforceAboutRange:false);}
                        catch(InvalidDataException ex){
                            session.Snapshot(mode+"/revisions/"+task.Key+"-"+revision+"-rejected",new{edits,ex.Message});
                            rejectedPatch=new{edits,error=ex.Message,instruction="The patch was not applied. Copy before exactly from the supplied paragraph; it must occur once. Return corrected edits for the unchanged candidate."};
                            if(round==3)throw;
                            continue;
                        }
                        rejectedPatch=null;
                        candidate=await Select(SignificanceSession.Serialize(new{paragraphs=patched.Select(p=>new{text=p.Text,sources=p.Sources})}),revision);
                        SaveRevision(revision,candidate,candidate.IntegrityIssues.ToList());
                    }
                    return candidate;
                }
                void SaveRevision(string kind,RetellingDraft d,List<RetellingIssue> issues)=>session.Snapshot(mode+"/revisions/"+task.Key+"-"+kind,new{Draft=d,Issues=issues,Target=task.Target});
            }catch(Exception ex)when(SignificanceSession.Splittable(ex)){
                var split=Split(task,book,obligations);session.Snapshot(mode+"/edit-plans",tasks);tasks.RemoveAt(i);tasks.InsertRange(i,split);Artifacts.Write(taskPath,tasks,editDependencies);i--;continue;
            }
            measured?.Report(new("Отбор: литературная редактура",parts.Count,tasks.Count,WorkflowPhase.Writing){Step="write"});
        }
        Publish(false);
        token.ThrowIfCancellationRequested();
        progress?.Report("Итог: объединение сохранённых проверок ключевых моментов, без повторной проверки абзацев.");
        var criticalIds=obligations.Where(o=>scoreMap.TryGetValue(o.Id,out var rating)&&(rating.Essential||rating.Weight>=7)).ToArray();
        result=result with{Integrity=MaterialRetellingReview.Finish(result,criticalIds,variant)};
        bool semanticReady=result.Integrity.Complete&&result.Integrity.Passed&&parts.All(p=>p.IntegrityVerified);
        Publish(semanticReady);
        if(volumePass||!semanticReady||RetellingProtocol.InRange(mode,result.Actual,plan.Target))break;
        }
        return result;

        string SliceText(SelectionEdit t)=>string.Join("\n\n",t.Slices.Select(s=>book.Text[s.Start..s.End]));
        void Publish(bool complete){var warnings=plan.Warnings.ToList();int actual=string.Join("\n\n",parts.SelectMany(p=>p.Paragraphs).Select(p=>p.Text)).Length;
            if(complete&&!RetellingProtocol.InRange(mode,actual,plan.Target)){complete=false;warnings.Add($"Объём после редактуры: {actual:N0} символов, цель {plan.Target:N0}. Допуск ±15% от цели не выполнен. Нужна содержательная редактура объёма.");}
            result=result with{Parts=parts.ToArray(),Completed=parts.Count,Total=tasks.Count,Complete=complete,References=references,Warnings=warnings.ToArray()};ResultStore.Write(resultPath,result);Artifacts.Record(resultPath,resultDependencies);ResultStore.Text(Path.Combine(variant,"retelling.txt"),result.Text);updated?.Invoke(result);}
    }
    static int Length(RetellingDraft d)=>string.Join("\n\n",d.Paragraphs.Select(p=>p.Text)).Length;
    internal sealed record ObligationEvidence(string Id,int Start,int End,string Text);
    internal static ObligationEvidence[] Evidence(string text,NarrativeObligation[] obligations,SelectionSlice[] slices,IReadOnlyDictionary<string,KinshipCitation> quotes)
    {
        var evidence=new List<ObligationEvidence>();
        foreach(var obligation in obligations){
            // Graph events can join distant mentions. The current selected slice
            // alone cannot establish or refute the event's earlier occurrence.
            var ranges=obligation.Sources.Select(id=>quotes[id]).Where(c=>c.End<=obligation.Position&&
                !slices.Any(s=>s.Start<=c.Start&&s.End>=c.End)).OrderBy(c=>c.Start).ToArray();
            int start=-1,end=-1;
            foreach(var c in ranges){
                if(c.Start<0||c.End>text.Length||c.End<=c.Start||text[c.Start..c.End]!=c.Quote)
                    throw new InvalidDataException("Источник смысловой опоры не соответствует книге.");
                if(start>=0&&c.Start<=end){end=Math.Max(end,c.End);continue;}
                if(start>=0)evidence.Add(new(obligation.Id,start,end,text[start..end]));
                start=c.Start;end=c.End;
            }
            if(start>=0)evidence.Add(new(obligation.Id,start,end,text[start..end]));
        }
        return evidence.ToArray();
    }
    static string Tail(string s)=>s.Length<=1200?s:s[^1200..];
    static string Head(string s)=>s.Length<=1200?s:s[..1200];
    static bool Failure(Exception e,CancellationToken token)=>e is IOException or InvalidDataException or JsonException or System.Net.Http.HttpRequestException||e is OperationCanceledException&&!token.IsCancellationRequested;
    static SelectionEdit[] Split(SelectionEdit task,BookDocument book,NarrativeObligation[] obligations){
        if(task.Required.Length>12){int mid=task.Required.Length/2;return [task with{Key=task.Key+"-aspect-a",Required=task.Required[..mid],Target=Math.Max(1,task.Target/2)},task with{Key=task.Key+"-aspect-b",Required=task.Required[mid..],Target=Math.Max(1,task.Target-task.Target/2)}];}
        var slices=task.Slices;SelectionSlice[] left,right;
        if(slices.Length>1){int mid=slices.Length/2;left=slices[..mid];right=slices[mid..];}
        else{var s=slices[0];if(s.End-s.Start<256)throw new InvalidDataException("Не удалось отредактировать минимальную порцию. Исходник и ответы сохранены; повторный запуск продолжит работу.");int at=(s.Start+s.End)/2;int space=book.Text.IndexOf(' ',at,s.End-at);if(space>at&&space<s.End)at=space+1;
            if(char.IsHighSurrogate(book.Text[at-1])&&char.IsLowSurrogate(book.Text[at]))at++;left=[s with{Id=s.Id+"a",End=at}];right=[s with{Id=s.Id+"b",Start=at}];}
        var first=task.Required.Where(id=>obligations.Single(o=>o.Id==id).Position<=left[^1].End).ToArray();return [new(task.Key+"a",left,first,Math.Max(1,task.Target/2)),new(task.Key+"b",right,task.Required.Except(first).ToArray(),Math.Max(1,task.Target-task.Target/2))];
    }
}
