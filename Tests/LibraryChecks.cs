// Создаёт библиотеку с несколькими методами и редакциями. Повторное открытие проверяет, что после
// публикации новой версии старая остаётся читаемой.

using BookForm;
using System.Reflection;
using System.Text.Json;

static class LibraryChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string data=Path.Combine(root,"library-data");
        BookDocument Book(string title,string text){var structure=BookStructure.FromText(text);return new(Path.Combine(root,"original.fb2"),title,"Автор",text,"",structure.Paragraphs,structure.Boundaries);}
        var first=Book("Одна книга","Анна пришла домой. Борис её ждал.\n");var second=Book("Другая книга","Вечером пошёл снег.\n");
        string firstFolder=ResultStore.SaveBook(data,first),secondFolder=ResultStore.SaveBook(data,second);
        string chunk=Path.Combine(firstFolder,"chunks","fixture");ResultStore.Write(Path.Combine(chunk,"manifest.json"),new ChunkManifest(ResultStore.BookId(first),new(),"embedding",Chunking.Version));
        ResultStore.Write(Path.Combine(chunk,"chunk-00001.json"),new TextChunk(1,0,first.Text.Length,first.Text.Length,"test",null,first.Text,[]));
        LibraryStage[] stages=[new("characters","Герои и связи","LM Studio","local"),new("events","События","GPT API","event-model"),new("writing","Написание","GPT API","writer"),new("verification","Проверка","GPT API","checker")];
        RetellingResult Result(BookDocument book,string text,bool complete=true)=>new(LiteraryAbout.Version,ResultStore.BookId(book),"fixture","about",book.Text.Length,5500,1,1,complete,
            [new("p","",5500,[new(text,["source"]){IntegrityChecked=complete}],[],complete){IntegrityVerified=complete}],[],[],[]){Integrity=complete?new(true,true,1,1,[],[],[]):null,IntegrityPolicy=LiteraryAbout.IntegrityPolicy};
        string Save(string run,string method,LibraryStage[] plan,RetellingResult result){string folder=Path.Combine(chunk,method,run);ResultStore.Write(Path.Combine(folder,"run-info.json"),new{Version="fixture",result.BookId,result.Fingerprint,provider="GPT API",model="writer",Stages=plan});string path=Path.Combine(folder,"about","result.json");ResultStore.Write(path,result);return path;}
        string published=Save("one","retelling",stages,Result(first,"Первый сохранённый рассказ."));
        await test("library_imports_books_all_methods_and_stage_models",()=>{
            Save("two","retelling-significance",stages,Result(first,"Другой метод."));
            var index=LibraryCatalog.Scan(data);assert(index.Books.Length==2&&index.Variants.Count(v=>v.BookId==ResultStore.BookId(first)&&v.Mode=="about")==2,"Books or methods collapsed");
            assert(index.Variants.Where(v=>v.Mode=="about").All(v=>v.Stages.Length==4&&v.Stages[0].Model=="local"&&v.Stages[^1].Model=="checker"),"Mixed-stage models replaced by final model");
            assert(index.Variants.Any(v=>v.Method=="chunks"&&v.Status=="Этап завершён"),"Completed preprocessing hidden");return Task.CompletedTask;
        });
        await test("library_preserves_old_text_after_overwrite_and_restart",()=>{
            var old=LibraryCatalog.Scan(data).Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,published));
            ResultStore.Write(published,Result(first,"Новая редакция рассказа."));
            var index=LibraryCatalog.Scan(data);assert(index.Variants.Count(v=>v.Method=="retelling")==2,"Old revision disappeared");
            assert(LibraryCatalog.OpenResult(data,old).Text=="Первый сохранённый рассказ.","Old entry points at overwritten live result");
            string history=Path.Combine(Path.GetDirectoryName(published)!,"history","older-verdict.json");
            var stale=Result(first,"Новая редакция рассказа.") with{Complete=false,Integrity=new(true,false,1,1,[],[],[])};
            ResultStore.Write(history,stale);var rescanned=LibraryCatalog.Scan(data);
            assert(rescanned.Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,published)&&LibraryCatalog.OpenResult(data,v).Text=="Новая редакция рассказа.").Status=="Готов","History replaced current verification");
            assert(ResultStore.Read<BookDocument>(Path.Combine(firstFolder,"book.json")).Text==first.Text,"Saved source lost");return Task.CompletedTask;
        });
        await test("library_mixed_recipe_gets_independent_folder_and_identity",()=>{
            string original=Path.GetDirectoryName(Path.GetDirectoryName(published))!;
            var changed=stages.Select(s=>s.Key=="verification"?s with{Model="another-checker"}:s).ToArray();
            string other=LibraryCatalog.SelectRunFolder(original,changed);
            assert(other!=original&&LibraryCatalog.SelectRunFolder(original,stages)==original,"Different checker overwrites same recipe");
            using(var metadata=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(original,"run-info.json"))))assert(!LibraryCatalog.MatchesStages(metadata.RootElement,changed)&&LibraryCatalog.MatchesStages(metadata.RootElement,stages),"Wrong stage recipe restored");
            Save(Path.GetFileName(other),"retelling",changed,Result(first,"Новая редакция рассказа."));
            var index=LibraryCatalog.Scan(data);assert(index.Variants.Any(v=>v.Stages.Any(s=>s.Model=="another-checker"))&&index.Variants.Any(v=>v.Stages.Any(s=>s.Model=="checker")),"Per-stage recipes merged");return Task.CompletedTask;
        });
        await test("library_partial_result_is_not_ready_and_pending_row_is_replaced",()=>{
            string p=Save("partial","retelling",stages,Result(first,"Черновик",false));var before=LibraryCatalog.Scan(data);
            var pending=before.Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,p));assert(pending.Status=="Черновик"&&pending.SnapshotFile=="","Draft promoted to complete");
            ResultStore.Write(p,Result(first,"Готовый текст"));var after=LibraryCatalog.Scan(data);assert(!after.Variants.Any(v=>v.Id==pending.Id)&&after.Variants.Count(v=>v.ResultFile==Path.GetRelativePath(data,p))==1,"Obsolete pending row retained");return Task.CompletedTask;
        });
        await test("library_legacy_unknown_models_and_path_containment",()=>{
            string p=Save("legacy","retelling",[],Result(first,"Прежний текст"));var v=LibraryCatalog.Scan(data).Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,p));
            assert(v.Stages.Single(s=>s.Key=="events").Model=="","Unknown upstream model invented");
            try{LibraryCatalog.Resolve(data,"../outside.json");throw new Exception("Unsafe path accepted");}catch(InvalidDataException){}return Task.CompletedTask;
        });
        await test("library_legacy_text_keeps_models_after_event_understanding_upgrade",()=>{
            string archiveRoot=Path.Combine(root,"library-event-history"),bookFolder=ResultStore.SaveBook(archiveRoot,first);
            string chunksFolder=Path.Combine(bookFolder,"chunks","history-fixture"),eventFolder=Path.Combine(chunksFolder,"events","event-run");
            var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(first),"dict","LM Studio","character-model","chunk",1,1,true,[],[],[]){ImportanceFinal=true};
            var old=new EventGraph(EventProtocol.Version,people.BookId,EventAnalysis.Fingerprint(people),people.ChunkHash,1,1,true,[],[],[],[],[],[],[],[]);
            ResultStore.Write(Path.Combine(eventFolder,"characters.json"),people);
            ResultStore.Write(Path.Combine(eventFolder,"run-info.json"),new{provider="GPT API",model="event-model"});
            ResultStore.Write(Path.Combine(eventFolder,"events.json"),old with{Understanding=new(EventUnderstandingProtocol.Policy,"hash",true,"Новая общая картина",[],[],[],["work"])});
            ResultStore.Text(Path.Combine(eventFolder,"history","events-000-broken.json"),"not json");
            ResultStore.Text(Path.Combine(eventFolder,"history","unrelated.json"),"not an event graph");
            ResultStore.Write(Path.Combine(eventFolder,"history","events-saved.json"),old);
            ResultStore.Write(Path.Combine(eventFolder,"history","events-duplicate.json"),old);
            var result=Result(first,"Прежний готовый рассказ") with{Fingerprint=RetellingAnalysis.Fingerprint(people,old,LiteraryAbout.Version)};
            string run=Path.Combine(chunksFolder,"retelling","legacy-run"),path=Path.Combine(run,"about","result.json");
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{result.Version,result.Fingerprint,provider="GPT API",model="writer"});ResultStore.Write(path,result);
            var index=LibraryCatalog.Scan(archiveRoot);var variant=index.Variants.Single(v=>v.ResultFile==Path.GetRelativePath(archiveRoot,path));
            assert(variant.Stages.Single(s=>s.Key=="characters").Model=="character-model"&&variant.Stages.Single(s=>s.Key=="events").Model=="event-model","Archived graph provenance lost or duplicate snapshots treated as different runs");
            assert(LibraryCatalog.OpenResult(archiveRoot,variant).Text==result.Text&&index.Variants.Count(v=>v.Mode=="about")==1,"Upgrade lost or duplicated the saved text");
            return Task.CompletedTask;
        });
        await test("library_top_level_tab_master_detail_and_preview",async()=>{
            string runFolder=Path.GetDirectoryName(Path.GetDirectoryName(published))!;
            const string shortText = "Краткий пересказ сюжета.";
            ResultStore.Write(Path.Combine(runFolder,"25","result.json"),Result(first,shortText) with{Mode="25",Version=RetellingProtocol.Version,Target=shortText.Length});
            string draft = Save("ui-draft","retelling",stages,Result(first,"Сохранённый текст с замечаниями.") with {
                Complete = false, Integrity = new(true,false,1,1,[],[],[])
            });
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
            Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);
            var thread=new Thread(()=>{
                using var form=new BookSettingsForm(false);form.ShowInTaskbar=false;form.StartPosition=FormStartPosition.Manual;form.Location=new(-20000,-20000);
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
                form.Shown+=async(_,_)=>{try{
                    await form.RefreshLibraryAsync();var tabs=Field<TabControl>("mainTabs");tabs.SelectedTab=Field<TabPage>("libraryPage");
                    for(int i=0;i<500&&Field<bool>("refreshingLibrary");i++)await Task.Delay(10);
                    assert(!Field<bool>("refreshingLibrary"),"Opening the library did not finish refreshing");
                    var books=Field<DataGridView>("libraryBooks");var variants=Field<DataGridView>("libraryVariants");
                    var about=Field<RichTextBox>("libraryAboutText");
                    DataGridViewRow BookRow(BookDocument book)=>books.Rows.Cast<DataGridViewRow>().Single(r=>(r.Tag as LibraryBook)?.Id==ResultStore.BookId(book));
                    DataGridViewRow VariantRow(Func<LibraryVariant,bool> match)=>variants.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag is LibraryVariant v&&match(v));
                    async Task ShowsAbout(string expected,string message){await form.RefreshLibraryAboutAsync();assert(about.Text==expected,message);}
                    assert(tabs.Parent==form&&tabs.TabPages.Contains(Field<TabPage>("libraryPage"))&&books.Rows.Count==2,"Library is not a separate top-level tab");
                    assert(Field<Button>("libraryDeleteBook").Text=="Удалить книгу со всеми вариантами"&&Field<Button>("libraryDeleteVariant").Text=="Удалить вариант","Delete buttons missing");
                    assert(about.ReadOnly&&about.Height>=250&&about.Width>=280,"Library has no large read-only about field");
                    books.CurrentCell=BookRow(first).Cells[0];
                    assert(variants.Rows.Count>1&&variants.Rows.Cast<DataGridViewRow>().All(r=>(r.Tag as LibraryVariant)?.BookId==ResultStore.BookId(first)),"Detail is not filtered by selected book");
                    foreach(string text in new[]{"Первый сохранённый рассказ.","Новая редакция рассказа."}){
                        variants.CurrentCell=VariantRow(v=>v.ResultFile==Path.GetRelativePath(data,published)&&LibraryCatalog.OpenResult(data,v).Text==text).Cells[0];
                        await ShowsAbout(text,"Selecting an about revision displayed another snapshot");
                    }
                    variants.CurrentCell=VariantRow(v=>v.Mode=="25").Cells[0];await ShowsAbout("Новая редакция рассказа.","A non-about variant hid its run's saved about text");
                    assert(variants.Rows.Cast<DataGridViewRow>().All(r => ((LibraryVariant)r.Tag!).Status == "Готов")
                        && File.Exists(draft) && LibraryCatalog.LoadIndex(data).Variants.Any(v => v.Status == "Есть замечания"),
                        "Drafts were shown or removed from the library index");
                    var check = variants.Columns[variants.Columns.Count - 1];
                    assert(check is DataGridViewCheckBoxColumn && !check.ReadOnly, "Export checkbox missing");
                    VariantRow(v => v.Mode == "25").Cells[check.Index].Value = true;
                    string exportedPath = Path.Combine(root, "library-export.fb2");
                    await form.ExportLibraryBookAsync(exportedPath);
                    var exported = System.Xml.Linq.XDocument.Load(exportedPath);
                    assert(exported.Root!.Value.Contains(shortText) && !exported.Root.Value.Contains("Первый сохранённый рассказ.")
                        && !exported.Root.Value.Contains("Сохранённый текст с замечаниями."), "UI export ignored the selected checkbox");
                    Save("ui-published","retelling-significance",stages,Result(first,"Новый завершённый рассказ в библиотеке."));
                    await form.RefreshLibraryAsync();
                    assert(VariantRow(v => v.Mode == "25").Cells[check.Index].Value is true, "Refresh cleared export selection");
                    variants.CurrentCell = VariantRow(v => v.Mode == "about" && LibraryCatalog.OpenResult(data, v).Text == "Новый завершённый рассказ в библиотеке.").Cells[0];
                    await ShowsAbout("Новый завершённый рассказ в библиотеке.","A newly completed about result did not appear after refresh");
                    variants.CurrentCell=VariantRow(v=>v.ResultFile==Path.GetRelativePath(data,published)&&LibraryCatalog.OpenResult(data,v).Text=="Первый сохранённый рассказ.").Cells[0];
                    Task pendingAbout=form.RefreshLibraryAboutAsync();
                    books.CurrentCell=BookRow(second).Cells[0];
                    assert(about.Text==""&&variants.Rows.Count==0&&!Field<Button>("libraryOpenText").Enabled,"An empty book retains another book's text or variations");
                    await pendingAbout;await ShowsAbout("","A previous book's asynchronous read populated the empty book");
                    books.CurrentCell=BookRow(first).Cells[0];
                    Field<Button>("browse").Enabled=false;form.ShowLibraryBooks();assert(!Field<Button>("libraryDeleteBook").Enabled&&!Field<Button>("libraryDeleteVariant").Enabled,"Delete enabled while a book is loading");Field<Button>("browse").Enabled=true;form.ShowLibraryBooks();
                    await form.RefreshLibraryAboutAsync();
                    using var bitmap=new Bitmap(form.Width,form.Height);form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,form.Size));bitmap.Save(Path.Combine(root,"library-preview.png"));
                    tabs.SelectedTab=Field<TabPage>("preparationPage");Application.DoEvents();
                    assert(Field<TextBox>("bookPath").Parent!.Width>Field<TabPage>("preparationPage").Width*0.9,"Preparation controls no longer use available width");
                    using var work=new Bitmap(form.Width,form.Height);form.DrawToBitmap(work,new Rectangle(Point.Empty,form.Size));work.Save(Path.Combine(root,"work-preview.png"));
                    await form.LoadBookAsync(Path.Combine(firstFolder,"book.json"),true);assert(form.LoadedBook?.Text==first.Text,"Library book cannot open without the original file");form.ClearDeletedLibraryBook();assert(form.LoadedBook==null&&form.BookPath==""&&Field<DataGridView>("paragraphGrid").Rows.Count==0,"Deleted book remains loaded");done.SetResult();
                }catch(Exception e){done.SetException(e);}finally{form.Close();}};
                Application.Run(form);
            });thread.SetApartmentState(ApartmentState.STA);thread.Start();
            try{await done.Task;}finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}
        });
        await test("library_delete_variant_preserves_other_revisions_and_shared_snapshot",()=>{
            var before=LibraryCatalog.Scan(data);var target=before.Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,published)&&LibraryCatalog.OpenResult(data,v).Text=="Новая редакция рассказа.");
            var others=before.Variants.Where(v=>v.Id!=target.Id).Select(v=>v.Id).ToHashSet();string snapshot=LibraryCatalog.Resolve(data,target.SnapshotFile);
            assert(before.Variants.Count(v=>v.SnapshotFile==target.SnapshotFile)>1,"Fixture lacks shared snapshot");
            LibraryCatalog.DeleteVariant(data,target.Id);var after=LibraryCatalog.Scan(data);
            assert(!after.Variants.Any(v=>v.Id==target.Id)&&after.Variants.Select(v=>v.Id).ToHashSet().SetEquals(others),"Deletion affected other variants or resurrected history");
            assert(!File.Exists(published)&&File.Exists(snapshot),"Current file not removed or shared saved text removed");
            assert(after.Variants.Where(v=>v.ResultFile.Length>0).All(v=>LibraryCatalog.OpenResult(data,v).Text.Length>0),"Another revision became unreadable");return Task.CompletedTask;
        });
        await test("library_delete_stage_preserves_shared_analysis_and_stays_removed",()=>{
            var stage=LibraryCatalog.Scan(data).Variants.Single(v=>v.Method=="chunks");LibraryCatalog.DeleteVariant(data,stage.Id);
            assert(!LibraryCatalog.Scan(data).Variants.Any(v=>v.Id==stage.Id),"Stage reappeared after refresh");
            assert(File.Exists(Path.Combine(chunk,"chunk-00001.json")),"Analysis shared by other variants was removed");return Task.CompletedTask;
        });
        await test("library_delete_refuses_busy_processing_and_unsafe_paths",()=>{
            var index=LibraryCatalog.Scan(data);var b=index.Books.Single(b=>b.Id==ResultStore.BookId(first));var v=index.Variants.First(v=>v.BookId==b.Id);
            using(var guard=new FileStream(Path.Combine(data,"processing.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
                try{LibraryCatalog.DeleteVariant(data,v.Id);throw new Exception("Deleted during processing");}catch(IOException){}
                try{LibraryCatalog.DeleteBook(data,b);throw new Exception("Deleted book during processing");}catch(IOException){}
            }
            try{LibraryCatalog.DeleteBook(data,b with{Folder="../outside"});throw new Exception("Unsafe book folder accepted");}catch(InvalidDataException){}
            try{LibraryCatalog.DeleteVariant(data,"../../outside");throw new Exception("Unsafe variant id accepted");}catch(InvalidDataException){}
            assert(Directory.Exists(firstFolder)&&LibraryCatalog.Scan(data).Variants.Any(x=>x.Id==v.Id),"Rejected deletion changed saved data");return Task.CompletedTask;
        });
        await test("library_delete_book_removes_all_variants_but_preserves_original_and_other_book",()=>{
            File.WriteAllText(first.Path,"Original source file");var index=LibraryCatalog.Scan(data);var b=index.Books.Single(b=>b.Id==ResultStore.BookId(first));
            LibraryCatalog.DeleteBook(data,b);var after=LibraryCatalog.Scan(data);
            assert(!Directory.Exists(firstFolder)&&after.Books.Length==1&&after.Books[0].Id==ResultStore.BookId(second)&&after.Variants.All(v=>v.BookId!=b.Id),"Book or some variants survived deletion");
            assert(File.ReadAllText(first.Path)=="Original source file"&&File.Exists(Path.Combine(secondFolder,"book.json")),"Original or another book was deleted");return Task.CompletedTask;
        });
    }
}
