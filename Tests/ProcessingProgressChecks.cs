// Имитирует смену стадий и параллельные счётчики. Длинный статус и ожидание не должны скрывать
// пользователю текущую работу.

using BookForm;
using System.Diagnostics;
using System.Reflection;

static class ProcessingProgressChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("long_nonfiction_status_keeps_main_form_visible", () => OnSta(() =>
        {
            using var form = new BookSettingsForm(false)
                { Size = new Size(1200, 900), StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false };
            T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            void Call(string name, params object[] args) => typeof(BookSettingsForm).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, args);
            form.Show();
            Application.DoEvents();
            var strip = Field<StatusStrip>("processingStatus");
            int height = strip.Height;
            var status = new NonfictionRunStatus(null, null, "Правка и проверка тезисов", 121.2m, 1.61m, 6.96m, 0)
            {
                Outcome = "Книга не завершена. Проверено 189 из 566.\r\n" +
                    string.Join("\r\n", Enumerable.Repeat("• Для этой части ещё нет черновика тезисов.", 377)),
                DeferredCount = 372
            };
            Call("ShowNonfictionStatus", status);
            Call("StopProcessingStatus");
            Application.DoEvents();
            var summary = Field<TextBox>("chunkStatus").Lines;
            assert(strip.Height == height && height < 60 &&
                Field<ToolStripStatusLabel>("processingLabel").Text == "Книга не завершена. Проверено 189 из 566." &&
                summary.Length == 379 && summary[1].Contains("расход $1.61") && summary[^1].Contains("нет черновика"),
                "The multiline report covered the main form or lost the budget and detail lines.");
            form.Close();
        }));

        await test("progress_keeps_parallel_counts_waits_and_real_stage_transitions",()=>OnSta(()=>{
            using var form=new BookSettingsForm(false){Size=new Size(1564,1120),StartPosition=FormStartPosition.Manual,Location=new Point(-32000,-32000),ShowInTaskbar=false};
            T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
            void Call(string name,params object[] args)=>typeof(BookSettingsForm).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,args);
            form.Show();Application.DoEvents();
            // Match Application.Run: all progress callbacks execute on the form's UI thread.
            Field<TabControl>("mainTabs").SelectedTab=Field<TabPage>("workPage");
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            assert(!Field<ToolStripProgressBar>("processingBar").Visible,"Idle form shows a processing bar");
            Call("StartProcessingStatus","Отбор содержания",WorkflowPhase.Selection);
            var progress=Field<IProgress<ProcessingProgress>>("measuredProgress");
            void Report(ProcessingProgress value){progress.Report(value);Application.DoEvents();}
            var label=Field<ToolStripStatusLabel>("processingLabel");var activity=Field<ToolStripStatusLabel>("processingActivity");
            var eta=Field<ToolStripStatusLabel>("processingEta");var bar=Field<ToolStripProgressBar>("processingBar");
            var clock=Field<Stopwatch>("processingClock");var requests=Field<Dictionary<string,double>>("processingRequests");
            var workflow=Field<WorkflowState>("workflow");
            assert(bar.Visible,"Starting an operation did not show its processing bar");
            Report(new("Отбор: подготовка эпизодов",247,272,WorkflowPhase.Selection){Step="prepare"});
            var running=Enumerable.Range(1,4).Select(i=>WorkflowState.Request("prepare-test-"+i)).ToArray();
            foreach(var request in running)Report(request);
            assert(label.Text!.Contains("247")&&label.Text!.Contains("272")&&label.Text!.Contains("91%")&&bar.Style==ProgressBarStyle.Continuous,$"Starting requests erased progress: label={label.Text}; style={bar.Style}; active={requests.Count}");
            assert(requests.Count==4&&activity.Text!.StartsWith("Ожидаем ответов: 4"),"Parallel wait count is missing");
            requests[running[0].RequestId!]=clock.Elapsed.TotalSeconds-42;
            Call("RefreshProcessingStatus");
            assert(activity.Text!.Contains("0:00:4")&&activity.ToolTipText!.Contains("Самое долгое ожидание"),"Oldest request wait is not visible");
            assert(eta.Text=="Осталось: 25","Resume without timing samples invented an ETA instead of showing remaining fragments");
            using(var bitmap=new Bitmap(form.Width,form.Height)){
                form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,form.Size));bitmap.Save(Path.Combine(root,"processing-progress-preview.png"));
            }
            foreach(var request in running)Report(request with{Activity=ProcessingActivity.Finished});
            assert(requests.Count==0&&activity.Text!.StartsWith("Последний ответ")&&label.Text!.Contains("247"),"Finished requests lost the counter or response time");
            var outline=WorkflowState.Request("outline-test");Report(outline);
            assert(!label.Text!.Contains("247")&&bar.Style==ProgressBarStyle.Marquee&&workflow.Current==WorkflowPhase.Selection,"New selection substep inherited old fragment count");
            Report(new("Отбор: общий обзор книги, уровень 1",0,12,WorkflowPhase.Selection){Step="outline"});
            var outline2=WorkflowState.Request("outline-test-2");Report(outline2);
            assert(label.Text!.Contains("0 / 12")&&bar.Style==ProgressBarStyle.Continuous,"Explicit count for a new substep was overwritten");
            Report(outline with{Activity=ProcessingActivity.Finished});Report(outline2 with{Activity=ProcessingActivity.Finished});
            Report(new("Написание текста",1,1,WorkflowPhase.Writing){Step="write"});
            var audit=WorkflowState.Request("about-whole-audit");Report(audit);
            assert(workflow.Current==WorkflowPhase.Verification&&bar.Style==ProgressBarStyle.Marquee&&!label.Text!.Contains("100%")&&!eta.Text!.Contains("завершён"),"Pending audit inherited writing completion");
            var lastResponse=Field<double?>("lastModelResponse");Report(audit with{Activity=ProcessingActivity.Failed});
            assert(requests.Count==0&&Field<double?>("lastModelResponse")==lastResponse&&!workflow.Saved.Contains(WorkflowPhase.Ready),"Failed request counted as successful completion");
            Call("StopProcessingStatus");var stopped=clock.Elapsed;Thread.Sleep(25);
            assert(clock.Elapsed==stopped&&!bar.Visible&&activity.Text=="Не выполняется","Stopped operation still looks active or failed to freeze its time");
            assert(Field<ToolStripStatusLabel>("processingElapsed").Text!.StartsWith("Затрачено "),"Finished duration still looks like a running timer");
            Call("StartProcessingStatus","Новый запуск",WorkflowPhase.Selection);
            assert(bar.Visible,"A later operation did not restore the processing bar");
            progress.Report(running[0]);progress.Report(new("Старый результат",272,272,WorkflowPhase.Selection){Step="prepare"});Application.DoEvents();
            assert(label.Text=="Новый запуск"&&requests.Count==0,"Old run callbacks changed new operation state");
            Call("StopProcessingStatus");

            foreach(var (phase, title, stage) in new[]{
                (WorkflowPhase.Preparation, "Группировка диалогов", "dialogue"),
                (WorkflowPhase.Characters, "Герои и отношения", "extract-test"),
                (WorkflowPhase.Events, "События: чтение текста", "main-test")
            }){
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                Call("StartProcessingStatus",title,phase);
                progress=Field<IProgress<ProcessingProgress>>("measuredProgress");
                Report(new(title,2,9));
                var request=WorkflowState.Request(stage);
                Report(request);
                assert(workflow.Current==phase&&label.Text!.StartsWith(title)&&label.Text.Contains("2 / 9")&&requests.Count==1,
                    $"Expected {phase} with a 2 / 9 counter and one request, got {workflow.Current}, {label.Text}, {requests.Count}");
                Report(request with{Activity=ProcessingActivity.Finished});
                assert(requests.Count==0&&activity.Text!.StartsWith("Последний ответ"),"Model waiting was lost outside retelling");
                Call("StopProcessingStatus");
                assert(workflow.Current==phase,"Stopping a non-retelling operation marked a retelling step");
            }
            form.Close();
        }));

        await test("saved_literary_result_distinguishes_finished_partial_and_stale_review",()=>OnSta(()=>{
            using var form=new BookSettingsForm(false){Size=new Size(1564,1120),StartPosition=FormStartPosition.Manual,Location=new Point(-32000,-32000),ShowInTaskbar=false};
            T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
            void Call(string name,params object[] args)=>typeof(BookSettingsForm).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,args);
            form.Show();Application.DoEvents();SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            Field<ComboBox>("retellingMode").SelectedIndex=Array.IndexOf(RetellingProtocol.Modes,"about");
            Field<TabControl>("indexTabs").SelectedTab=Field<TabPage>("retellingTab");
            var paragraphs=Enumerable.Range(1,8).Select(i=>new RetellingParagraph("Литературное наблюдение "+i,["source:"+i])).ToArray();
            var issue=new IntegrityFinding("error",[3],"Перепутана причина поступка персонажа.",["grounding_scope"]);
            var failed=new RetellingResult(LiteraryAbout.Version,"fixture-book","fixture-fingerprint","about",100000,5500,1,1,false,
                [new("literary","Рассказ о книге",5500,paragraphs,[],true){IntegrityVerified=false}],[],[],[]){
                IntegrityPolicy=LiteraryAbout.IntegrityPolicy,Integrity=new(true,false,8,8,["grounding_scope"],[],[issue])};
            string folder=Path.Combine(root,"terminal-literary-ui");
            typeof(BookSettingsForm).GetField("retellingFolder",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(form,folder);
            var button=Field<Button>("createRetelling");var status=Field<Control>("chunkStatus");var summary=Field<Label>("retellingSummary");
            var clock=Field<Stopwatch>("processingClock");var bar=Field<ToolStripProgressBar>("processingBar");
            ResultStore.Write(Path.Combine(folder,"about",LiteraryAbout.Version,"draft-0","result.json"),failed);
            Call("ShowRetelling",failed);Application.DoEvents();
            assert(button.Text=="Исправить замечания"&&Field<bool>("retellingNeedsRepair"),
                "A checked failed first draft does not offer a concrete repair action");
            ResultStore.Write(Path.Combine(folder,"about",LiteraryAbout.Version,"draft-1","result.json"),failed);
            Call("ShowRetelling",failed);Application.DoEvents();
            assert(button.Text=="Исправить замечания"&&Field<bool>("retellingNeedsRepair"),"A saved failed review does not offer repair of its findings");
            assert(status.Text.StartsWith("Обработка завершена с замечаниями")&&status.Text.Contains("8/8")&&status.Text.Contains("1")&&
                status.Text.Contains("Нажмите «Исправить замечания»"),"Terminal status omits the finished check, issues or the next repair action");
            assert(!clock.IsRunning&&!bar.Visible,"Restoring the final failed result looks like active processing");

            var ready=failed with{Complete=true,Parts=[failed.Parts[0] with{IntegrityVerified=true}],Integrity=new(true,true,8,8,[],[],[])};
            Call("ShowRetelling",ready);Call("RestoreWorkflow");Application.DoEvents();
            assert(button.Text!="Исправить замечания"&&!Field<bool>("retellingNeedsRepair")&&summary.Text.Contains("Рассказ о книге готов")&&
                Field<WorkflowState>("workflow").Saved.Contains(WorkflowPhase.Ready),"A verified result is still presented as needing edits");
            assert(!clock.IsRunning&&!bar.Visible,"Restoring a ready text displays an active progress bar");

            var partial=failed with{Integrity=new(false,false,3,8,[],[],[]),Parts=[failed.Parts[0] with{Reviewed=false}]};
            Call("ShowRetelling",partial);Application.DoEvents();
            assert(button.Text=="Запустить"&&!Field<bool>("retellingNeedsRepair")&&summary.Text.Contains("3/8"),
                "An interrupted check is mistaken for a finished review needing a new revision");

            Call("ShowRetelling",failed with{IntegrityPolicy="older-policy"});Application.DoEvents();
            assert(button.Text=="Перепроверить текст"&&!Field<bool>("retellingNeedsRepair")&&summary.Text.Contains("прежним правилам"),
                "A changed verification policy cannot be rechecked independently of writing");
            assert(!clock.IsRunning&&!Field<bool>("retellingRunning"),"Restoring saved results unexpectedly started model work");
            form.Close();
        }));

        await test("request_activity_is_balanced_and_cache_replay_does_not_wait",async()=>{
            var observed=new Capture();var model=new FakeModel();
            var session=new SignificanceSession(Path.Combine(root,"request-activity"),model,default,observed);
            var input=new{piece="Материал"};
            await session.Request("prepare-ok",RetellingProtocol.Prepare,input);
            assert(model.Calls==1&&observed.Values.Count==2,"Successful generation did not emit exactly start/finish");
            var started=observed.Values[0];var finished=observed.Values[1];
            assert(started.Activity==ProcessingActivity.Started&&finished.Activity==ProcessingActivity.Finished&&started.RequestId!=null&&started.RequestId==finished.RequestId&&started.Step=="prepare","Request lifecycle ID or stage is not stable");
            observed.Values.Clear();model.Fail=true;
            await session.Request("prepare-ok",RetellingProtocol.Prepare,input);
            assert(model.Calls==1&&observed.Values.Count==0,"A cache hit invoked model or displayed an active request");
            try{await session.Request("prepare-failed",RetellingProtocol.Prepare,input);throw new Exception("Expected fake failure");}catch(IOException){}
            assert(model.Calls==2&&observed.Values.Count==2&&observed.Values[0].Activity==ProcessingActivity.Started&&observed.Values[1].Activity==ProcessingActivity.Failed&&observed.Values[0].RequestId==observed.Values[1].RequestId,"Failed generation leaked active request or reported success");
            observed.Values.Clear();model.Fail=false;model.Count=100000;
            try{await session.Request("prepare-too-large",RetellingProtocol.Prepare,input);throw new Exception("Expected budget rejection");}catch(StoryBudgetException){}
            assert(model.Calls==2&&observed.Values.Count==0,"Unsent over-budget request displayed model waiting");
            model.Count=1000;model.Replies.Enqueue("{");model.Replies.Enqueue("{}");
            await session.Request("prepare-format",RetellingProtocol.Prepare,input);
            assert(observed.Values.Count==4&&observed.Values.Count(p=>p.Activity==ProcessingActivity.Started)==2&&
                observed.Values.Count(p=>p.Activity==ProcessingActivity.Finished)==2&&observed.Values.Any(p=>p.Stage=="Исправление формата ответа"),
                "A format-repair request was invisible or leaked model waiting");
        });
    }

    static Task OnSta(Action action)
    {
        var complete=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{action();complete.SetResult();}catch(Exception error){complete.SetException(error);}});
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return complete.Task;
    }
    sealed class Capture:IProgress<ProcessingProgress>
    {
        public List<ProcessingProgress> Values {get;}=[];
        public void Report(ProcessingProgress value)=>Values.Add(value);
    }
    sealed class FakeModel:IKinshipModel
    {
        public int Calls,Count=1000;public bool Fail;
        public Queue<string> Replies {get;}=new();
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(Count);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token)
        {
            Calls++;if(Fail)throw new IOException("Fixture generation failure");return Task.FromResult(Replies.Count>0?Replies.Dequeue():"{}");
        }
    }
}
