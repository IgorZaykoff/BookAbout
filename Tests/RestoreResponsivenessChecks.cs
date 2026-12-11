// Прокручивает сообщения WinForms во время асинхронного восстановления книги. Смена метода, процента,
// провайдера или книги и закрытие окна проверяют устаревшие публикации.

using BookForm;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

static class RestoreResponsivenessChecks
{
    const string Model="restore-fixture";
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static T Field<T>(BookSettingsForm form,string name)=>(T)typeof(BookSettingsForm).GetField(name,Private)!.GetValue(form)!;
    static Task Call(BookSettingsForm form,string name,params object[] arguments)=>(Task)typeof(BookSettingsForm).GetMethod(name,Private)!.Invoke(form,arguments)!;
    // Имитирует цикл сообщений Application.Run до завершения асинхронной операции. Контекст WinForms
    // сохраняется между отдельными действиями сценария.
    static void Pump(Task task)
    {
        var context=SynchronizationContext.Current;
        if(context is not WindowsFormsSynchronizationContext)throw new InvalidOperationException("UI fixture lost its WinForms synchronization context before pumping");
        void Dispatch(){
            // DoEvents runs a temporary message loop and may uninstall its context.
            // The next fixture action must retain the context of an Application.Run UI.
            try{Application.DoEvents();}finally{SynchronizationContext.SetSynchronizationContext(context);}
        }
        var clock=Stopwatch.StartNew();
        while(!task.IsCompleted&&clock.Elapsed<TimeSpan.FromSeconds(20)){Dispatch();Thread.Sleep(1);}
        if(!task.IsCompleted)throw new TimeoutException("Saved-view restoration did not finish");
        task.GetAwaiter().GetResult();Dispatch();
    }
    static Task OnUi(string data,Action<BookSettingsForm> check,HttpMessageHandler? handler=null)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
            bool crossThread=Control.CheckForIllegalCrossThreadCalls;
            try{
                Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);Control.CheckForIllegalCrossThreadCalls=true;
                using var http=new HttpClient(handler??new CatalogHandler());
                using var form=new BookSettingsForm(false,http);_ = form.Handle;
                using var context=new WindowsFormsSynchronizationContext();SynchronizationContext.SetSynchronizationContext(context);
                var models=Field<ComboBox>(form,"llmModel");models.Items.Add(new ModelOption(Model,Model));models.SelectedIndex=0;
                check(form);done.SetResult();
            }catch(Exception error){done.SetException(error);}
            finally{Control.CheckForIllegalCrossThreadCalls=crossThread;Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
    }

    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string data=Path.Combine(root,"restore-responsiveness");
        var first=Fixture(data,"Первый");var second=Fixture(data,"Второй");
        await test("saved_book_awaits_all_views_without_rewriting_saved_files",()=>OnUi(data,form=>{
            var before=Directory.GetFiles(first.Folder,"*",SearchOption.AllDirectories).ToDictionary(p=>p,p=>(File.GetLastWriteTimeUtc(p),new FileInfo(p).Length));
            bool pulse=false;form.BeginInvoke(new Action(()=>pulse=true));
            var opening=form.LoadBookAsync(first.Path,true);
            assert(!Field<Button>(form,"browse").Enabled&&!Field<Button>(form,"createRetelling").Enabled,"Book actions were not held until restoration finished");
            Pump(opening);
            assert(pulse&&form.ReadyForRetelling,"UI did not process messages or complete related graph restoration");
            assert(Field<RetellingResult?>(form,"retellingResult")?.Text=="Первый significance 25","LoadBookAsync completed before the saved text was restored");
            assert(Field<DataGridView>(form,"significanceWeights").Rows.Count==1&&Field<DataGridView>(form,"significanceDecisions").Rows.Count==1,"Related significance data was not ready when book loading completed");
            assert(Field<Button>(form,"browse").Enabled,"Book actions stayed disabled");
            var after=Directory.GetFiles(first.Folder,"*",SearchOption.AllDirectories);
            assert(after.Length==before.Count&&after.All(p=>before.TryGetValue(p,out var saved)&&saved==(File.GetLastWriteTimeUtc(p),new FileInfo(p).Length)),"Opening a saved book rewrote or created book/result files");
        }));
        await test("model_refresh_reenables_retelling_after_saved_view_restore",()=>{
            var handler=new CatalogHandler();
            return OnUi(data,form=>{
                Pump(form.LoadBookAsync(first.Path,true));
                assert(Field<Button>(form,"createRetelling").Enabled,"Ready book did not enable retelling");
                Pump(form.RefreshModelsAsync());
                assert(handler.Requests==1&&form.ViewRestoration.IsCompleted&&form.ReadyForRetelling,"Model refresh did not finish restoring the saved graphs");
                assert(Field<Button>(form,"createRetelling").Enabled&&!Field<bool>(form,"refreshing"),"Retelling remained disabled after model refresh finished");
            },handler);
        });
        await test("saved_view_restore_discards_stale_selection_and_closed_form",()=>OnUi(data,form=>{
            Pump(form.LoadBookAsync(first.Path,true));
            var old=Call(form,"RestoreRetellingAsync");
            Field<ComboBox>(form,"retellingMethod").SelectedIndex=0;
            Pump(Task.WhenAll(old,form.ViewRestoration));
            string? restoredText=Field<RetellingResult?>(form,"retellingResult")?.Text;int restoredRows=Field<DataGridView>(form,"significanceWeights").Rows.Count;
            assert(restoredText=="Первый plan 25"&&restoredRows==0,$"Old method published after a method change; method={Field<ComboBox>(form,"retellingMethod").SelectedIndex}, text={restoredText??"<null>"}, rows={restoredRows}, summary={Field<Label>(form,"retellingSummary").Text}, context={SynchronizationContext.Current?.GetType().Name??"<null>"}");
            old=Call(form,"RestoreRetellingAsync");Field<ComboBox>(form,"retellingMode").SelectedIndex=1;
            Pump(Task.WhenAll(old,form.ViewRestoration));
            assert(Field<RetellingResult?>(form,"retellingResult")?.Text=="Первый plan 50","Old mode published after a mode change");
            old=Call(form,"RestoreKinshipView",form.LoadedBook!);form.SelectPreviewProvider("GPT API");
            Pump(Task.WhenAll(old,form.ViewRestoration));
            assert(form.LlmProvider=="GPT API"&&form.ReadyForRetelling&&Field<RetellingResult?>(form,"retellingResult")==null,"Old model's retelling was published for the new provider");
            form.SelectPreviewProvider("LM Studio");Pump(form.ViewRestoration);
            old=Call(form,"RestoreKinshipView",form.LoadedBook!);
            Pump(Task.WhenAll(old,form.LoadBookAsync(second.Path,true)));
            assert(form.LoadedBook?.Title=="Второй"&&Field<RetellingResult?>(form,"retellingResult")?.Text=="Второй plan 50","Old book published after another book was loaded");
            form.Show();Pump(Task.CompletedTask);old=Call(form,"RestoreKinshipView",form.LoadedBook!);form.Close();Pump(old);
            assert(form.IsDisposed,"Form did not close during saved-view restoration");
        }));
        await test("saved_book_rejects_missing_fields_and_invalid_addresses_before_publication",()=>OnUi(data,form=>{
            Pump(form.LoadBookAsync(first.Path,true));var original=form.LoadedBook;
            string path=Path.Combine(data,"malformed","book.json");
            foreach(var value in new object[]{new{},first.Book with{Notes=null!},first.Book with{Paragraphs=[new(0,int.MaxValue,"",false,false)]}}){
                ResultStore.Text(path,JsonSerializer.Serialize(value));Pump(form.LoadBookAsync(path,true));
                assert(ReferenceEquals(form.LoadedBook,original)&&Field<Label>(form,"bookStatus").Text.StartsWith("Не удалось прочитать книгу"),"Malformed book reached UI publication");
            }
        }));
        await test("retelling_start_waits_for_restore_and_rechecks_readiness",()=>OnUi(data,form=>{
            Pump(form.LoadBookAsync(first.Path,true));
            var restoring=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            typeof(BookSettingsForm).GetProperty("ViewRestoration",Private)!.SetValue(form,restoring.Task);
            var start=Call(form,"CreateRetelling");
            assert(!start.IsCompleted&&!Field<bool>(form,"retellingRunning"),"A queued click started processing before restored revision state was available");
            typeof(BookSettingsForm).GetField("eventGraph",Private)!.SetValue(form,null);
            restoring.SetResult();Pump(start);
            assert(!Field<bool>(form,"retellingRunning")&&!form.ReadyForRetelling,"Processing used stale readiness after awaiting restoration");
        }));
        await test("damaged_blocks_do_not_leave_the_previous_books_index",()=>OnUi(data,form=>{
            Pump(form.LoadBookAsync(first.Path,true));
            string path=Path.Combine(second.Folder,LogicalBlocks.FileName),original=ResultStore.ReadText(path);
            try{
                ResultStore.Text(path,"{");Pump(form.LoadBookAsync(second.Path,true));
                var index=Field<BookTextIndex?>(form,"textIndex");
                assert(form.LoadedBook?.Title=="Второй"&&index?.BookId==TextIndex.For(second.Book).BookId,"Previous book's addresses remained visible after a block read failure");
                assert(Field<LogicalBlockIndex?>(form,"logicalIndex")==null&&Field<DataGridView>(form,"blocksGrid").Rows.Count==0,"Previous book's logical blocks remained visible");
            }finally{ResultStore.Text(path,original);}
        }));
    }

    static (string Path,string Folder,BookDocument Book) Fixture(string data,string title)
    {
        var structure=BookStructure.FromText(string.Join('\n',Enumerable.Range(0,400).Select(i=>$"{title}, абзац {i}. Продолжение истории.")));
        var book=new BookDocument("fixture.txt",title,"Автор",structure.Text,"",structure.Paragraphs,structure.Boundaries,
            [new(structure.Paragraphs[0].Start,structure.Paragraphs[0].End,"p",[])]);
        string folder=ResultStore.SaveBook(data,book),id=TextIndex.For(book).BookId;
        string chunks=Path.Combine(folder,"chunks","fixture");
        var chunk=new TextChunk(1,0,book.Text.Length,book.Text.Length,"test",null,book.Text,[]);
        ResultStore.Write(Path.Combine(chunks,"chunk-00001.json"),chunk);ResultStore.Write(Path.Combine(folder,"latest-chunks.json"),new{Folder=chunks});
        var people=new KinshipGraph(KinshipAnalysis.Version,id,"fixture","LM Studio",Model,KinshipAnalysis.ChunkHash([chunk]),1,1,true,[],[],[]){ImportanceFinal=true};
        string peopleFolder=KinshipAnalysis.Folder(chunks,KinshipDictionary.LoadDefault(),"LM Studio",Model);
        ResultStore.Write(Path.Combine(peopleFolder,"relations.json"),people);ResultStore.Write(Path.Combine(chunks,"latest-kinship.json"),new{Folder=peopleFolder});
        var events=new EventGraph(EventProtocol.Version,id,EventAnalysis.Fingerprint(people),people.ChunkHash,1,1,true,[],[],[],[],[],[],[],[]);
        string eventsFolder=EventAnalysis.Folder(chunks,people,"LM Studio",Model);
        ResultStore.Write(Path.Combine(eventsFolder,"events.json"),events);ResultStore.Write(Path.Combine(eventsFolder,"run-info.json"),new{provider="LM Studio",model=Model});
        ResultStore.Write(Path.Combine(chunks,"latest-events.json"),new{Folder=eventsFolder});
        var stages=LibraryCatalog.DescribeStages(chunks,people,eventsFolder,"LM Studio",Model);
        foreach(bool significance in new[]{false,true}){
            string version=significance?SignificanceProtocol.Version:RetellingProtocol.Version;
            string fingerprint=RetellingAnalysis.Fingerprint(people,events,version);
            string run=significance?SignificanceRetelling.Folder(chunks,people,events,"LM Studio",Model,stages):RetellingAnalysis.Folder(chunks,people,events,"LM Studio",Model,stages);
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{Version=version,Fingerprint=fingerprint,provider="LM Studio",model=Model,Stages=stages});
            foreach(string mode in new[]{"25","50"}){
                var part=new RetellingPart("p1","Фрагмент",100,[new(title+" "+(significance?"significance":"plan")+" "+mode,[])],[],true){IntegrityVerified=true};
                var result=new RetellingResult(version,id,fingerprint,mode,book.Text.Length,100,1,1,true,[part],[],[],[]){Integrity=new(true,true,1,1,[],[],[])};
                ResultStore.Text(Path.Combine(run,mode,"result.json"),JsonSerializer.Serialize(result,ResultStore.Json));
                if (!significance)
                {
                    // Сжатый маршрут открывает собственный указатель издания. Рядом лежит
                    // старый результат с тем же процентом, чтобы поймать смешение маршрутов.
                    var scene = new SceneRunSelection(folder,mode,false,true,Model,"").Select(Model);
                    var compact = result with { Version = SceneRetelling.Version };
                    ResultStore.Write(Path.Combine(scene,mode,"result.json"),compact);
                    ResultStore.Write(Path.Combine(run,mode,"result.json"),result with { Parts = [part with
                        { Paragraphs = [new("Архивный полный план",[])] }] });
                }
                if(significance)ResultStore.Write(Path.Combine(run,mode,"selection.json"),new SignificancePlan(mode,100,100,["o1"],[],[new(1,[],5,"Основание",200,100)],[]));
            }
            if(significance){
                ResultStore.Write(Path.Combine(run,"objects.json"),new SignificanceObject[]{new("o1","event","Событие",[],[])});
                ResultStore.Write(Path.Combine(run,"ratings.json"),new SignificanceRating[]{new("o1",5,"Основание",false,[])});
                ResultStore.Write(Path.Combine(run,"citations.json"),Array.Empty<KinshipCitation>());
            }
        }
        return(Path.Combine(folder,"book.json"),folder,book);
    }
    sealed class CatalogHandler:HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Requests++;
            if(request.Method!=HttpMethod.Get||request.RequestUri?.AbsoluteUri!="http://127.0.0.1:1234/api/v1/models")
                throw new Exception("Unexpected HTTP request during saved-view checks: "+request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(
                JsonSerializer.Serialize(new{models=new[]{new{key=Model,type="llm",display_name=Model}}}),Encoding.UTF8,"application/json")});
        }
    }
}
