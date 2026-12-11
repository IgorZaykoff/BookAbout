// Сравнивает порядок, число запросов и повторное использование кэша при параллельной обработке. Для
// диалогов синхронизирует первую волну, чтобы результат не зависел от скорости диска.

using BookForm;
using System.Reflection;
using System.Text.Json;

static class RemainingStageSpeedChecks
{
    public static async Task Run(string root,BookDocument book,TextChunk[] chunks,KinshipGraph people,EventGraph events,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string Folder(string name)=>Path.Combine(root,"remaining-speed",name);
        await test("dialogue_parallel_matches_serial_and_reuses_cache",async()=>{
            string text=string.Join('\n',Enumerable.Range(1,110).Select(i=>$"— Реплика номер {i}."));var structure=BookStructure.FromText(text);
            var source=new BookDocument("dialogue.txt","Test","Test",text,"",structure.Paragraphs,structure.Boundaries);
            string Reply(string system,string input){using var doc=JsonDocument.Parse(input);return JsonSerializer.Serialize(new DialogueReply(doc.RootElement.GetProperty("boundaries").EnumerateArray().Select(n=>new DialogueDecision(n.GetInt32(),n.GetInt32()%3==0?"split":"join","Fixture")).ToArray()));}
            var serial=new DelayedModel(Reply,1);var parallel=new DelayedModel(Reply,awaitFirstWave:true);
            var expected=await LogicalBlocks.Resolve(source,Folder("dialogue-serial"),"Fixture","fake",serial,null,null,default);
            var actual=await LogicalBlocks.Resolve(source,Folder("dialogue-parallel"),"Fixture","fake",parallel,null,null,default);
            assert(actual.Complete&&JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(expected),"Parallel dialogue decisions changed");
            assert(parallel.Peak(LogicalBlocks.Instructions)==4&&parallel.Calls==serial.Calls,$"Dialogue peak {parallel.Peak(LogicalBlocks.Instructions)}, serial {serial.Calls}, parallel {parallel.Calls}");
            parallel.Reject=true;await LogicalBlocks.Resolve(source,Folder("dialogue-parallel"),"Fixture","fake",parallel,null,null,default);
        });
        await test("preparation_parallel_keeps_order_quality_gates_and_cache",async()=>{
            var fake=new Fake();var parallel=new DelayedModel((s,i)=>fake.ExtractAsync(s,i,default).GetAwaiter().GetResult());
            var actual=await RetellingAnalysis.Run(book,chunks,Folder("prepare-parallel"),people,events,"Fixture","fake","50",parallel,null,null,default);
            var expected=await RetellingAnalysis.Run(book,chunks,Folder("prepare-serial"),people,events,"Fixture","fake","50",new Fake(),null,null,default);
            assert(actual.Complete&&actual.Integrity?.Passed==true&&JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(expected),"Preparation reordered content or lost integrity");
            assert(parallel.Peak(RetellingProtocol.Prepare)==Math.Min(4,chunks.Length)&&parallel.Peak(PlanCoverage.WritePrompt)==1,"Wrong preparation/writing concurrency");
            parallel.Reject=true;await RetellingAnalysis.Run(book,chunks,Folder("prepare-parallel"),people,events,"Fixture","fake","50",parallel,null,null,default);
        });
        await test("split_preparation_resume_keeps_completed_children",async()=>{
            var fake=new Fake();bool fail=true;var seen=new Dictionary<int,int>();
            var model=new DelayedModel((system,input)=>{
                if(system==RetellingProtocol.Prepare){using var doc=JsonDocument.Parse(input);var lines=doc.RootElement.GetProperty("current");
                    if(lines.GetArrayLength()>1)throw new StoryBudgetException(30000,20480);
                    int sentence=lines[0].GetProperty("sentence").GetInt32();seen[sentence]=seen.GetValueOrDefault(sentence)+1;
                    if(sentence==2&&fail)throw new IOException("Interrupted child");
                }
                return fake.ExtractAsync(system,input,default).GetAwaiter().GetResult();
            },1);
            try{await RetellingAnalysis.Run(book,chunks,Folder("prepare-split"),people,events,"Fixture","fake","50",model,null,null,default);throw new Exception("Expected interrupted preparation");}catch(IOException){}
            fail=false;var result=await RetellingAnalysis.Run(book,chunks,Folder("prepare-split"),people,events,"Fixture","fake","50",model,null,null,default);
            assert(result.Complete&&seen[1]==1&&seen[2]==2,"Split resume repeated completed child or lost content");
        });
        await test("literary_assessment_write_and_audit_preserve_order_and_cache",async()=>{
            var fake=new SelectionModel();var parallel=new DelayedModel((s,i)=>fake.ExtractAsync(s,i,default).GetAwaiter().GetResult());
            var actual=await SignificanceRetelling.Run(book,chunks,Folder("about-parallel"),people,events,"Fixture","fake","about",parallel,null,null,default);
            var expected=await SignificanceRetelling.Run(book,chunks,Folder("about-serial"),people,events,"Fixture","fake","about",new SelectionModel(),null,null,default);
            assert(actual.Complete&&actual.Integrity?.Passed==true&&JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(expected),"Literary pipeline changed sources/output");
            assert(parallel.Peak(SignificanceAbout.GroundPrompt)==0&&parallel.Peak(LiteraryAbout.PlanPrompt)==1&&parallel.Peak(LiteraryAbout.WritePrompt)==1&&parallel.Peak(LiteraryAbout.AuditPrompt)==1,"Literary stages repeated or plot grounding still used");
            parallel.Reject=true;await SignificanceRetelling.Run(book,chunks,Folder("about-parallel"),people,events,"Fixture","fake","about",parallel,null,null,default);
        });
        await test("parallel_variant_audits_reject_failed_paragraph",async()=>{
            var contract=Enumerable.Range(1,8).Select(i=>new NarrativeObligation("f"+i,"fact","Факт "+i,[],["s"],0,"")).ToArray();
            string raw=JsonSerializer.Serialize(new{paragraphs=contract.Select(r=>new{text=r.Text,sources=new[]{"s"}})});
            var fake=new Fake();var model=new DelayedModel((s,i)=>fake.ExtractAsync(s,i,default).GetAwaiter().GetResult());
            Task<RetellingDraft> Select(string name,Func<string,string,object,Task<string>> request)=>RetellingVariantGate.Select(raw,200,"test",Folder(name),new{},contract.Select(c=>new[]{c}).ToArray(),contract,[],["s"],request,default,4);
            var valid=await Select("variant-ok",(k,s,i)=>model.ExtractAsync(s,JsonSerializer.Serialize(i),default));
            assert(model.Peak(RetellingIntegrityProtocol.Audit)==4&&valid.Paragraphs.Select(p=>p.Text).SequenceEqual(contract.Select(c=>c.Text))&&valid.Paragraphs.All(p=>p.IntegrityChecked),"Audit concurrency/order lost");
            var rejected=await Select("variant-rejected",(k,s,i)=>k.EndsWith("p3")?Task.FromException<string>(new IOException("Fixture")):model.ExtractAsync(s,JsonSerializer.Serialize(i),default));
            assert(!rejected.Paragraphs[2].IntegrityChecked&&rejected.IntegrityIssues.Length>0,"Failed paragraph audit accepted");
        });
        await test("final_audit_parallel_links_preserves_window_memory_and_cache",async()=>{
            var contract=Enumerable.Range(1,16).Select(i=>new NarrativeObligation("c"+i,"cause","Причина "+i,[],[],0,"")).ToArray();
            var paragraphs=Enumerable.Range(1,32).Select(i=>new RetellingParagraph(string.Concat(Enumerable.Repeat($"Абзац {i}: герой получил предупреждение и ушёл. ",35)),["s"]){IntegrityChecked=true,Covered=i==1?contract.Select(c=>c.Id).ToArray():[]}).ToArray();
            var result=new RetellingResult("fixture","book","hash","50",100000,50000,1,1,false,[new("part","",50000,paragraphs,[],true){IntegrityVerified=true}],[],[],[]);
            int windows=0;var model=new DelayedModel((s,input)=>{
                using var doc=JsonDocument.Parse(input);var d=doc.RootElement;string kind=d.GetProperty("kind").GetString()!;
                if(kind=="full_text_window"){assert(d.GetProperty("previousSummary").GetString()==(windows==0?"":"Window "+windows),"Window memory reordered");return JsonSerializer.Serialize(new CoherenceReply("Window "+(++windows),[]));}
                return JsonSerializer.Serialize(new CoherenceReply("Checked",[]));
            });
            Task<string> Request(string k,string s,object input){string json=JsonSerializer.Serialize(input);using var doc=JsonDocument.Parse(json);return model.ExtractAsync(doc.RootElement.GetProperty("kind").GetString()!,json,default);}
            var report=await RetellingFinalAudit.Run(result,contract,Folder("final"),Request,default,null,parallelism:4);
            assert(report.Passed&&report.ParagraphsChecked==32&&model.Peak("full_text_window")==1&&model.Peak("distant_causal_links")==4&&model.Peak("whole_book_synthesis")>1,"Final audit lost coverage or dependency ordering");
            model.Reject=true;var replay=await RetellingFinalAudit.Run(result,contract,Folder("final"),Request,default,null,parallelism:4);
            assert(JsonSerializer.Serialize(report)==JsonSerializer.Serialize(replay),"Final audit cache changed");
        });
        await test("importance_parallel_covers_every_character_and_resumes",async()=>{
            var graph=people with{Characters=Enumerable.Range(1,100).Select(i=>new KinshipCharacter("p"+i,"Персонаж "+i,"unknown",[])).ToArray(),Relations=[],Importance=[],ImportanceFinal=false};
            var model=new DelayedModel((s,input)=>{using var doc=JsonDocument.Parse(input);return JsonSerializer.Serialize(new{importance=doc.RootElement.GetProperty("characters").EnumerateArray().Select(c=>new{id=c.GetProperty("card").GetProperty("Id").GetString(),status="supporting",reason="Fixture"})});});
            Task<string> Request(string k,string s,string input,Func<string,bool>? valid)=>model.ExtractAsync(s,input,default);
            var result=await StoryImportance.Assess(graph,chunks.Length,Folder("importance"),Request,default,parallelism:4);
            assert(result.ImportanceFinal&&result.Importance.Length==100&&model.Peak(StoryProtocol.ImportanceInstructions)==4,"Importance lost IDs/concurrency");
            model.Reject=true;var replay=await StoryImportance.Assess(graph,chunks.Length,Folder("importance"),Request,default,parallelism:4);
            assert(JsonSerializer.Serialize(result)==JsonSerializer.Serialize(replay),"Importance checkpoint lost");
        });
        await test("event_global_review_preserves_extraction_and_ignores_old_pair_jobs",async()=>{
            int mainCalls=0,globalCalls=0;
            var model=new DelayedModel((system,input)=>{
                using var doc=JsonDocument.Parse(input);var d=doc.RootElement;
                if(system==EventProtocol.Instructions){assert(d.GetProperty("knownEvents").GetArrayLength()==mainCalls,"Previous events missing from memory");mainCalls++;int sentence=d.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                    return JsonSerializer.Serialize(new EventDelta([new("n1","Событие "+sentence,"Анна снова заметила опасное движение воды рядом с домом","actual","","current",[],[sentence])],[],[]),new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});}
                assert((system==EventUnderstandingProtocol.Synthesize||system==EventUnderstandingProtocol.Finalize)&&mainCalls==3,"Checks ran before complete book coverage");if(system==EventUnderstandingProtocol.Synthesize)globalCalls++;
                return EventUnderstandingChecks.NoQuestions(Enumerable.Range(1,3).Select(i=>"e"+i.ToString("D5")));
            });
            string data=Folder("events"),folder=EventAnalysis.Folder(data,people,"Fixture","fake");
            var initial=await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default);
            assert(initial.Complete&&initial.Events.Length==3&&model.Peak(EventProtocol.Instructions)==1&&globalCalls==1,"Event extraction/global synthesis altered");
            assert(Directory.GetFiles(Path.Combine(folder,"jobs"),"*.json").Length==0,"Lexical similarity still generated pair jobs");
            var work=StoryText.Plan(book,chunks)[0];
            for(int i=0;i<4;i++){
                string key="review-fixture-"+i;string input=JsonSerializer.Serialize(new{pairs=new[]{new{left=initial.Events[i%3].Id,right=initial.Events[(i+1)%3].Id}}});
                ResultStore.Write(Path.Combine(folder,"jobs",key+".json"),new EventReviewJob(key,"main-"+work.Key,work,input));
            }
            model.Reject=true;
            var reviewed=await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default);
            assert(reviewed.Complete&&mainCalls==3&&model.Peak(EventProtocol.IdentityInstructions)==0,"Old jobs restarted paid checks or blocked completion");
            assert(Directory.GetFiles(Path.Combine(folder,"jobs"),"*.json").Length==4,"Archived jobs were discarded");
            assert(JsonSerializer.Serialize(initial)==JsonSerializer.Serialize(reviewed),"Event replay changed saved understanding");
            var legacy=reviewed with{Understanding=null};ResultStore.Write(Path.Combine(folder,"events.json"),legacy);
            var legacyReplay=await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default);
            assert(JsonSerializer.Serialize(legacyReplay)==JsonSerializer.Serialize(legacy),"Completed legacy graph changed or acquired paid synthesis");
        });
        await test("operation_elapsed_survives_stage_changes_freezes_and_resets",()=>{
            assert(BookSettingsForm.ElapsedText(TimeSpan.FromHours(25)+TimeSpan.FromMinutes(3)+TimeSpan.FromSeconds(8))=="Прошло 25:03:08","Elapsed wraps at 24h");
            var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{try{
                using var form=new BookSettingsForm(false);
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                void Call(string name,params object[] args)=>typeof(BookSettingsForm).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,args);
                Call("StartProcessingStatus","Stage A",WorkflowPhase.Selection);var clock=Field<System.Diagnostics.Stopwatch>("processingClock");Thread.Sleep(100);
                var old=Field<IProgress<ProcessingProgress>>("measuredProgress");old.Report(new("Stage B",5,10));System.Windows.Forms.Application.DoEvents();
                assert(clock.IsRunning&&clock.ElapsedMilliseconds>=100&&Field<System.Windows.Forms.ToolStripStatusLabel>("processingLabel").Text?.Contains("Stage B")==true,"Stage change reset timer");
                Call("StopProcessingStatus");var elapsed=clock.Elapsed;Thread.Sleep(20);assert(clock.Elapsed==elapsed,"Elapsed did not freeze");
                Call("StartProcessingStatus","Stage C",WorkflowPhase.Selection);old.Report(new("Stale",9,10));System.Windows.Forms.Application.DoEvents();
                assert(clock.Elapsed<elapsed&&Field<System.Windows.Forms.ToolStripStatusLabel>("processingLabel").Text=="Stage C"&&Field<System.Windows.Forms.ToolStripStatusLabel>("processingElapsed").Text=="Прошло 0:00:00","New operation not reset or stale progress accepted");
                Call("StopProcessingStatus");completed.SetResult();
            }catch(Exception error){completed.SetException(error);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return completed.Task;
        });
    }

    sealed class DelayedModel(Func<string,string,string> reply,int concurrency=4,bool awaitFirstWave=false):IKinshipModel
    {
        readonly object gate=new();readonly Dictionary<string,int> active=[],peaks=[];
        readonly TaskCompletionSource firstWave=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Parallelism=>concurrency;
        public int Calls;public bool Reject;
        public int Peak(string system){lock(gate)return peaks.GetValueOrDefault(system);}
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(1000);
        public async Task<string> ExtractAsync(string system,string input,CancellationToken token){
            int call;lock(gate){if(Reject)throw new Exception("Unexpected model request");call=++Calls;active[system]=active.GetValueOrDefault(system)+1;peaks[system]=Math.Max(peaks.GetValueOrDefault(system),active[system]);}
            try{
                // Искусственный ответ ждёт всех участников первой волны. Скорость файловой системы больше не определяет измеренную параллельность.
                if(awaitFirstWave){
                    if(call==concurrency)firstWave.TrySetResult();
                    await firstWave.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
                }
                await Task.Delay(15+(5-call%4)*5,token);lock(gate)return reply(system,input);
            }
            finally{lock(gate)active[system]--;}
        }
    }
}
