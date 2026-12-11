// Воспроизводит полный граф на выбранной книге с локальной моделью либо сохранёнными ответами. Отчёт
// связывает результат с исходными главами.

using BookForm;
using System.Diagnostics;
using System.Text.Json;

static class FullGraphLocalCheck
{
    public static async Task Run(string output,string source,string bookFile,bool replayOnly=false)
    {
        var book=BookReader.Read(bookFile);var dictionary=KinshipDictionary.LoadDefault();
        var chunks=Chunking.LoadChunks(Directory.GetParent(source)!.Parent!.FullName,book);
        var before=ResultStore.Read<KinshipGraph>(Path.Combine(source,"relations.json"));
        if(before.BookId!=ResultStore.BookId(book)||before.ChunkHash!=KinshipAnalysis.ChunkHash(chunks))throw new Exception("Source mismatch");
        string chunkRoot=Path.Combine(output,"work");string folder=KinshipAnalysis.Folder(chunkRoot,dictionary,before.Provider,before.Model);
        if(!Directory.Exists(folder)){
            Directory.CreateDirectory(folder);
            foreach(string dir in new[]{"journal","prepared","jobs"}){
                Directory.CreateDirectory(Path.Combine(folder,dir));
                foreach(string file in Directory.GetFiles(Path.Combine(source,dir),"*.json"))File.Copy(file,Path.Combine(folder,dir,Path.GetFileName(file)));
            }
            foreach(string name in new[]{"plan.json","logical-blocks.json","run-info.json"})File.Copy(Path.Combine(source,name),Path.Combine(folder,name));
            ResultStore.Write(Path.Combine(folder,"relations.json"),before);ResultStore.Write(Path.Combine(output,"before.json"),before);
        }
        if(replayOnly){
            var seed=before with{Characters=[],SourceCharacters=[],Relations=[],SourceRelations=[],Bindings=[],AliasFacts=[],IdentityDecisions=[],Redirects=[],Warnings=[],FactIssues=[],Importance=[],ImportanceFinal=false,Complete=false,CompletedUnits=0};
            string afterPath=Path.Combine(output,"after.json");if(File.Exists(afterPath)&&!File.Exists(Path.Combine(output,"after-before-replay.json")))File.Copy(afterPath,Path.Combine(output,"after-before-replay.json"));
            var replay=new StoryJournal(folder).Replay(seed,book,chunks,dictionary);ResultStore.Write(afterPath,replay);
            Console.WriteLine($"OFFLINE replay: {replay.Characters.Length} people, {replay.Relations.Length} relations, 0 model calls");return;
        }
        using var http=new HttpClient(new LocalOnly()){Timeout=Timeout.InfiniteTimeSpan};
        using var model=new KinshipModel(http,"LM Studio","gemma-4-12b-it-qat","",3);
        await model.GetBudgetAsync(default);
        var timer=Stopwatch.StartNew();string times=Path.Combine(output,"sessions.jsonl");
        DateTime start=DateTime.UtcNow;int reported=-1;
        var progress=new InlineProgress<string>(s=>{Console.WriteLine(s);ResultStore.Write(Path.Combine(output,"status.json"),new{At=DateTime.UtcNow,ElapsedSeconds=timer.Elapsed.TotalSeconds,Stage=s,Model="gemma-4-12b-it-qat",Streams=3});});
        try{
            var after=await KinshipAnalysis.Run(book,chunks,chunkRoot,dictionary,before.Provider,before.Model,model,progress,g=>{
                if(g.Relations.Length!=reported){reported=g.Relations.Length;Console.WriteLine($"Confirmed: {g.Characters.Length} people, {g.Relations.Length} relations; pending {g.FactIssues.Count(f=>f.Verdict=="pending")}");}
            },default,archiveOnly:true);
            ResultStore.Write(Path.Combine(output,"after.json"),after);
            ResultStore.Write(Path.Combine(output,"summary.json"),new{Completed=true,Seconds=timer.Elapsed.TotalSeconds,CostUsd=0,OriginalPortions=before.CompletedUnits,TotalBookPortions=before.TotalUnits,BeforePeople=before.Characters.Length,AfterPeople=after.Characters.Length,BeforeRelations=before.Relations.Length,AfterRelations=after.Relations.Length,Issues=after.FactIssues.GroupBy(f=>f.Verdict).Select(g=>new{Verdict=g.Key,Count=g.Count()}),Folder=folder});
            Console.WriteLine($"DONE {timer.Elapsed.TotalSeconds:F2}s; {after.Relations.Length} relations; API $0");
        }finally{File.AppendAllText(times,JsonSerializer.Serialize(new{Start=start,End=DateTime.UtcNow,Seconds=timer.Elapsed.TotalSeconds,CostUsd=0})+Environment.NewLine);}
    }
    sealed class InlineProgress<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
    sealed class LocalOnly:DelegatingHandler
    {
        public LocalOnly():base(new HttpClientHandler()){}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){
            if(r.RequestUri?.Host!="127.0.0.1"||r.RequestUri.Port!=1234)throw new Exception("Paid/cloud network access prohibited");
            if(r.RequestUri.AbsolutePath.Contains("/load")||r.RequestUri.AbsolutePath.Contains("/unload"))throw new Exception("Model reload prohibited");
            return base.SendAsync(r,t);
        }
    }
}
