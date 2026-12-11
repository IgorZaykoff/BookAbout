// Сверяет литературный пересказ с распределёнными по оригиналу свидетельствами. Допустимая
// перефразировка проверяется отдельно от изменения смысла.

using System.Text.Json;
using BookForm;

static class LiteraryChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert,BookDocument book,TextChunk[] chunks,KinshipGraph people,EventGraph events){
        await test("literary_original_evidence_is_exact_and_distributed",()=>{
            string text=string.Concat(Enumerable.Range(0,1000).Select(i=>$"В сцене {i} слышна короткая реплика. Пауза меняет её звучание.\n"));
            var structure=BookStructure.FromText(text);var b=new BookDocument("samples.txt","Пример","Автор",text,"",structure.Paragraphs,structure.Boundaries);
            var evidence=LiteraryAbout.Evidence(b);
            assert(evidence.Length>=12&&evidence[^1].Start>text.Length*.85&&evidence.All(e=>e.Text==text[e.Start..e.End]),"Evidence is not distributed exact original prose");
            var plan=Plan(evidence);LiteraryAbout.Validate(plan,evidence);
            var unsupported=plan.Observations[0] with{Evidence=[new(evidence[0].Id,"Придуманная цитата, которой нет.")]};
            var filtered=LiteraryAbout.Ground(plan with{Observations=[..plan.Observations,unsupported]},evidence);
            assert(filtered.Observations.SequenceEqual(plan.Observations),"Unsupported criticism kept or supported criticism rewritten");

            try{LiteraryAbout.Validate(plan with{Observations=[..plan.Observations.Select(o=>o with{Evidence=[new(evidence[0].Id,"Придуманная цитата, которой нет.")]})]},evidence);throw new Exception("Fabricated evidence accepted");}catch(InvalidDataException){}
            return Task.CompletedTask;
        });
        await test("semantic_paraphrase_is_not_blocked_by_case_punctuation_or_source_wording",()=>{
            assert(RetellingVariantGate.Supports("В букваль\u00adном смысле неопределенный.","В буквальном смысле неопределенный."),"Discretionary hyphen split an original word");
            assert(RetellingVariantGate.Supports("В буквальном смысле неопределенный.","В букваль\u00adном смысле неопределенный."),"Discretionary hyphen split a quotation word");
            assert(!RetellingVariantGate.Supports("Рене не по\u00adнимает Карла.","Рене понимает Карла."),"Hyphen normalization removed negation");
            assert(!RetellingVariantGate.Supports("Он говорил по-русски.","Он говорил порусски."),"A visible hyphen was erased");
            var need=new NarrativeObligation("speech","fact","Анна сказала Борису об опасности.",[],[],0,"");
            var candidate=new NarrativeCandidate("v",1,"Анна предупредила Бориса об опасности.",["s"]);
            var verdict=new VariantVerdict("v",[new("speech","present","АННА ПРЕДУПРЕДИЛА — БОРИСА ОБ ОПАСНОСТИ!")],[],[]);
            var choice=RetellingVariantGate.Evaluate(candidate,verdict,[need],["speech"],["s"]);
            assert(choice.Problems.Length==0&&choice.Covered.Contains("speech"),"Semantically accepted paraphrase rejected for surface wording");
            assert(!RetellingVariantGate.Supports("Борис не предупредил Анну.","Борис предупредил Анну."),"Negation ignored");
            return Task.CompletedTask;
        });
        await test("literary_negative_verdict_is_valid_but_synopsis_and_spoiler_fail",()=>{
            var r=Candidate(book);var audit=Audit(r.Parts[0].Paragraphs.Length);
            assert(LiteraryAbout.Assess(r,audit).Complete,"A negative supported verdict must not fail");
            foreach(string criterion in new[]{"premise_meaning","no_spoilers","language_intonation"}){
                var bad=audit with{Checks=audit.Checks.Select(c=>c.Criterion==criterion?c with{Passed=false,Paragraphs=[2],Reason="Подтверждённое нарушение критерия."}:c).ToArray()};
                var result=LiteraryAbout.Assess(r,bad);
                assert(!result.Complete&&result.Integrity?.Passed==false&&!result.Parts[0].Paragraphs[1].IntegrityChecked,"Rejected literary criterion published");
            }
            try{LiteraryAbout.Assess(r,audit with{Paragraphs=audit.Paragraphs[..^1]});throw new Exception("Incomplete audit accepted");}catch(JsonException){}
            return Task.CompletedTask;
        });
        await test("literary_replaces_legacy_about_without_rerating_and_replays",async()=>{
            string data=Path.Combine(root,"literary-migrate");var model=new SelectionModel();
            string folder=SignificanceRetelling.Folder(data,people,events,"Fixture","fake"),path=Path.Combine(folder,"about","result.json");
            var session=new SignificanceSession(folder,model,default);
            var prepared=await SignificancePreparation.Load(book,chunks,data,folder,people,events,"Fixture","fake",LogicalBlocks.Build(book),session,null,default);
            await SignificancePreparation.Outline(prepared,session,default);
            var old=LiteraryAbout.Assess(Candidate(book),Audit(6)) with{Version=SignificanceProtocol.Version,Fingerprint=RetellingAnalysis.Fingerprint(people,events,SignificanceProtocol.Version)};
            ResultStore.Write(path,old);int rates=model.Ratings,preparations=model.Preparations;
            var r=await SignificanceRetelling.Run(book,chunks,data,people,events,"Fixture","fake","about",model,null,null,default);
            assert(r.Complete&&r.Version==LiteraryAbout.Version&&model.Ratings==rates&&model.Preparations==preparations,"Legacy synopsis reused or shared work repeated");
            assert(Directory.GetFiles(Path.Combine(folder,"about","history"),"*.json").Length==1,"Prior result lost");
            int calls=model.Calls;model.Reject=true;
            var again=await SignificanceRetelling.Run(book,chunks,data,people,events,"Fixture","fake","about",model,null,null,default);
            assert(again.Text==r.Text&&model.Calls==calls,"Finished review regenerated");
        });
        await test("literary_interrupted_audit_resumes_without_new_write",async()=>{
            string folder=Path.Combine(root,"literary-resume");var model=new LiteraryModel{InterruptAudit=true};var initial=Candidate(book) with{Parts=[],Complete=false,Integrity=null};
            try{await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);throw new Exception("Interruption ignored");}catch(IOException){}
            int writes=model.Writes;model.InterruptAudit=false;
            var result=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(result.Complete&&model.Writes==writes&&model.Plans==1,"Resume repeated completed drafting or assessment");
        });
        await test("literary_changed_policy_rechecks_latest_text_once_without_rewriting",async()=>{
            string folder=Path.Combine(root,"literary-recheck");var model=new LiteraryModel();var initial=Candidate(book) with{Parts=[],Complete=false,Integrity=null};
            var first=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            var latest=first with{Parts=[first.Parts[0] with{Paragraphs=first.Parts[0].Paragraphs.Select((p,i)=>p with{Text=i==0?"Последний текст. "+p.Text:p.Text}).ToArray()}],
                Complete=false,IntegrityPolicy="previous-policy",Integrity=first.Integrity! with{Passed=false}};
            string path=Path.Combine(folder,"about","result.json");ResultStore.Write(path,latest);int writes=model.Writes,plans=model.Plans,calls=model.Calls;
            var checkedText=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(checkedText.Complete&&checkedText.Text==latest.Text&&model.Calls==calls+1&&model.Writes==writes&&model.Plans==plans&&LiteraryAbout.CurrentVerification(checkedText),"Policy change rewrote text, reused stale check or rolled back draft");
            model.Reject=true;var again=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(again.Text==latest.Text&&again.Complete,"Second resume did not use the new verdict");
        });
        await test("literary_length_is_advisory_and_does_not_spend_extra_edits",async()=>{
            string folder=Path.Combine(root,"literary-copyedit");var model=new LiteraryModel{Overlong=true};var initial=Candidate(book) with{Parts=[],Complete=false,Integrity=null};
            var result=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(result.Complete&&result.Actual>6000&&model.Writes==1&&model.CopyEdits==0,"Length guideline blocked a verified review or spent unnecessary edits");
            model.Reject=true;var again=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(again.Text==result.Text&&again.Complete,"Saved final copy edit repeated");
        });
        await test("literary_failed_revision_has_a_bound_and_stays_saved",async()=>{
            string folder=Path.Combine(root,"literary-bound");var model=new LiteraryModel{Deny=true};var initial=Candidate(book) with{Parts=[],Complete=false,Integrity=null};
            var result=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(!result.Complete&&result.Integrity?.Complete==true&&result.Integrity.Passed==false&&model.Writes==2,"Rejection hidden or unbounded revision");
            int calls=model.Calls;model.Reject=true;
            var again=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(again.Text==result.Text&&model.Calls==calls,"Exhausted revision repeated paid work");
        });
        await test("explicit_literary_revision_uses_latest_text_findings_and_saved_plan",async()=>{
            string folder=Path.Combine(root,"literary-explicit-success");var latest=SeedFailed(folder,book);var model=new RevisionModel();
            var initial=Candidate(book) with{Parts=[],Integrity=null};
            var corrected=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default,revise:true);
            assert(corrected.Complete&&model.Writes==1&&model.Audits==1&&model.Plans==0,"Explicit correction repeated analysis or failed to perform exactly one write and audit");
            assert(model.SourceText==latest.Text&&model.Findings==SignificanceSession.Serialize(latest.Integrity!.Issues),"Correction did not receive the latest saved text and exact findings");
            assert(corrected.Text.StartsWith("Исправленная версия")&&File.Exists(Path.Combine(folder,"about",LiteraryAbout.Version,"draft-1","result.json")),"Correction rolled back prose or deleted original drafts");
            model.Reject=true;var again=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(again.Text==corrected.Text&&again.Complete,"Completed correction was replaced with an earlier draft");
        });
        await test("explicit_literary_revision_is_bounded_and_each_user_action_is_real",async()=>{
            string folder=Path.Combine(root,"literary-explicit-denied");SeedFailed(folder,book);var model=new RevisionModel{Deny=true};
            var initial=Candidate(book) with{Parts=[],Integrity=null};
            var first=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default,revise:true);
            assert(!first.Complete&&first.Integrity?.Complete==true&&model.Writes==1&&model.Audits==1,"A failed user correction triggered automatic retries");
            model.Reject=true;var cached=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
            assert(cached.Text==first.Text&&!cached.Complete,"Ordinary resume discarded the latest failed correction");
            model.Reject=false;var second=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default,revise:true);
            assert(!second.Complete&&model.Writes==2&&model.Audits==2&&model.Numbers.SequenceEqual(new[]{1,2}),"A second explicit action silently replayed the rejected correction or exceeded one cycle");
            assert(model.SourceText==first.Text,"Next correction did not start from the last published text");
        });
        await test("explicit_literary_revision_resumes_pending_write_or_audit",async()=>{
            foreach(bool audit in new[]{false,true}){
                string folder=Path.Combine(root,"literary-explicit-interrupted-"+audit);SeedFailed(folder,book);
                var model=new RevisionModel{InterruptWrite=!audit,InterruptAudit=audit};var initial=Candidate(book) with{Parts=[],Integrity=null};
                try{await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default,revise:true);throw new Exception("Interruption was swallowed");}catch(IOException){}
                int writes=model.Writes;model.InterruptWrite=false;model.InterruptAudit=false;
                var resumed=await LiteraryAbout.Run(book,chunks,[],folder,new(folder,model,default),initial,null,null,default);
                assert(resumed.Complete&&model.Plans==0&&model.Writes==writes+(audit?0:1),"Pending correction repeated saved prose or failed to resume its own checkpoint");
                assert(model.Numbers.All(n=>n==1),"Resuming interruption created a new explicit revision intent");
                using var state=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"about",LiteraryAbout.Version,"revisions","current.json")));
                assert(state.RootElement.GetProperty("Complete").GetBoolean()&&state.RootElement.GetProperty("Number").GetInt32()==1,"Revision journal did not finish the original intent");
            }
        });
    }
    static RetellingResult SeedFailed(string folder,BookDocument book){
        var candidate=Candidate(book);var bad=Audit(6) with{Checks=Audit(6).Checks.Select(c=>c.Criterion=="grounding_scope"?c with{Passed=false,Paragraphs=[1],Reason="Исправить причину поступка, не меняя литературный вывод."}:c).ToArray()};
        var old=LiteraryAbout.Assess(candidate,bad);
        var latest=old with{Parts=[old.Parts[0] with{Paragraphs=old.Parts[0].Paragraphs.Select((p,i)=>i==0?p with{Text="Последний сохранённый текст. "+p.Text}:p).ToArray()}]};
        string work=Path.Combine(folder,"about",LiteraryAbout.Version);
        ResultStore.Write(Path.Combine(work,"assessment.json"),Plan(LiteraryAbout.Evidence(book)));
        ResultStore.Write(Path.Combine(work,"draft-1","result.json"),old);ResultStore.Write(Path.Combine(folder,"about","result.json"),latest);
        return latest;
    }
    sealed class RevisionModel:IKinshipModel{
        public int Writes,Audits,Plans;public bool Deny,Reject,InterruptWrite,InterruptAudit;
        public string? SourceText,Findings;public List<int> Numbers=[];
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(1000);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject)throw new Exception("Unexpected paid request");using var d=JsonDocument.Parse(input);var value=d.RootElement;
            JsonSerializer.Serialize(StoryProtocol.Schema(system,input));
            if(system==LiteraryAbout.PlanPrompt){Plans++;throw new Exception("Saved assessment was regenerated");}
            if(system==LiteraryAbout.WritePrompt){
                Writes++;var revision=value.GetProperty("revision");Numbers.Add(revision.GetProperty("number").GetInt32());
                SourceText=revision.GetProperty("Text").GetString();Findings=revision.GetProperty("findings").GetRawText();
                if(InterruptWrite)throw new IOException("Interrupted correction");
                string source=value.GetProperty("sourceEvidence")[0].GetProperty("Id").GetString()!;
                return Task.FromResult(JsonSerializer.Serialize(new{paragraphs=Enumerable.Range(0,6).Select(i=>new{text="Исправленная версия. "+new string('я',897)+".",sources=new[]{source}})}));
            }
            Audits++;if(InterruptAudit)throw new IOException("Interrupted correction verification");
            return Task.FromResult(Reply(system,value,Deny));
        }
    }
    public static LiteraryPlan Plan(LiteraryPassage[] evidence)=>new("Герои сталкиваются с угрозой.",[],Enumerable.Range(0,4).Select(i=>new LiteraryObservation("Приём "+i,"negative","Конфликт объяснён прямо.","Читателю оставлено мало пространства для догадки.",[new(evidence[0].Id,evidence[0].Text)])).ToArray(),"Скорее не стоит: исполнение слишком прямолинейно.","Для читателя, которому нужна простая история.","Оценка языка относится к приведённым эпизодам.");
    public static LiteraryAudit Audit(int count)=>new(LiteraryAbout.Criteria.Select(c=>new LiteraryCheck(c,true,[],"")).ToArray(),Enumerable.Range(1,count).Select(n=>new LiteraryParagraphCheck(n,[])).ToArray());
    static RetellingResult Candidate(BookDocument book)=>new(LiteraryAbout.Version,ResultStore.BookId(book),"fp","about",book.Text.Length,5500,1,1,false,[new("literary","",5500,Enumerable.Range(0,6).Select(i=>new RetellingParagraph("Скорее не стоит. "+new string('я',897)+".",["review-source:1"])).ToArray(),[],false)],[],[],[]);
    public static string Reply(string system,JsonElement input,bool deny=false,bool overlong=false){
        var evidence=RetellingProtocol.Parse<LiteraryPassage[]>(input.GetProperty("sourceEvidence").GetRawText());
        object reply=system==LiteraryAbout.PlanPrompt?Plan(evidence):
            (system==LiteraryAbout.WritePrompt||system==LiteraryAbout.CopyEditPrompt)?new{paragraphs=Enumerable.Range(0,6).Select(i=>new{text="Скорее не стоит. "+new string('я',overlong&&system==LiteraryAbout.WritePrompt?1300:897)+".",sources=new[]{evidence[0].Id}})}:
            Audit(input.GetProperty("paragraphs").GetArrayLength());
        if(deny&&reply is LiteraryAudit audit)reply=audit with{Checks=audit.Checks.Select(c=>c.Criterion=="no_spoilers"?c with{Passed=false,Paragraphs=[1],Reason="Раскрыта развязка."}:c).ToArray()};
        return JsonSerializer.Serialize(reply,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
    }
    sealed class LiteraryModel:IKinshipModel{
        public int Calls,Writes,Plans,CopyEdits;public bool Deny,InterruptAudit,Reject,Overlong;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(1000);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject)throw new Exception("Unexpected paid request");Calls++;
            JsonSerializer.Serialize(StoryProtocol.Schema(system,input));
            if(system==LiteraryAbout.WritePrompt)Writes++;if(system==LiteraryAbout.PlanPrompt)Plans++;if(system==LiteraryAbout.CopyEditPrompt)CopyEdits++;
            if(system==LiteraryAbout.AuditPrompt&&InterruptAudit)throw new IOException("Interrupted verification");
            using var d=JsonDocument.Parse(input);return Task.FromResult(Reply(system,d.RootElement,Deny,Overlong));
        }
    }
}
