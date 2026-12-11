namespace BookForm;

public static class FragmentRetelling
{
    sealed record PartState(FragmentEdit Edit,FragmentAudit Audit){public bool VerificationComplete{get;init;}}
    sealed record BudgetCorrection(int Target,int Attempts,string ResultHash);
    sealed record Window(FragmentUnit[] Original,FragmentUnit[] Selected){public string Key=>Original[0].Id+"-"+Original[^1].Id;}
    sealed class RestoreSources(string[] units,string window):Exception("Проверка обнаружила потерянную исходную опору."){public string[] Units=>units;public string Window=>window;}
    public static async Task<RetellingResult> Run(BookDocument book,LogicalBlockIndex logical,SignificanceObject[] old,KinshipCitation[] citations,
        string folder,SignificanceSession session,RetellingResult initial,IProgress<string>? progress,Action<RetellingResult>? updated,CancellationToken token,IProgress<ProcessingProgress>? measured){
        string variant=Path.Combine(folder,initial.Mode),root=Path.Combine(variant,"safe-fragments"),resultPath=Path.Combine(variant,"result.json");
        string budgetPath=Path.Combine(root,"budget-correction.json");
        var budget=File.Exists(budgetPath)?ResultStore.Read<BudgetCorrection>(budgetPath):new(initial.Target,0,"");
        if(File.Exists(resultPath)){
            var previous=ResultStore.Read<RetellingResult>(resultPath);
            if(SameResultContext(previous,initial)&&ResultReadiness.Ready(previous)){
                updated?.Invoke(previous);return previous;
            }
            if(RevalidateVolume(previous,initial) is {} accepted){
                ResultStore.Write(resultPath,accepted);updated?.Invoke(accepted);return accepted;
            }
            if(previous.Version==initial.Version&&previous.Mode==initial.Mode&&previous.Completed==previous.Total&&previous.Parts.Length>0&&previous.Parts.All(p=>p.IntegrityVerified)&&previous.Integrity is {Complete:true,Passed:false} check&&check.Issues.Length==1&&check.Issues[0].Message.StartsWith("Объём ")&&previous.Actual>0){
                string hash=ResultStore.Hash(previous.Text);
                if(hash!=budget.ResultHash&&budget.Attempts<2){
                    budget=new(Math.Max(1,(int)Math.Round((double)budget.Target*initial.Target/previous.Actual)),budget.Attempts+1,hash);
                    ResultStore.Write(budgetPath,budget);
                }
            }
        }
        var units=FragmentGraph.Units(book,logical);var byUnit=units.ToDictionary(u=>u.Id);var source=units.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]);
        var windows=new List<FragmentUnit[]>();var windowBatch=new List<FragmentUnit>();int windowSize=0;
        foreach(var u in units){if(windowBatch.Count>0&&(windowSize+source[u.Id].Length>5500||u.Heading||windowBatch[0].Heading)){windows.Add(windowBatch.ToArray());windowBatch.Clear();windowSize=0;}windowBatch.Add(u);windowSize+=source[u.Id].Length;}if(windowBatch.Count>0)windows.Add(windowBatch.ToArray());
        var (anchors,links)=await FragmentGraph.Build(book,units,old,citations,folder,session,token,progress,measured);
        anchors=await FragmentProjectionPlanning.Run(initial.Mode,book.Text.Length,anchors,links,folder,session,token,progress);
        var references=units.Select(u=>new RetellingReference(u.Id,"Исходный фрагмент",citations.Where(c=>c.Start<u.End&&c.End>u.Start).Select(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}").ToArray())).ToArray();
        object dependencies=new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,FragmentProtocol.Audit,FragmentProtocol.Fidelity,FragmentProtocol.Attribution,FragmentProtocol.SourceRoles,anchors,links,units,initial.Mode,Layout="stable-source-windows-v1"};
        var parts=new List<RetellingPart>();var result=initial with{IntegrityPolicy=FragmentProtocol.VerificationPolicy,References=references,Citations=citations};
        string restorationPath=Path.Combine(root,"restored-sources.json");var restored=File.Exists(restorationPath)?ResultStore.Read<string[]>(restorationPath).ToHashSet():new HashSet<string>();
        var allFindings=new List<FragmentFinding>();int taskCount=0;
        var repairedWindows=new HashSet<string>();
        for(int selectionPass=0;selectionPass<=windows.Count;selectionPass++){
            token.ThrowIfCancellationRequested();parts.Clear();allFindings.Clear();
            var protectedAnchors=anchors.Select(a=>a.Evidence.Any(e=>restored.Contains(e.Unit))?a with{Core=true}:a).ToArray();
            FragmentProjection projection;
            using(var route=RetellingAccounting.Route("fragment-selection","Безопасное удаление и бюджет","code",root))using(var timing=RetellingAccounting.Span("graph-projection")){
                projection=FragmentGraph.Select(initial.Mode,book.Text.Length,units,protectedAnchors,token,restored);timing.Success=true;
            }
            ResultStore.Write(Path.Combine(root,"projection.json"),projection);
            var selected=units.Where(u=>projection.Units.Contains(u.Id)).ToArray();var required=anchors.Where(a=>projection.Anchors.Contains(a.Id)).ToArray();
            ResultStore.Text(Path.Combine(variant,"selected-source.txt"),string.Join("\n\n",selected.Select(u=>source[u.Id])));
            // Expose the same familiar selection UI, plus the richer transaction journal.
            ResultStore.Write(Path.Combine(variant,"selection.json"),new SignificancePlan(initial.Mode,projection.Target,selected.Sum(u=>source[u.Id].Length),projection.Anchors,projection.Units,projection.Decisions.Where(d=>d.Accepted).Select(d=>new SelectionDecision(d.Step,d.LostAnchors,0,d.Reason,d.Before,d.After)).ToArray(),[]));
            var tasks=windows.Select(w=>new Window(w,w.Where(u=>projection.Units.Contains(u.Id)).ToArray())).Where(w=>w.Selected.Length>0).ToList();
            var targetsByWindow=AllocateBudgets(budget.Target,tasks.Select(w=>(Source:w.Original.Sum(u=>source[u.Id].Length),Heading:w.Selected.All(u=>u.Heading)?w.Selected.Sum(u=>source[u.Id].Length):0)).ToArray());
            taskCount=tasks.Count;Publish(false);
            try{
                for(int i=0;i<tasks.Count;i++){
                    token.ThrowIfCancellationRequested();var window=tasks[i];var task=window.Selected;string key=window.Key;var ids=task.Select(u=>u.Id).ToHashSet();
                    var local=required.Where(a=>ids.Contains(a.Evidence.MaxBy(e=>byUnit[e.Unit].End)!.Unit)).ToArray();
                    var already=parts.SelectMany(p=>p.Paragraphs).SelectMany(p=>p.Covered).ToHashSet();
                    var relevantState=local.SelectMany(a=>a.Requires).Concat(parts.LastOrDefault()?.Obligations.TakeLast(8)??[]).ToHashSet();
                    var readerState=required.Where(a=>already.Contains(a.Id)&&relevantState.Contains(a.Id)).Select(a=>new{a.Id,a.Text,a.Status,a.Evidence}).ToArray();
                    int taskLength=task.Sum(u=>source[u.Id].Length),target=targetsByWindow[i];
                    var targets=task.ToDictionary(u=>u.Id,u=>u.Heading?source[u.Id].Length:Math.Max(10,(int)Math.Round((double)target*source[u.Id].Length/taskLength)));
                    string previousTail=string.Join("\n\n",parts.LastOrDefault()?.Paragraphs.Select(p=>p.Text)??[]);if(previousTail.Length>2000)previousTail=previousTail[^2000..];
                    int windowStart=i==0?0:tasks[i-1].Original[^1].End,windowEnd=i==tasks.Count-1?book.Text.Length:tasks[i+1].Original[0].Start;
                    var evidenceUnits=units.Where(u=>u.Start>=windowStart&&u.Start<windowEnd).Select(u=>u.Id)
                        .Concat(local.SelectMany(a=>a.Evidence).Select(e=>e.Unit)).Concat(local.SelectMany(a=>a.Requires).SelectMany(id=>anchors.Single(a=>a.Id==id).Evidence).Select(e=>e.Unit)).Distinct().ToArray();
                    var evidenceSource=evidenceUnits.ToDictionary(id=>id,id=>byUnit[id].Start>=windowStart&&byUnit[id].Start<windowEnd?source[id]:string.Join("\n",anchors.SelectMany(a=>a.Evidence).Where(e=>e.Unit==id).Select(e=>e.Quote).Distinct()));
                    var evidenceIndex=new FragmentEvidenceIndex(evidenceSource);
                    var evidenceScopes=evidenceUnits.ToDictionary(id=>id,id=>byUnit[id].Start<windowStart?"preceding-context":byUnit[id].Start>=windowEnd?"following-context":"current");
                    var futureContext=evidenceScopes.Where(x=>x.Value=="following-context").Select(x=>x.Key).ToHashSet();
                    var input=new{source=task.Select(u=>new{u.Id,u.Heading,text=source[u.Id],target=targets[u.Id]}).ToArray(),outputTarget=target,targetWords=Math.Max(10,target/7),
                        required=local,previousTail,readerState,known=already.Order().ToArray(),outsideEvidence=evidenceUnits.Where(id=>!ids.Contains(id)).Select(id=>new{id,text=evidenceSource[id]}).ToArray()};
                    var coverageIndex=evidenceIndex;var coverageScopes=evidenceScopes.ToDictionary(p=>p.Key,p=>p.Value);
                    // Verification needs the scene before the writing window:
                    // a local storyteller/patient is not necessarily the protagonist.
                    // Keep this read-only context out of the writing/cache contract.
                    foreach(var context in units.Where(u=>u.End>windowStart-5500&&u.End<=windowStart)){
                        evidenceSource[context.Id]=source[context.Id];evidenceScopes[context.Id]="preceding-context";
                    }
                    evidenceSource=evidenceSource.OrderBy(p=>byUnit[p.Key].Start).ToDictionary(p=>p.Key,p=>p.Value);
                    evidenceIndex=new FragmentEvidenceIndex(evidenceSource);
                    var deps=new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,FragmentProtocol.Audit,FragmentProtocol.Fidelity,FragmentProtocol.Attribution,FragmentProtocol.SourceRoles,input};string path=Path.Combine(root,"parts",key+".json");
                    PartState state;
                    if(!Artifacts.TryRead<PartState>(path,deps,_=>true,out _)&&Artifacts.TryRead<PartState>(path,new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,Audit=FragmentProtocol.LegacyAudit,FragmentProtocol.Fidelity,FragmentProtocol.Attribution,input},_=>true,out var transportOnly))Artifacts.Write(path,transportOnly,deps);
                    if(!Artifacts.TryRead<PartState>(path,deps,s=>s.VerificationComplete&&!s.Audit.Issues.Any(f=>f.Impact=="material")&&s.Audit.Coverage.All(c=>c.Status=="present"),out state!)){
                        progress?.Report($"Фрагменты: сжатие и проверка {i+1}/{tasks.Count}.");
                        FragmentEdit edit;
                        bool resuming=false;
                        bool verbatim=task.All(u=>u.Heading)||target>=taskLength;
                        if(Artifacts.TryRead<PartState>(path,deps,_=>true,out var unfinished)){
                            edit=unfinished.Edit;resuming=true;ValidateEdit(edit,task,source);
                        }
                        else if(Artifacts.TryRead<FragmentEdit>(path+".draft",new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,input},_=>true,out var draft)){
                            edit=draft;resuming=true;ValidateEdit(edit,task,source);
                        }
                        else if(Artifacts.TryRead<PartState>(path,new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,FragmentProtocol.Audit,FragmentProtocol.Fidelity,FragmentProtocol.Attribution,SourceRoles=FragmentProtocol.PreviousSourceRoles,input},_=>true,out var priorSourceRoles)){
                            edit=priorSourceRoles.Edit;resuming=true;ValidateEdit(edit,task,source);
                        }
                        else if(Artifacts.TryRead<PartState>(path,new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,FragmentProtocol.Audit,FragmentProtocol.Fidelity,Attribution=FragmentProtocol.PreviousAttribution,input},_=>true,out var priorRoles)){
                            edit=priorRoles.Edit;resuming=true;ValidateEdit(edit,task,source);
                        }
                        else if(Artifacts.TryRead<PartState>(path,new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,Audit=FragmentProtocol.LegacyAudit,Fidelity=FragmentProtocol.LegacyFidelity,input},_=>true,out var priorReview)){
                            edit=priorReview.Edit;resuming=true;ValidateEdit(edit,task,source);
                        }
                        else if(verbatim)edit=new(task.Select(u=>new FragmentReplacement(u.Id,source[u.Id].Trim())).ToArray());
                        else{
                            string raw=await FragmentRequests.Read(session,"fragment-edit-"+key,FragmentProtocol.Edit,input,r=>ValidateEdit(RetellingProtocol.Parse<FragmentEdit>(r),task,source));
                            edit=RetellingProtocol.Parse<FragmentEdit>(raw);
                        }
                        int requestedWords=Math.Max(5,target/7);
                        for(int volumeAttempt=0;!resuming&&!verbatim&&volumeAttempt<2&&(Length(edit)>target*1.08||Length(edit)<target*.88);volumeAttempt++){
                            int actualWords=edit.Replacements.Sum(r=>r.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length);
                            requestedWords=Math.Max(5,(int)Math.Round(requestedWords*(double)target/Math.Max(1,Length(edit))));
                            var compact=new{original=input,previous=edit,outputTarget=target,targetWords=requestedWords,volumeCorrection=new{actualCharacters=Length(edit),actualWords,targetCharacters=target,instruction="The application measured the draft and adjusted the word budget for observed overshoot/undershoot. Plan using the TOP-LEVEL targetWords. Compress the whole current passage by merging adjacent source groups and condensing secondary elaboration. Keep required MAIN meanings, actors, explanations, modality and voice. Source IDs remain exactly once in order. No sentence cutting or padding."}};
                            string raw=await FragmentRequests.Read(session,"fragment-edit-volume-"+key+"-"+volumeAttempt,FragmentProtocol.Edit,compact,r=>ValidateEdit(RetellingProtocol.Parse<FragmentEdit>(r),task,source));
                            var candidate=RetellingProtocol.Parse<FragmentEdit>(raw);if(Math.Abs(Length(candidate)-target)<Math.Abs(Length(edit)-target))edit=candidate;
                        }
                        FragmentSourceRoles sourceRoles=new([]);
                        if(!task.All(u=>u.Heading)){
                            var batches=evidenceIndex.Quotes.Where(q=>evidenceScopes[q.Unit]=="current").Chunk(12).ToArray();
                            var bindings=await ParallelWork.Map(batches,session.Parallelism,b=>ReadSourceRoles(b),token);
                            sourceRoles=new(bindings.SelectMany(b=>b).ToArray());
                            async Task<FragmentRoleBinding[]> ReadSourceRoles(FragmentEvidenceIndex.Quote[] batch,int? contextMargin=null){
                                try{
                                    var context=contextMargin.HasValue?evidenceIndex.Context(batch.Select(q=>q.Id),contextMargin.Value):evidenceIndex;
                                    string roleRaw=await FragmentRequests.Read(session,"fragment-fidelity-source-roles-"+key+"-"+batch[0].Id+(contextMargin.HasValue?"-context-"+contextMargin:""),FragmentProtocol.SourceRoles,new{original=context.ForModel(evidenceScopes),targets=batch.Select(q=>q.Id).ToArray()},r=>{
                                        var resolved=context.ResolveBindings(r);
                                        if(resolved.Bindings.Any(b=>!batch.Any(q=>q.Unit==b.Unit&&q.Text==b.Quote))||resolved.Bindings.Select(b=>(b.Unit,b.Quote)).Distinct().Count()!=resolved.Bindings.Length)throw new InvalidDataException("Source role bindings must use unique requested target q IDs only.");
                                    });
                                    return evidenceIndex.ResolveBindings(roleRaw).Bindings;
                                }catch(StoryBudgetException)when(contextMargin!=0){
                                    return await ReadSourceRoles(batch,contextMargin.HasValue?contextMargin.Value/2:2000);
                                }catch(Exception e)when((SignificanceSession.Splittable(e)||e is InvalidDataException)&&batch.Length>1){
                                    int half=batch.Length/2;return (await ReadSourceRoles(batch[..half],contextMargin)).Concat(await ReadSourceRoles(batch[half..],contextMargin)).ToArray();
                                }catch(InvalidDataException)when(contextMargin!=0){
                                    // A singleton can still confuse addresses in a long scene.
                                    // Narrow only its surrounding context, keeping its complete
                                    // speech paragraph and original addresses. Never accept or
                                    // silently remap a mismatched source citation.
                                    return await ReadSourceRoles(batch,contextMargin.HasValue?contextMargin.Value/2:2000);
                                }
                            }
                        }
                        FragmentAudit audit=new([],[]);
                        // Several independent findings may emerge in a dense
                        // passage. Permit bounded progress, not blind retries.
                        int reviewLimit=Math.Clamp(task.Count(u=>!u.Heading)+2,6,12);
                        var seenEdits=new HashSet<string>{SignificanceSession.Hash(edit)};
                        var findingVisits=new Dictionary<string,int>();
                        for(int round=0;round<reviewLimit;round++){
                            if(task.All(u=>u.Heading)&&local.Length==0)break;
                            var editedIndex=new FragmentEvidenceIndex(edit.Replacements.ToDictionary(r=>r.Id,r=>r.Text),"t");
                            var auditInput=new{mode=initial.Mode,outputTarget=target,original=coverageIndex.ForModel(coverageScopes),required=local,edited=edit.Replacements,editedEvidence=editedIndex.ForModel(),editableUnits=task.Select(u=>u.Id).ToArray(),previousTail,readerState};
                            void CheckFinding(FragmentAudit a)=>ValidateAudit(a,[],edit,ids,evidenceSource,futureContext);
                            using var coverageSlots=new SemaphoreSlim(session.Parallelism);
                            audit=await ReadCoverage(local,"fragment-audit-"+key+"-"+round);
                            ValidateAudit(audit,local,edit,ids,evidenceSource,futureContext);
                            var disputed=local.Where(a=>audit.Coverage.Any(c=>c.Id==a.Id&&c.Status!="present")).ToArray();
                            if(disputed.Length>0){
                                // A coverage miss is a fallible judgment too. Require a new
                                // source-grounded check and actual edited evidence, never
                                // infer coverage from an unchanged editor response.
                                var checkedCoverage=await ReadCoverage(disputed,"fragment-audit-reconsider-"+key+"-"+round,reconsider:true);
                                var decisions=checkedCoverage.Coverage.ToDictionary(c=>c.Id);
                                audit=audit with{Coverage=audit.Coverage.Select(c=>decisions.GetValueOrDefault(c.Id,c)).ToArray(),Issues=audit.Issues.Concat(checkedCoverage.Issues).ToArray()};
                                ValidateAudit(audit,local,edit,ids,evidenceSource,futureContext);
                            }
                            async Task<FragmentAudit> ReadCoverage(FragmentAnchor[] required,string stage,int? contextMargin=null,bool reconsider=false){
                                var sourceIds=required.SelectMany(a=>a.Evidence).Select(e=>e.Unit).ToHashSet();
                                var context=contextMargin.HasValue?coverageIndex.Context(coverageIndex.Quotes.Where(q=>sourceIds.Contains(q.Unit)).Select(q=>q.Id),contextMargin.Value):coverageIndex;
                                FragmentAudit Resolve(string raw)=>editedIndex.ResolveCoverage(context.Resolve(raw));
                                try{
                                    await coverageSlots.WaitAsync(token);
                                    string prompt=FragmentProtocol.Audit+(reconsider?"\nDISPUTED COVERAGE REVIEW: these anchors were reported missing or contradicted by a fallible broad reviewer. Independently re-read the COMPLETE edited passage and original. A composite meaning can be expressed across adjacent lines, dialogue and stage directions; it need not be stated in one explanatory sentence. If its main meaning is present, cite an existing representative t ID and verify the surrounding text as well. If absent or contradicted, retain that verdict; never invent coverage or demand an explanatory paraphrase of meaning already enacted in dialogue. All other fidelity checks remain mandatory.":"");
                                    try{return await FragmentRequests.ReadAudit(session,stage,prompt,auditInput with{required=required,original=context.ForModel(coverageScopes)},Resolve,a=>ValidateAudit(a,required,edit,ids,evidenceSource,futureContext),CheckFinding);}
                                    finally{coverageSlots.Release();}
                                }
                                catch(Exception e)when(SignificanceSession.Splittable(e)&&required.Length>1){
                                    int half=required.Length/2;
                                    var both=await Task.WhenAll(ReadCoverage(required[..half],stage+"a",contextMargin,reconsider),ReadCoverage(required[half..],stage+"b",contextMargin,reconsider));var left=both[0];var right=both[1];
                                    return new(left.Coverage.Concat(right.Coverage).ToArray(),left.Issues.Concat(right.Issues).DistinctBy(f=>SignificanceSession.Hash(f)).ToArray());
                                }catch(StoryBudgetException)when(required.Length>0&&contextMargin!=0){
                                    int next=contextMargin.HasValue?contextMargin.Value/2:2000;return await ReadCoverage(required,stage+"-context-"+next,next,reconsider);
                                }
                            }
                            if(audit.Coverage.All(c=>c.Status=="present")){
                                var fidelity=await ReadFidelity(edit.Replacements,"fragment-fidelity-"+key+"-"+round);
                                audit=audit with{Issues=audit.Issues.Concat(fidelity.Issues).ToArray()};
                                async Task<FragmentAudit> ReadFidelity(FragmentReplacement[] groups,string stage,int? contextMargin=null){
                                    var groupIds=groups.SelectMany(SourceIds).ToHashSet();
                                    var context=contextMargin.HasValue?coverageIndex.Context(coverageIndex.Quotes.Where(q=>groupIds.Contains(q.Unit)).Select(q=>q.Id),contextMargin.Value):coverageIndex;
                                    var fidelityInput=new{mode=initial.Mode,outputTarget=target,original=context.ForModel(coverageScopes),edited=groups,editableUnits=groupIds,previousTail,readerState};
                                    void Check(FragmentAudit a)=>ValidateAudit(a,[],new(groups),groupIds,evidenceSource,futureContext);
                                    try{return await FragmentRequests.ReadAudit(session,stage,FragmentProtocol.Fidelity,fidelityInput,context.ResolveFidelity,Check,Check);}
                                    catch(Exception e)when(SignificanceSession.Splittable(e)&&groups.Length>1){
                                        int half=groups.Length/2;var a=await ReadFidelity(groups[..half],stage+"a",contextMargin);var b=await ReadFidelity(groups[half..],stage+"b",contextMargin);
                                        return new([],a.Issues.Concat(b.Issues).DistinctBy(f=>SignificanceSession.Hash(f)).ToArray());
                                    }catch(StoryBudgetException)when(contextMargin!=0){int next=contextMargin.HasValue?contextMargin.Value/2:2000;return await ReadFidelity(groups,stage+"-context-"+next,next);}
                                }
                            }
                            if(audit.Coverage.All(c=>c.Status=="present")){
                                var roleAudits=await ParallelWork.Map(edit.Replacements.Where(r=>!byUnit[r.Id].Heading).ToArray(),session.Parallelism,async group=>{
                                    var groupIds=SourceIds(group).ToHashSet();
                                    var roleText=new FragmentEvidenceIndex(new Dictionary<string,string>{{group.Id,group.Text}},"t");
                                    var focusInput=new{mode=initial.Mode,original=evidenceIndex.ForModel(evidenceScopes),sourceRoles=evidenceIndex.AddressBindings(sourceRoles.Bindings.Where(b=>groupIds.Contains(b.Unit))),edited=new[]{group},editedEvidence=roleText.ForModel(),editableUnits=groupIds};
                                    var roleDeps=new{FragmentProtocol.Attribution,focusInput};
                                    string rolePath=Path.Combine(root,"role-audits",SignificanceSession.Hash(roleDeps)+".json");
                                    if(Artifacts.TryRead<FragmentAudit>(rolePath,roleDeps,_=>true,out var acceptedRole))return acceptedRole;
                                    var claims=await ReadClaims(roleText,"fragment-fidelity-attribution-"+key+"-"+group.Id+"-"+round);
                                    var roleAudit=evidenceIndex.ResolveRoles(SignificanceSession.Serialize(new FragmentRoleResult(claims)),roleText);Artifacts.Write(rolePath,roleAudit,roleDeps);return roleAudit;
                                    async Task<FragmentRoleClaim[]> ReadClaims(FragmentEvidenceIndex batch,string stage,int? contextMargin=null){
                                        var keep=focusInput.sourceRoles.Bindings.SelectMany(b=>b.Evidence.Select(e=>e.Quote).Append(b.Quote)).Concat(evidenceIndex.Quotes.Where(q=>groupIds.Contains(q.Unit)).Select(q=>q.Id));
                                        var roleContext=contextMargin.HasValue?evidenceIndex.Context(keep,contextMargin.Value):evidenceIndex;
                                        var request=new{focusInput.mode,original=roleContext.ForModel(evidenceScopes),focusInput.sourceRoles,focusInput.edited,editedEvidence=batch.ForModel(),focusInput.editableUnits};
                                        void Check(string raw)=>ValidateAudit(roleContext.ResolveRoles(raw,batch),[],new([group]),groupIds,evidenceSource,futureContext);
                                        try{
                                            string raw=await session.Request(stage,FragmentProtocol.Attribution,request);
                                            var rows=RetellingProtocol.Parse<FragmentRoleResult>(raw).Claims??[];
                                            var valid=new Dictionary<string,FragmentRoleClaim>();
                                            foreach(var quote in batch.Quotes){
                                                var matches=rows.Where(c=>c.Edited==quote.Id).ToArray();if(matches.Length!=1)continue;
                                                try{roleContext.ResolveRoles(SignificanceSession.Serialize(new FragmentRoleResult(matches)),batch.Subset([quote.Id]));valid[quote.Id]=matches[0];}catch(InvalidDataException){}
                                            }
                                            if(valid.Count==batch.Quotes.Length)return batch.Quotes.Select(q=>valid[q.Id]).ToArray();
                                            if(valid.Count>0){
                                                var missing=batch.Subset(batch.Quotes.Where(q=>!valid.ContainsKey(q.Id)).Select(q=>q.Id));
                                                foreach(var claim in await ReadClaims(missing,stage+"-missing-"+SignificanceSession.Hash(missing.Quotes.Select(q=>q.Id).ToArray())[..12],contextMargin))valid[claim.Edited]=claim;
                                                return batch.Quotes.Select(q=>valid[q.Id]).ToArray();
                                            }
                                            string repaired=await FragmentRequests.Read(session,stage,FragmentProtocol.Attribution,request,Check);
                                            return RetellingProtocol.Parse<FragmentRoleResult>(repaired).Claims;
                                        }catch(StoryBudgetException)when(contextMargin!=0){
                                            int next=contextMargin.HasValue?contextMargin.Value/2:2000;
                                            return await ReadClaims(batch,stage+"-context-"+next,next);
                                        }catch(Exception e)when((SignificanceSession.Splittable(e)||e is InvalidDataException)&&batch.Quotes.Length>1){
                                            int half=batch.Quotes.Length/2;
                                            return (await ReadClaims(batch.Subset(batch.Quotes.Take(half).Select(q=>q.Id)),stage+"a",contextMargin)).Concat(await ReadClaims(batch.Subset(batch.Quotes.Skip(half).Select(q=>q.Id)),stage+"b",contextMargin)).ToArray();
                                        }
                                    }
                                },token);
                                audit=audit with{Issues=audit.Issues.Concat(roleAudits.SelectMany(a=>a.Issues)).ToArray()};
                            }
                            if(audit.Issues.Any(f=>f.Impact=="material")){
                                var decision=await Decide(audit.Issues.Where(f=>f.Impact=="material").ToArray(),"fragment-fidelity-adjudicate-"+key+"-"+round);
                                audit=audit with{Issues=audit.Issues.Where(f=>f.Impact!="material").Concat(decision.Issues).ToArray()};
                                async Task<FragmentAudit> Decide(FragmentFinding[] findings,string stage,int? contextMargin=null){
                                    var affected=findings.SelectMany(f=>f.Units).ToHashSet();
                                    var groups=edit.Replacements.Where(r=>SourceIds(r).Any(affected.Contains)).ToArray();
                                    var groupSources=groups.SelectMany(SourceIds).ToHashSet();
                                    var relevantRoles=contextMargin.HasValue?RolesForFindings(sourceRoles,findings):sourceRoles;
                                    var roles=evidenceIndex.AddressBindings(relevantRoles.Bindings.Where(b=>groupSources.Contains(b.Unit)));
                                    var addressed=evidenceIndex.Address(findings);
                                    var keep=addressed.SelectMany(f=>f.Evidence).Select(e=>e.Quote).Concat(roles.Bindings.SelectMany(b=>b.Evidence.Select(e=>e.Quote).Append(b.Quote))).Concat(evidenceIndex.Quotes.Where(q=>groupSources.Contains(q.Unit)).Select(q=>q.Id));
                                    var context=contextMargin.HasValue?evidenceIndex.ContextAround(keep,contextMargin.Value):evidenceIndex;
                                    var proposal=new{original=context.ForModel(evidenceScopes),sourceRoles=roles,edited=contextMargin.HasValue?groups:edit.Replacements,auditInput.editableUnits,previousTail,readerState,mode=initial.Mode,findings=addressed};
                                    try{return await FragmentRequests.ReadAudit(session,stage,FragmentProtocol.Adjudicate,proposal,context.ResolveFidelity,CheckFinding,CheckFinding);}
                                    catch(StoryBudgetException)when(findings.Length>1){
                                        int half=findings.Length/2;var a=await Decide(findings[..half],stage+"a",contextMargin);var b=await Decide(findings[half..],stage+"b",contextMargin);
                                        return new([],a.Issues.Concat(b.Issues).DistinctBy(f=>SignificanceSession.Hash(f)).ToArray());
                                    }catch(StoryBudgetException)when(contextMargin!=0){
                                        int next=contextMargin.HasValue?contextMargin.Value/2:2000;return await Decide(findings,stage+"-context-"+next,next);
                                    }
                                }
                            }
                            ResultStore.Write(Path.Combine(root,"audits",key+"-"+SignificanceSession.Hash(edit)[..16]+".json"),new{Input=auditInput,Audit=audit,Round=round});
                            var missing=audit.Coverage.Where(c=>c.Status!="present").Select(c=>c.Id).ToArray();
                            var findings=audit.Issues.Where(f=>f.Impact=="material").Concat(missing.Where(id=>!audit.Issues.Any(f=>f.Impact=="material"&&f.Message.Contains(id))).Select(id=>MissingFinding(local.Single(a=>a.Id==id),edit))).ToArray();
                            if(findings.Length==0)break;
                            var missingSource=findings.Where(f=>f.Kind=="omission"||f.Kind=="seam").SelectMany(f=>f.Evidence).Select(e=>e.Unit).Where(id=>!projection.Units.Contains(id)).Distinct().ToArray();
                            if(missingSource.Length>0){ResultStore.Write(Path.Combine(root,"restoration-reasons",SignificanceSession.Hash(findings)+".json"),findings);throw new RestoreSources(missingSource.Concat(evidenceUnits.Where(id=>byUnit[id].Start>=windowStart&&byUnit[id].Start<windowEnd)).Distinct().ToArray(),key);}
                            bool recurring=RepeatedFindings(findings,findingVisits);
                            if(round==reviewLimit-1||recurring){audit=audit with{Issues=findings};break;}
                            var changeIds=findings.SelectMany(f=>f.Units).ToHashSet();
                            var patch=await ReadPatch(edit.Replacements.Where(r=>SourceIds(r).Any(changeIds.Contains)).ToArray(),"fragment-edit-repair-"+key+"-"+round);
                            var patched=ApplyPatch(patch,edit,changeIds,task,source);
                            async Task<FragmentEdit> ReadPatch(FragmentReplacement[] groups,string stage,bool localized=false){
                                var groupIds=groups.SelectMany(SourceIds).ToHashSet();
                                var concerns=findings.Where(f=>f.Units.Any(groupIds.Contains)).ToArray();
                                var allowedGroups=groups.Select(r=>new{r.Id,sources=SourceIds(r)}).ToArray();
                                object correction=new{original=input,previous=edit,correction=concerns,outputTarget=target,allowedGroups};
                                if(localized){
                                    var relevant=concerns.SelectMany(f=>f.Evidence).Select(e=>e.Unit).Concat(groupIds).ToHashSet();
                                    var focused=input with{source=input.source.Where(u=>groupIds.Contains(u.Id)).ToArray(),required=local.Where(a=>a.Evidence.Any(e=>relevant.Contains(e.Unit))).ToArray()};
                                    correction=new{original=focused,previous=new FragmentEdit(groups),correction=concerns,outputTarget=groups.Sum(r=>r.Text.Length),allowedGroups,protectedContext=edit.Replacements.Where(r=>!groups.Any(g=>g.Id==r.Id)).Select(r=>new{r.Id,r.Text}).ToArray()};
                                }
                                try{
                                    string repaired=await FragmentRequests.Read(session,stage,FragmentProtocol.Patch,correction,r=>ApplyPatch(RetellingProtocol.Parse<FragmentEdit>(r),edit,groupIds,task,source));
                                    return RetellingProtocol.Parse<FragmentEdit>(repaired);
                                }catch(Exception e)when(SignificanceSession.Splittable(e)&&groups.Length>1){
                                    int half=groups.Length/2;var a=await ReadPatch(groups[..half],stage+"a",localized);var b=await ReadPatch(groups[half..],stage+"b",localized);
                                    return new(a.Replacements.Concat(b.Replacements).ToArray());
                                }catch(StoryBudgetException)when(!localized){return await ReadPatch(groups,stage+"-local",true);}
                            }
                            if(!seenEdits.Add(SignificanceSession.Hash(patched))){audit=audit with{Issues=findings};break;}
                            edit=patched;
                        }
                        state=new(edit,audit){VerificationComplete=audit.Coverage.All(c=>c.Status=="present")&&!audit.Issues.Any(f=>f.Impact=="material")};Artifacts.Write(path,state,deps);
                        Artifacts.Write(path+".draft",edit,new{FragmentProtocol.Policy,FragmentProtocol.Edit,FragmentProtocol.Patch,input});
                    }
                    var covered=state.Audit.Coverage.Where(c=>c.Status=="present").Select(c=>c.Id).ToArray();
                    var paragraphs=state.Edit.Replacements.SelectMany(r=>r.Text.ReplaceLineEndings("\n").Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(text=>new RetellingParagraph(text,SourceIds(r)){Heading=byUnit[r.Id].Heading,Covered=[],IntegrityChecked=!state.Audit.Issues.Any(f=>f.Impact=="material")})).ToArray();
                    // Coverage is a judgment on the complete task, not an invented
                    // one-to-one mapping from an anchor to a particular paragraph.
                    if(paragraphs.Length>0)paragraphs[0]=paragraphs[0] with{Covered=covered};
                    var issues=state.Audit.Issues.Where(f=>f.Impact=="material").Select(f=>new RetellingIssue(0,"error",f.Message)).ToArray();allFindings.AddRange(state.Audit.Issues.Where(f=>f.Impact=="material"));
                    var part=new RetellingPart(key,"",target,paragraphs,issues,true){IntegrityVerified=issues.Length==0,
                        PredecessorHash=RetellingContinuity.Hash(parts.LastOrDefault()),Obligations=local.Select(a=>a.Id).ToArray(),CriticalObligations=local.Select(a=>a.Id).ToArray(),ReviewPolicy=FragmentProtocol.Policy,CorrectionPolicy=FragmentProtocol.Policy,VolumePolicy=FragmentProtocol.Policy,VolumeSelectionExpanded=true};
                    parts.Add(part);Publish(false);measured?.Report(new("Фрагменты: сжатие и двусторонняя проверка",parts.Count,tasks.Count,WorkflowPhase.Writing){Step="fragment-edit"});
                    ResultStore.Write(Path.Combine(root,"reader-state",key+".json"),new{Known=parts.SelectMany(p=>p.Paragraphs).SelectMany(p=>p.Covered).Distinct(),Open=required.Where(a=>!already.Contains(a.Id)&&a.Requires.Any(already.Contains)).Select(a=>a.Id)});
                    if(issues.Length>0)break;
                }
                break;
            }catch(RestoreSources repair){
                int before=restored.Count;restored.UnionWith(repair.Units);ResultStore.Write(restorationPath,restored.ToArray());
                progress?.Report("Проверка вернула пропущенную опору в отбор; пересчитываю только зависимую редактуру.");
                if(restored.Count==before||!repairedWindows.Add(repair.Window))throw new InvalidDataException("Исходный участок уже восстановлен целиком, но остаётся нерешённое замечание. Диагностика и ответы сохранены.");
            }
        }
        token.ThrowIfCancellationRequested();
        var allCovered=parts.SelectMany(p=>p.Paragraphs).SelectMany(p=>p.Covered).ToHashSet();
        var missingRequired=parts.SelectMany(p=>p.Obligations).Where(id=>!allCovered.Contains(id)).Distinct().ToArray();
        var finalFindings=allFindings.Select(f=>new IntegrityFinding("error",[],f.Message,[])).ToList();
        // Use the same public volume contract as the other retelling method.
        bool volume=parts.Count!=taskCount||RetellingProtocol.InRange(initial.Mode,result.Actual,initial.Target);
        if(!volume)finalFindings.Add(new("error",[],$"Объём {result.Actual:N0}, цель {initial.Target:N0}, допуск ±15% от цели. Требуется содержательная коррекция объёма.",[]));
        result=result with{Integrity=new(true,parts.Count==taskCount&&finalFindings.Count==0&&missingRequired.Length==0,parts.Sum(p=>p.Paragraphs.Length),parts.Sum(p=>p.Paragraphs.Length),missingRequired,[],finalFindings.ToArray())};
        Publish(result.Integrity.Passed);Artifacts.Record(resultPath,dependencies);
        if(!volume&&parts.Count==taskCount&&allFindings.Count==0&&missingRequired.Length==0&&parts.All(p=>p.IntegrityVerified)&&budget.Attempts<2&&budget.ResultHash!=ResultStore.Hash(result.Text)){
            progress?.Report("Проверки смысла пройдены; автоматически уточняю бюджет объёма и перепроверяю изменённые участки.");
            return await Run(book,logical,old,citations,folder,session,initial,progress,updated,token,measured);
        }
        return result;

        void Publish(bool complete){result=result with{Parts=parts.ToArray(),Total=taskCount,Completed=parts.Count,Complete=complete};ResultStore.Write(resultPath,result);ResultStore.Text(Path.Combine(variant,"retelling.txt"),result.Text);updated?.Invoke(result);}
    }
    internal static RetellingResult? RevalidateVolume(RetellingResult previous,RetellingResult initial){
        if(!SameResultContext(previous,initial))return null;
        if(previous.Total<=0||previous.Completed!=previous.Total||previous.Parts.Length!=previous.Total||previous.Parts.Any(p=>!p.IntegrityVerified))return null;
        if(previous.Integrity is not {Complete:true,Passed:false} check||check.Missing.Length!=0||check.Issues.Length!=1||!check.Issues[0].Message.StartsWith("Объём ")||!RetellingProtocol.InRange(initial.Mode,previous.Actual,initial.Target))return null;
        // Only the volume rule changed; all semantic checks already passed.
        // Reuse the exact verified text, never rerun the writer to clear a
        // stricter historical volume-only finding.
        return previous with{Complete=true,Integrity=check with{Passed=true,Issues=[]}};
    }
    static bool SameResultContext(RetellingResult previous,RetellingResult initial)=>previous.Version==initial.Version&&previous.BookId==initial.BookId&&previous.Fingerprint==initial.Fingerprint&&previous.Mode==initial.Mode&&previous.Target==initial.Target&&previous.SourceLength==initial.SourceLength&&previous.IntegrityPolicy==FragmentProtocol.VerificationPolicy;
    internal static int[] AllocateBudgets(int target,(int Source,int Heading)[] windows){
        int headings=windows.Sum(w=>w.Heading),narrative=windows.Where(w=>w.Heading==0).Sum(w=>w.Source);
        int available=Math.Max(1,target-headings);
        // The calibrated writer budget is a proportional input target, not a
        // remaining-output balance. Subtracting already expanded audited text
        // from it starves later scenes and creates destructive rewrite cycles.
        return windows.Select(w=>w.Heading>0?w.Heading:Math.Max(40,(int)Math.Round((double)available*w.Source/Math.Max(1,narrative)))).ToArray();
    }
    internal static FragmentSourceRoles RolesForFindings(FragmentSourceRoles roles,IEnumerable<FragmentFinding> findings){
        var evidence=findings.SelectMany(f=>f.Evidence).ToHashSet();var units=evidence.Select(e=>e.Unit).ToHashSet();
        // Adjudicating one finding does not require every unrelated role in a
        // merged writing group. Keep roles at its cited sources AND bindings
        // supported by the same evidence, including ambiguity and all proofs.
        return new(roles.Bindings.Where(b=>units.Contains(b.Unit)||b.Evidence.Any(evidence.Contains)).ToArray());
    }
    internal static bool RepeatedFindings(IEnumerable<FragmentFinding> findings,Dictionary<string,int> visits){
        bool recurring=false;var thisRound=new HashSet<string>();
        foreach(var finding in findings){
            string identity=SignificanceSession.Hash(new{finding.Kind,Units=finding.Units.Distinct().Order().ToArray(),Evidence=finding.Evidence.Distinct().OrderBy(e=>e.Unit).ThenBy(e=>e.Quote).ToArray()});
            // Independent reviewers may repeat the same evidence in one pass.
            // That is one observation, not several failed editing attempts.
            if(!thisRound.Add(identity))continue;
            int count=visits.GetValueOrDefault(identity)+1;visits[identity]=count;if(count>2)recurring=true;
        }
        return recurring;
    }
    internal static FragmentFinding MissingFinding(FragmentAnchor anchor,FragmentEdit edit){
        var evidence=anchor.Evidence.Select(e=>e.Unit).ToHashSet();
        var affected=edit.Replacements.Where(r=>SourceIds(r).Any(evidence.Contains)).Select(r=>r.Id).ToArray();
        // An omitted source needs restoration before editing. Its placeholder
        // insertion address must not grant permission to rewrite the whole window.
        if(affected.Length==0)affected=edit.Replacements.Take(1).Select(r=>r.Id).ToArray();
        return new(affected,"omission","Сохранить обязательный смысл "+anchor.Id+": "+anchor.Text,anchor.Evidence);
    }
    internal static void ValidateEdit(FragmentEdit edit,FragmentUnit[] units,IReadOnlyDictionary<string,string> source){
        if(!edit.Replacements.SelectMany(SourceIds).SequenceEqual(units.Select(u=>u.Id))||edit.Replacements.Any(r=>string.IsNullOrWhiteSpace(r.Text)||r.Id!=SourceIds(r)[0]))throw new InvalidDataException("Редактура изменила состав/порядок выбранных исходных фрагментов.");
        foreach(var u in units.Where(u=>u.Heading)){var r=edit.Replacements.Single(r=>SourceIds(r).Contains(u.Id));if(SourceIds(r).Length!=1||r.Text!=source[u.Id].Trim())throw new InvalidDataException("Редактура изменила или объединила исходный заголовок.");}
    }
    static string[] SourceIds(FragmentReplacement r)=>r.Sources.Length>0?r.Sources:[r.Id];
    static int Length(FragmentEdit edit)=>string.Join("\n\n",edit.Replacements.Select(r=>r.Text)).Length;
    internal static void ValidatePatch(FragmentEdit edit,FragmentEdit previous,HashSet<string> allowed,FragmentUnit[] units,IReadOnlyDictionary<string,string> source){
        ValidateEdit(edit,units,source);
        if(!edit.Replacements.Select(r=>r.Id).SequenceEqual(previous.Replacements.Select(r=>r.Id))||edit.Replacements.Any(r=>!SourceIds(r).SequenceEqual(SourceIds(previous.Replacements.Single(p=>p.Id==r.Id)))||!SourceIds(r).Any(allowed.Contains)&&r.Text!=previous.Replacements.Single(p=>p.Id==r.Id).Text))throw new InvalidDataException("Локальная правка изменила защищённый соседний фрагмент или состав групп.");
    }
    internal static FragmentEdit ApplyPatch(FragmentEdit patch,FragmentEdit previous,HashSet<string> allowed,FragmentUnit[] units,IReadOnlyDictionary<string,string> source){
        var affected=previous.Replacements.Where(r=>SourceIds(r).Any(allowed.Contains)).ToArray();
        if(!patch.Replacements.Select(r=>r.Id).SequenceEqual(affected.Select(r=>r.Id)))throw new InvalidDataException("Локальная правка должна содержать только разрешённые группы, каждую ровно один раз в исходном порядке.");
        var changes=patch.Replacements.ToDictionary(r=>r.Id);
        var merged=new FragmentEdit(previous.Replacements.Select(r=>changes.GetValueOrDefault(r.Id,r)).ToArray());
        ValidatePatch(merged,previous,allowed,units,source);return merged;
    }
    internal static void ValidateAudit(FragmentAudit audit,FragmentAnchor[] anchors,FragmentEdit edit,HashSet<string> ids,IReadOnlyDictionary<string,string> sources,HashSet<string>? futureContext=null){
        if(audit.Coverage.Length!=anchors.Length||audit.Coverage.Select(c=>c.Id).Distinct().Count()!=anchors.Length||audit.Coverage.Any(c=>!anchors.Any(a=>a.Id==c.Id)||c.Status is not ("present" or "missing" or "contradicted")))throw new InvalidDataException("Проверка не дала однозначного решения по всем опорам.");
        string text=string.Join("\n\n",edit.Replacements.Select(r=>r.Text));
        foreach(var c in audit.Coverage.Where(c=>c.Status=="present"))if(!FragmentGraph.Quoted(text,c.Quote))throw new InvalidDataException($"Проверка опоры {c.Id} ссылается на отсутствующую в текущем пересказе цитату: «{c.Quote[..Math.Min(180,c.Quote.Length)]}». Нужна точная непрерывная цитата из edited, а не оригинала или описания опоры.");
        foreach(var issue in audit.Issues){
            if(issue.Units.Length==0||issue.Units.Any(id=>!ids.Contains(id)))throw new InvalidDataException("issues.units must identify the EDITED group to correct, not an omitted source evidence address. Received: "+string.Join(",",issue.Units)+". Allowed editableUnits: "+string.Join(",",ids.Order())+". For an omission identify its insertion location in edited; original omitted unit IDs belong only in evidence.");
            if(issue.Kind is not ("fidelity" or "omission" or "seam" or "style")||issue.Impact is not ("material" or "optional")||string.IsNullOrWhiteSpace(issue.Message))throw new InvalidDataException("Проверка: допустимы kind=fidelity/omission/seam/style, impact=material/optional и непустое описание.");FragmentGraph.Evidence(issue.Evidence,sources);
            if(issue.Impact=="material"&&issue.Kind is "omission" or "seam"&&futureContext!=null&&issue.Evidence.All(e=>futureContext.Contains(e.Unit)))throw new InvalidDataException("Это свидетельства following-context: продолжение обрабатывается в следующем окне. Не требуйте излагать будущие события в текущем фрагменте и не называйте их отсутствие пропуском.");
        }
    }
}
