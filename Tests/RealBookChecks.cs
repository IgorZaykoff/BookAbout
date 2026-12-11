// Сценарии для явно заданной настоящей книги. Позволяют проверить восстановление библиотечного
// состояния и пользовательское представление на её данных.

using BookForm;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;

// Explicit opt-in integration test: user book, existing decisions, local embeddings only.
static class RealBookChecks
{
    public static async Task Run(string root,string source,bool uiOnly=false)
    {
        var book=ResultStore.Read<BookDocument>(Path.Combine(source,"book.json"));
        var logical=ResultStore.Read<LogicalBlockIndex>(Path.Combine(source,LogicalBlocks.FileName));
        LogicalBlocks.Validate(logical,book);
        string folder=ResultStore.SaveBook(root,book);
        ResultStore.Write(Path.Combine(folder,LogicalBlocks.FileName),logical);
        var missing=LogicalBlocks.Candidates(book).Except(logical.Decisions.Select(d=>d.BeforeParagraph)).ToArray();
        Console.WriteLine($"BOOK {book.Title}: {book.Text.Length} chars; {book.Paragraphs!.Length} paragraphs; {logical.Blocks.Length} blocks; {missing.Length} undecided boundaries");
        double openMs=0,renderMs=0;int heartbeats=0;
        string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",root);
        try{
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{try{
                using var form=new BookSettingsForm(false);using var context=new WindowsFormsSynchronizationContext();SynchronizationContext.SetSynchronizationContext(context);
                var type=typeof(BookSettingsForm);T Field<T>(string name)=>(T)type.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                using var timer=new System.Windows.Forms.Timer{Interval=50};timer.Tick+=(_,_)=>heartbeats++;timer.Start();
                var watch=Stopwatch.StartNew();var loading=form.LoadBookAsync(Path.Combine(folder,"book.json"),true);
                while(!loading.IsCompleted&&watch.Elapsed<TimeSpan.FromSeconds(30)){Application.DoEvents();Thread.Sleep(1);}
                if(!loading.IsCompleted)throw new TimeoutException("Book open stalled");loading.GetAwaiter().GetResult();openMs=watch.Elapsed.TotalMilliseconds;
                if(form.LoadedBook?.Text!=book.Text)throw new Exception("Book not loaded");
                var show=type.GetMethod("ShowLogicalBlocks",BindingFlags.Instance|BindingFlags.NonPublic)!;
                watch.Restart();show.Invoke(form,[logical]);renderMs=watch.Elapsed.TotalMilliseconds;
                var pages=Field<PagedIndex>("blockPages");var grid=Field<DataGridView>("blocksGrid");
                if(pages.Count!=logical.Blocks.Length||grid.Rows.Count>100)throw new Exception("Unbounded/lost blocks");
                pages.Select(logical.Blocks.Length-1);Field<TabControl>("indexTabs").SelectedTab=Field<TabPage>("blocksTab");
                type.GetMethod("ShowIndexedSelection",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,null);
                if(!Field<Label>("readingLocation").Text.Contains(logical.Blocks[^1].Id))throw new Exception("Last block navigation wrong");
                // Compare every reason on the visible page with the original full scan.
                foreach(DataGridViewRow row in grid.Rows){var block=logical.Blocks[(int)row.Tag!];
                    string expected=string.Join("; ",logical.Decisions.Where(d=>block.Paragraphs.Contains(d.BeforeParagraph)||d.BeforeParagraph==block.Paragraphs[^1]+1)
                        .Select(d=>$"Перед абз. {d.BeforeParagraph}: {(d.Decision=="join"?"вместе":d.Decision=="split"?"граница":"неоднозначно")} — {d.Reason}"));
                    if((string?)row.Cells[3].Value!=(expected.Length==0?block.Reason:expected))throw new Exception("Block evidence changed");
                }
                done.SetResult();
            }catch(Exception ex){done.SetException(ex);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task;
        }finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}
        Console.WriteLine($"UI open {openMs:F0} ms; render {renderMs:F0} ms; heartbeat {heartbeats}; last block accessible");
        if(uiOnly){ResultStore.Write(Path.Combine(root,"real-book-ui.json"),new{book.Title,Characters=book.Text.Length,Blocks=logical.Blocks.Length,MissingBoundaries=missing.Length,OpenMs=openMs,RenderMs=renderMs,Heartbeats=heartbeats,Passed=true});return;}
        using var http=new HttpClient(new LocalOnlyHandler()){Timeout=TimeSpan.FromMinutes(5)};
        var settings=new ChunkSettings(7000,700,700,.6);const string model="text-embedding-qwen3-embedding-8b";
        var passes=new List<object>();var hashes=new Dictionary<string,string>();
        for(int pass=1;pass<=2;pass++){
            string run=Chunking.Folder(root,book,settings,model);
            int restored=Chunking.LoadChunks(run,book).Count,semantic=0;
            using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(5));int count=0;var watch=Stopwatch.StartNew();
            await using(var session=new EmbeddingSession(http,root,model,"",false,null)){
                await session.RecoverAsync();
                try{await Chunking.Run(book,settings,model,root,session,null,c=>{
                    count=c.Number;if(c.Number>restored&&c.Candidates.Length>0)semantic++;
                    Console.WriteLine($"CHUNK {c.Number} end={c.End} candidates={c.Candidates.Length}");if(semantic>=2)stop.Cancel();
                },stop.Token);throw new Exception("Expected cancellation");}catch(OperationCanceledException)when(stop.IsCancellationRequested){}
                if(session.Computed==0)throw new Exception("No real embeddings computed in this pass");
                passes.Add(new{Pass=pass,Restored=restored,Chunks=count,NewSemanticChunks=semantic,Milliseconds=watch.Elapsed.TotalMilliseconds,session.Computed,session.Reused});
            }
            if(semantic!=2)throw new Exception("Local processing timed out before requested checkpoint");
            var chunks=Chunking.LoadChunks(run,book);
            if(chunks.Count!=count||string.Concat(chunks.Select(c=>c.Text))!=book.Text[..chunks[^1].End])throw new Exception("Source coverage corrupted");
            foreach(var entry in hashes)if(ResultStore.Hash(File.ReadAllText(entry.Key))!=entry.Value)throw new Exception("Resume rewrote completed checkpoint");
            hashes=Directory.GetFiles(run,"chunk-*.json").ToDictionary(p=>p,p=>ResultStore.Hash(File.ReadAllText(p)));
            if(File.Exists(Path.Combine(root,"lmstudio-memory.json")))throw new Exception("Local model recovery journal remained");
        }
        ResultStore.Write(Path.Combine(root,"real-book-verification.json"),new{book.Title,Characters=book.Text.Length,OpenMs=openMs,RenderMs=renderMs,Heartbeats=heartbeats,MissingBoundaries=missing.Length,Passes=passes,Passed=true,CloudRequests=0,Scope="Real book UI and real local embeddings: two new semantic chunks, stop, resume for two more. No new dialogue/retelling generation."});
    }
    sealed class LocalOnlyHandler:DelegatingHandler
    {
        public LocalOnlyHandler():base(new HttpClientHandler()){}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){
            if(request.RequestUri is not {Scheme:"http",Host:"127.0.0.1",Port:1234})throw new InvalidOperationException("Non-local request prohibited by integration test");
            return base.SendAsync(request,token);
        }
    }
}
