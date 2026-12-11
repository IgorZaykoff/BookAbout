// Сценарий приёмки объединяет этапы обработки. Для результата проверяются сохранённые материалы и
// признаки готовности, доступные вызывающему коду.

using BookForm;
using System.Reflection;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using RetellsMello.Fb2Reader.TwoPages;

static class AcceptanceChecks
{
    public static async Task Run(string reportRoot,string inputs,string keyFile,string dataRoot,bool training=false,string trainingMode="about",string? profilePath=null,string method="significance")
    {
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",Path.GetFullPath(dataRoot));
        var files=File.Exists(inputs)?ResultStore.Read<string[]>(inputs):Directory.GetFiles(inputs,"*.fb2",SearchOption.AllDirectories).OrderBy(p=>new FileInfo(p).Length).ToArray();
        if(!training&&files.Length!=3)throw new InvalidDataException("Expected exactly three FB2 books.");
        if(files.Length==0)throw new InvalidDataException("No FB2 inputs found.");
        if(!RetellingProtocol.Modes.Contains(trainingMode))throw new InvalidDataException("Unknown experiment mode");
        if(method is not ("plan" or "significance"))throw new InvalidDataException("Unknown experiment method");
        var profile=profilePath==null?StageModels.Defaults():ResultStore.Read<StageModelProfile>(profilePath);profile.Validate();
        if(profilePath!=null&&profile.Stages.Values.Any(c=>c.Provider!="LM Studio"&&(c.Provider!="GPT API"||c.Model!=StageModels.Luna)))throw new InvalidDataException("Experiment permits only local models and Luna");
        using(var http=new HttpClient{Timeout=TimeSpan.FromSeconds(25)}){
            var catalog=new ModelCatalog(http);var local=await catalog.LmStudio(default);
            foreach(var choice in profile.Stages.Values.Distinct().Where(c=>c.Provider=="LM Studio"))StageModels.Resolve(choice.Model,local.Language);
            var remote=await catalog.OpenAi(File.ReadAllText(keyFile).Trim(),default);
            foreach(var choice in profile.Stages.Values.Distinct().Where(c=>c.Provider=="GPT API"))if(!remote.Any(m=>m.Id==choice.Model))throw new InvalidDataException("Model not available: "+choice.Model);
        }
        var records=File.Exists(Path.Combine(reportRoot,"results.json"))?JsonSerializer.Deserialize<List<object>>(File.ReadAllText(Path.Combine(reportRoot,"results.json")))!:new List<object>();var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            Application.SetHighDpiMode(HighDpiMode.SystemAware);Application.EnableVisualStyles();
            using var form=new BookSettingsForm(false);form.Text=training?"BookAbout — тестирование Tren":"BookAbout — сквозной тест трёх книг";
            Exception? uiFailure=null; Application.ThreadException+=(_,e)=>{uiFailure=e.Exception;AppLog.Write("acceptance.ui.exception",error:e.Exception);ResultStore.Write(Path.Combine(reportRoot,"ui-exception.json"),new{Utc=DateTime.UtcNow,Error=AppLog.Redact(e.Exception.ToString())}); if(typeof(BookSettingsForm).GetField("chunkCancellation",BindingFlags.Instance|BindingFlags.NonPublic)?.GetValue(form) is CancellationTokenSource stop)stop.Cancel();};
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,flags)!.GetValue(form)!;
            void Set(string name,object value)=>typeof(BookSettingsForm).GetField(name,flags)!.SetValue(form,value);
            async Task Call(string name){var value=typeof(BookSettingsForm).GetMethod(name,flags)!.Invoke(form,null);if(value is Task t)await t;if(uiFailure!=null)throw new InvalidOperationException("UI callback failed",uiFailure);}
            void Write(string phase,string status){var row=new{Utc=DateTime.UtcNow,Book=form.LoadedBook?.Title,Phase=phase,Status=AppLog.Redact(status)};ResultStore.Write(Path.Combine(reportRoot,"live-status.json"),row);Console.WriteLine(JsonSerializer.Serialize(row));}
            string phase="preflight";int beats=0;using var timer=new System.Windows.Forms.Timer{Interval=30000};timer.Tick+=(_,_)=>{beats++;Write(phase,Field<TextBox>("chunkStatus").Text);};
            form.Shown+=async(_,_)=>{try{
                Field<TextBox>("apiKey").Text=File.ReadAllText(keyFile).Trim();Set("stageProfile",profile);await Call("PaintStageModels");
                var embed=Field<ComboBox>("embeddingModel");embed.Items.Add(new ModelOption("text-embedding-qwen3-embedding-8b","Qwen3 Embedding 8B"));embed.SelectedIndex=0;
                ResultStore.Write(Path.Combine(reportRoot,"profile.json"),profile);timer.Start();
                foreach(string file in files){
                    phase="import";var clock=Stopwatch.StartNew();string originalHash=ResultStore.Hash(File.ReadAllText(file));await form.LoadBookAsync(file);var book=form.LoadedBook??throw new Exception("Import failed: "+Field<Label>("bookStatus").Text);if(!Path.GetFullPath(book.Path).Equals(Path.GetFullPath(file),StringComparison.OrdinalIgnoreCase))throw new Exception("Import retained the previous book");Write(phase,"Loaded "+book.Text.Length+" characters");
                    if(training){
                        Field<TabControl>("mainTabs").SelectedTab=Field<TabPage>("workPage");form.Activate();
                        Field<ComboBox>("retellingMethod").SelectedIndex=method=="plan"?0:1;await form.ViewRestoration;
                        var modeBox=Field<ComboBox>("retellingMode");modeBox.SelectedIndex=Array.IndexOf(RetellingProtocol.Modes,trainingMode);await form.ViewRestoration;
                        phase="pipeline";var launch=Field<Button>("createRetelling");int previous=form.PipelineRunNumber;
                        if(!launch.Enabled||!launch.Visible)throw new InvalidOperationException("Pipeline launch unavailable after import");
                        launch.PerformClick();
                        await form.PipelineExecution;
                        if(form.PipelineRunNumber!=previous+1)throw new InvalidOperationException("Pipeline button did not start a new execution");
                        // The experiment is authorized to exercise the same bounded repair
                        // action a user sees, without restarting analysis or hiding findings.
                        if(!form.PipelineSucceeded&&LiteraryAbout.CanRevise(Field<RetellingResult?>("retellingResult"))){
                            ResultStore.Write(Path.Combine(reportRoot,"findings",ResultStore.BookId(book)+"-"+trainingMode+".json"),Field<RetellingResult>("retellingResult"));
                            Write("repair", "Invoking one explicit saved-text correction after material findings");
                            launch.PerformClick();await form.PipelineExecution;
                        }
                        if(!form.PipelineSucceeded)throw new InvalidDataException("Unified pipeline failed: "+Field<TextBox>("chunkStatus").Text);
                    }
                    phase="preparation";string? chunks=Field<string?>("resultsFolder");
                    if(!training&&(chunks==null||Chunking.LoadChunks(chunks,book).LastOrDefault()?.End!=book.Text.Length))await Call("BuildChunksAsync");
                    chunks=Field<string?>("resultsFolder");if(chunks==null||string.Concat(Chunking.LoadChunks(chunks,book).Select(c=>c.Text))!=book.Text)throw new Exception("Preparation failed: "+Field<TextBox>("chunkStatus").Text);
                    Write(phase,"Complete; source covered exactly");
                    phase="characters";if(!training&&Field<KinshipGraph?>("kinshipGraph") is not {Complete:true,ImportanceFinal:true})await Call("FindKinshipAsync");
                    if(Field<KinshipGraph?>("kinshipGraph") is not {Complete:true,ImportanceFinal:true})throw new Exception("Characters failed: "+Field<TextBox>("chunkStatus").Text);Write(phase,"Complete");
                    phase="events";if(!training&&Field<EventGraph?>("eventGraph") is not {Complete:true,Understanding.Complete:true})await Call("FindEvents");
                    if(Field<EventGraph?>("eventGraph") is not {Complete:true,Understanding.Complete:true})throw new Exception("Events failed: "+Field<TextBox>("chunkStatus").Text);Write(phase,"Complete");
                    foreach(string mode in (training?new[]{trainingMode}:new[]{"about","25","75"})){
                        phase=mode;var selector=Field<ComboBox>("retellingMode");selector.SelectedIndex=Array.IndexOf(RetellingProtocol.Modes,mode);await form.ViewRestoration;
                        if(!training&&!ResultReadiness.Ready(Field<RetellingResult?>("retellingResult")))await Call("CreateRetelling");
                        var result=Field<RetellingResult?>("retellingResult")??throw new Exception("Retelling result missing: "+mode);
                        if(!ResultReadiness.Ready(result))throw new Exception("Retelling "+mode+" incomplete: "+Field<TextBox>("chunkStatus").Text);
                        // Literary recommendations have advisory length; percentage retellings have a measurable volume contract.
                        if(mode!="about"&&!RetellingProtocol.InRange(mode,result!.Actual,result.Target))throw new Exception("Output length outside tolerance: "+mode);
                        string expectedMethod=method=="plan"?"retelling":"retelling-significance";
                        string actualFolder=Field<string>("retellingFolder");
                        if(!actualFolder.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Contains(expectedMethod))throw new InvalidDataException("Selected method was not used");
                        await form.RefreshLibraryAsync();var library=LibraryCatalog.LoadIndex(dataRoot);var entry=library.Variants.Where(v=>v.BookId==result.BookId&&v.Mode==mode&&v.Method==expectedMethod&&Path.GetFullPath(Path.Combine(dataRoot,v.RunFolder)).Equals(Path.GetFullPath(actualFolder),StringComparison.OrdinalIgnoreCase)&&v.Status=="Готов").OrderByDescending(v=>v.UpdatedUtc).First();
                        var package=Fb2Export.Ensure(dataRoot,entry);var map=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);if(map.Links.Any(l=>l.SourceIds.Length==0))throw new Exception("Missing source links: "+mode);
                        await form.OpenReaderAsync(library.Books.Single(b=>b.Id==result.BookId),entry);var windows=Field<List<MainWindow>>("readerWindows");var view=windows.Single();await Task.Delay(250);
                        var link=map.Links[map.Links.Length/2];if(!view.NavigateToAnchor(ReaderSide.Right,link.ThesisId))throw new Exception("Missing reader anchor");await Task.Delay(250);
                        if(!link.SourceIds.Contains(view.LastSynchronizationTarget))throw new Exception("Reader synchronization failed");
                        if(!view.NavigateToAnchor(ReaderSide.Left,link.SourceIds[0]))throw new Exception("Reverse reader anchor missing");await Task.Delay(250);
                        if(view.LastSynchronizationTarget==null)throw new Exception("Reverse synchronization failed");view.Close();
                        string exportFolder=Path.Combine(reportRoot,"results",Path.GetFileNameWithoutExtension(file));Directory.CreateDirectory(exportFolder);File.Copy(package.RetellingPath,Path.Combine(exportFolder,mode+".fb2"),true);File.Copy(Path.Combine(Field<string>("retellingFolder"),mode,"retelling.txt"),Path.Combine(exportFolder,mode+".txt"),true);
                        records.RemoveAll(row=>{var saved=JsonSerializer.SerializeToElement(row);return saved.GetProperty("BookId").GetString()==result.BookId&&saved.GetProperty("Mode").GetString()==mode;});
                        records.Add(new{book.Title,BookId=result.BookId,Mode=mode,OriginalCharacters=book.Text.Length,Characters=result.Actual,Target=result.Target,Percent=100d*result.Actual/book.Text.Length,Ready=true,ReaderVerified=true,Seconds=clock.Elapsed.TotalSeconds,SourceUnchanged=originalHash==ResultStore.Hash(File.ReadAllText(file)),Package=package});ResultStore.Write(Path.Combine(reportRoot,"results.json"),records);Write(mode,"Ready and verified");
                        // A requested pause takes effect only after the current output and reader checks finish.
                        if(File.Exists(Path.Combine(reportRoot,"pause.request"))){timer.Stop();Write("paused","Paused between completed outputs; no generation interrupted");done.SetResult();return;}
                    }
                }
                timer.Stop();Write("complete",files.Length+" books verified; UI heartbeats="+beats);done.SetResult();
            }catch(Exception e){timer.Stop();Write("failed:"+phase,e.ToString());ResultStore.Write(Path.Combine(reportRoot,"failure.json"),new{Phase=phase,Error=AppLog.Redact(e.ToString()),Utc=DateTime.UtcNow});done.SetException(e);}finally{form.Close();}};
            Application.Run(form);
        });thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task;
    }
}
