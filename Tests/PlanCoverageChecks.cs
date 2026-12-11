// Удаляет значимое событие из плана и проверяет его обнаружение. Неверная цитата не должна стать
// подтверждением восстановленного мотива.

using System.Text.Json;
using BookForm;

internal static class PlanCoverageChecks
{
    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        var lines=new[]{new StoryLine(1,1,0,22,"Он боялся за сестру."),new StoryLine(2,2,22,44,"Поэтому он вернулся.")};
        var card=new RetellingCard("scene",new("scene",1,lines,[]),"Возвращение","",[new("f:1","Он вернулся.",25,"plot",["e2"],[2])],[]);
        BookEvent Event(string id,int index)=>new(id,id,lines[index].Text,"actual","",[],[new("scene","",[new("book",1,index+1,index+1,1,lines[index].Start,lines[index].End,lines[index].Text,"exact")])]);
        var graph=new EventGraph("v","book","p","c",1,1,true,[Event("e1",0),Event("e2",1)],[new("l1","e1","e2","cause","explicit","Причина возвращения",[new("book",1,2,2,1,22,44,lines[1].Text,"exact")])],[],[],[],[],[],[]);
        PlanCoverageReply Good()=>new([new("e1","covered",["add1"],"Мотив восстановлен по оригиналу"),new("e2","covered",["f:1"],"Событие уже отражено")],
            [new("add1","","Он боялся за сестру, поэтому вернулся.",25,"motive",["e1"],[1],"Он боялся за сестру.")],[]);
        await test("plan_coverage_detects_missing_event_and_restores_grounded_motive",()=>{
            var risk=PlanCoverage.Inspect([card],graph).Single();assert(risk.UnmappedEvents.SequenceEqual(new[]{"e1"}),"Missing event not detected");
            var improved=PlanCoverage.Apply(card,graph.Events,Good() with{Coverage=Good().Coverage.Select(v=>v with{Reason=""}).ToArray()});
            assert(improved.Facts.Length==2&&card.Facts.Length==1&&improved.Facts.Any(f=>f.Events.Contains("e1")),"Delta not applied or input mutated");
            var plans=RetellingPlanning.Build([improved],graph,44);
            foreach(var p in plans){var obligations=RetellingContracts.Build([improved],p.Tasks,graph);PlanCoverage.VerifyAssignments(obligations,p.Tasks);assert(obligations.Any(o=>o.Kind=="cause"),"Cause missing from writer contract");}
            return Task.CompletedTask;
        });
        await test("plan_coverage_rejects_bad_evidence_quote_and_incomplete_verdicts",()=>{
            assert(PlanCoverage.Quoted(lines,[1,2],"Он боялся за сестру. Поэтому он вернулся."),"Adjacent sentence quote rejected");
            assert(!PlanCoverage.Quoted(lines,[1],"Он боялся за сестру. Поэтому он вернулся."),"Uncited sentence accepted");
            var good=Good();var c=good.Changes[0];
            foreach(var bad in new[]{good with{Changes=[c with{Evidence=[999]}]},good with{Changes=[c with{Quote="Он не боялся"}]},good with{Changes=[c with{Events=["unknown"]}]},good with{Changes=[c with{Replaces="unknown"}]},good with{Coverage=[good.Coverage[0]]},good with{Coverage=[good.Coverage[0],good.Coverage[0]]},good with{Coverage=[good.Coverage[0],good.Coverage[1] with{Notes=["unknown"]}]}}){
                bool rejected=false;try{PlanCoverage.Apply(card,graph.Events,bad);}catch(InvalidDataException){rejected=true;}assert(rejected,"Invalid audit accepted");
            }
            return Task.CompletedTask;
        });
        await test("plan_coverage_corrects_note_without_duplicate_and_preserves_uncertainty",()=>{
            var change=new PlanNoteChange("fix","f:1","Он вернулся.",25,"plot",["e2"],[2],"он вернулся");
            var reply=Good() with{Changes=[Good().Changes[0],change]};
            var fixedCard=PlanCoverage.Apply(card,graph.Events,reply);assert(fixedCard.Facts.Length==2&&fixedCard.Facts.Count(f=>f.Id=="f:1")==1,"Correction duplicated note");
            var decision=new PlanCoverageReply([new("e1","not_in_passage",[],"Не подтверждается текущим отрывком"),new("e2","covered",["f:1"],"Отражено")],[],[]);
            assert(PlanCoverage.Apply(card,graph.Events,decision).Facts.Length==1,"Graph observation became invented prose");
            return Task.CompletedTask;
        });
        await test("plan_coverage_caches_delta_across_modes_and_invalidates_changed_source",async()=>{
            int calls=0;Task<string> Request(string stage,string prompt,object input){calls++;assert(stage.StartsWith("plan-coverage-")&&StageModels.Classify(prompt)=="verification","Wrong route");return Task.FromResult(JsonSerializer.Serialize(Good()));}
            string dir=Path.Combine(root,"coverage-cache");var first=await PlanCoverage.Run([card],graph,dir,Request,default);
            var second=await PlanCoverage.Run([card],graph,dir,Request,default);
            assert(calls==1&&JsonSerializer.Serialize(first)==JsonSerializer.Serialize(second),"Repeated paid audit or unstable delta");
            var changed=card with{Work=card.Work with{Context=[new(3,3,44,50,"Далее.")]}};
            await PlanCoverage.Run([changed],graph,dir,Request,default);assert(calls==2,"Context change not invalidated");
        });
        await test("plan_coverage_unresolved_is_saved_blocks_writer_and_never_loops",async()=>{
            int calls=0;Task<string> Request(string s,string p,object i){calls++;return Task.FromResult(JsonSerializer.Serialize(Good() with{Unresolved=["Не удалось проверить мотив"]}));}
            string dir=Path.Combine(root,"coverage-unresolved");
            for(int n=0;n<2;n++){bool rejected=false;try{await PlanCoverage.Run([card],graph,dir,Request,default);}catch(InvalidDataException){rejected=true;}assert(rejected,"Unresolved plan accepted");}
            assert(calls==1&&File.Exists(Path.Combine(dir,"plan-coverage","scene.json")),"Unresolved response lost or retried");
        });
        await test("plan_coverage_cancellation_resume_keeps_completed_scene",async()=>{
            using var cts=new CancellationTokenSource();int calls=0;
            Task<string> Request(string s,string p,object i){calls++;return Task.FromResult(JsonSerializer.Serialize(Good()));}
            string dir=Path.Combine(root,"coverage-cancel");var next=card with{Key="next",Work=card.Work with{Key="next"}};
            bool canceled=false;try{await PlanCoverage.Run([card,next],graph,dir,Request,cts.Token,new SyncProgress(p=>{if(p.Completed==1)cts.Cancel();}));}catch(OperationCanceledException){canceled=true;}
            assert(canceled&&calls==1,"Cancellation not bounded");await PlanCoverage.Run([card,next],graph,dir,Request,default);assert(calls==2,"Completed scene regenerated");
        });
        await test("plan_coverage_selection_and_assignment_gate",()=>{
            var dense=Enumerable.Range(0,8).Select(i=>card with{Key="c"+i,Facts=[new("f"+i,new string('а',80),25,"thought",[],[1,2])] }).ToArray();
            var empty=graph with{Events=[],Links=[]};var chosen=PlanCoverage.Inspect(dense,empty).Where(r=>r.Reasons.Length>0).Select(r=>r.Card).ToArray();
            assert(chosen.SequenceEqual(new[]{"c0","c2","c7"}),"Sample is unstable or all ordinary scenes audited");
            bool rejected=false;try{PlanCoverage.VerifyAssignments([new("lost","fact","Смысл",[],["s1"],22,"absent")],[new("task","scene",card.Work,[],10)]);}catch(InvalidDataException){rejected=true;}assert(rejected,"Unassigned obligation silently lost");
            assert(WorkflowState.Request("plan-coverage-scene").Step=="plan-coverage","Chronology hides plan audit");
            ModelJsonShape.Validate(JsonSerializer.SerializeToElement(new{coverage=Array.Empty<object>(),changes=Array.Empty<object>(),unresolved=Array.Empty<string>()}),JsonSerializer.SerializeToElement(StoryProtocol.Schema(PlanCoverage.Prompt,"{}")));
            return Task.CompletedTask;
        });
        await test("plan_changed_outline_rechecks_about_without_rewriting_and_replays",async()=>{
            string text=string.Join("\n",lines.Select(l=>l.Text));var structure=BookStructure.FromText(text);
            var book=new BookDocument("fixture.txt","Возвращение","Автор",text,"",structure.Paragraphs,structure.Boundaries);
            TextChunk[] chunks=[new(1,0,text.Length,text.Length,"test",null,text,[])];
            var initial=new RetellingResult(RetellingProtocol.Version,ResultStore.BookId(book),"fp","about",text.Length,5500,0,0,false,[],[],[],[]){PlanCoveragePolicy=PlanCoverage.Policy};
            string dir=Path.Combine(root,"coverage-about");var model=new AboutModel();
            RetellingReference[] notes=[new("n","Он вернулся.",[])];
            var first=await LiteraryAbout.Run(book,chunks,notes,dir,new(dir,model,default),initial,null,null,default);
            int writes=model.Writes,audits=model.Audits;
            notes=[new("n","Он вернулся, опасаясь за сестру.",[])];
            var second=await LiteraryAbout.Run(book,chunks,notes,dir,new(dir,model,default),initial,null,null,default);
            assert(first.Complete&&second.Complete&&second.PlanSourceFingerprint!=first.PlanSourceFingerprint&&model.Audits==audits+1&&model.Writes==writes,"New plan reused obsolete verdict or rewrote paid prose");
            model.Reject=true;await LiteraryAbout.Run(book,chunks,notes,dir,new(dir,model,default),initial,null,null,default);
        });
    }
    sealed class AboutModel:IKinshipModel{
        public int Writes,Audits;public bool Reject;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(1000);
        public Task<string> ExtractAsync(string s,string i,CancellationToken t){
            if(Reject)throw new Exception("Unexpected request on replay");
            if(s==LiteraryAbout.WritePrompt)Writes++;if(s==LiteraryAbout.AuditPrompt)Audits++;
            return Task.FromResult(LiteraryChecks.Reply(s,JsonDocument.Parse(i).RootElement));
        }
    }
    sealed class SyncProgress(Action<ProcessingProgress> action):IProgress<ProcessingProgress>{public void Report(ProcessingProgress p)=>action(p);}
}
