// Сравнивает полный и быстрый граф на одинаковом материале. Для повторного анализа можно использовать
// ранее сохранённый вход и результаты парных прогонов.

using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using BookForm;
using BookForm.Providers;

internal static class FastGraphComparison
{
    private static (string Text,ExperimentEntities.Result Registry,string[] Requests) HistoricalInput(string archive)
    {
        var registry=ResultStore.Read<ExperimentEntities.Result>(Path.Combine(archive,"entities.json"));
        // Recover the exact editor text from the original extraction calls, including whitespace.
        var requests=Directory.GetFiles(Path.Combine(archive,"requests"),"*.cloud-request.json");
        var pieces=new Dictionary<int,string>();
        foreach(var file in requests)
        {
            using var req=System.Text.Json.JsonDocument.Parse(ResultStore.ReadText(file));
            string stage=req.RootElement.GetProperty("stage").GetString()!;
            if(!stage.StartsWith("experiment-entities-")||!int.TryParse(stage["experiment-entities-".Length..],out int n))continue;
            string content=req.RootElement.GetProperty("payload").GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            using var user=System.Text.Json.JsonDocument.Parse(content);
            string piece=user.RootElement.GetProperty("text").GetString()!;
            if(pieces.TryGetValue(n,out string? old) && old!=piece)throw new InvalidDataException("Различные версии исходного окна "+n);
            pieces[n]=piece;
        }
        string text=string.Concat(registry.Fragments.Select((f,i)=>pieces[i+1].Length==f.End-f.Start?pieces[i+1]:throw new InvalidDataException("Границы пакета "+i)));
        foreach(var m in registry.Entities.SelectMany(e=>e.Mentions))ExperimentRetellingPlan.ValidateSource(m,text,0,text.Length);
        return (text,registry,requests);
    }

    internal static async Task Run(string reportRoot,string archive,string bookFolder)
    {
        var book=ResultStore.Read<BookDocument>(Path.Combine(bookFolder,"book.json"));
        var (text,registry,requests)=HistoricalInput(archive);
        string data=Path.Combine(reportRoot,"data");
        string isolated=Path.Combine(data,"books",Path.GetFileName(bookFolder));
        Directory.CreateDirectory(isolated);
        string source=Path.Combine(bookFolder,"source.fb2");
        if(File.Exists(source))File.Copy(source,Path.Combine(isolated,"source.fb2"),true);
        ResultStore.SaveBook(data,book);
        const string writer=QuickAbout.DefaultLocalModel;
        var o=new GraphThesisWorkflow.Options(data,book,text,100,2000,"",writer,false,50){FastLocal=true};
        using var http=NonfictionLocalModel.CreateClient();
        var catalog=await new ModelCatalog(http).LmStudio(default);
        if(!catalog.Language.Any(m=>m.Id==writer))throw new InvalidOperationException("Отсутствует "+writer);
        int calls=0;
        var workflow=new GraphThesisWorkflow(o,(s,t)=>Task.FromResult(s),
            (id,n)=>new Counted(new ThesisModelClient(http,"",id,StageModels.Defaults(),n,null),()=>Interlocked.Increment(ref calls)),
            _=>throw new InvalidOperationException("Неожиданный запрос эмбеддера."));
        var rows=new List<object>();
        var status=new NonfictionWork.Progress<GraphThesisWorkflow.Update>(u=>Console.WriteLine($"{DateTime.Now:T} {u.Stage} {u.Done}/{u.Total} {u.Message}"));
        var watch=Stopwatch.StartNew();
        foreach(var stage in Enum.GetValues<GraphThesisWorkflow.Stage>())
        {
            double start=watch.Elapsed.TotalSeconds;int count=calls;
            var r=await workflow.RunStep(stage,status,default);
            if(!r.Passed)throw new InvalidDataException(r.Message);
            rows.Add(new{Stage=stage.ToString(),Seconds=watch.Elapsed.TotalSeconds-start,Calls=calls-count,r.Message});
            Console.WriteLine(r.Message);ResultStore.Write(Path.Combine(reportRoot,"stages.json"),rows);
        }
        var capture=GraphThesisWorkflow.CapturePackage(o)!;var package=capture()!;
        var map=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
        HashSet<string> Anchors(string path)=>XDocument.Load(path).Descendants().Attributes("id").Select(a=>a.Value).ToHashSet();
        var original=Anchors(package.OriginalPath);var result=Anchors(package.RetellingPath);
        if(map.Links.Length==0||map.Links.Any(l=>!result.Contains(l.ThesisId)||l.SourceIds.Length==0||!l.SourceIds.All(original.Contains)))throw new InvalidDataException("Нарушена навигация.");
        int finalCalls=calls;
        if(!await workflow.Run(status,new NonfictionWork.Progress<GraphThesisWorkflow.Result>(_=>{}),default)||calls!=finalCalls)throw new InvalidDataException("Повторный платёж или запрос при восстановлении.");
        var info=new LibraryStage("writing","Тезисы","LM Studio",writer);
        var attempt=ThesisAttemptStorage.Begin(data,book,true,info,100,2000,50,null,true);
        await ThesisAttemptStorage.Record(data,attempt,info,"Готов","Быстрый граф, шесть этапов",()=>package);
        var historicalSpans=Directory.GetFiles(Path.Combine(archive,"luna-ledger","accounting","spans"),"*.json").Select(ResultStore.Read<AccountingSpan>).Where(s=>s.Kind=="session"&&s.Finished!=null).ToArray();
        ResultStore.Write(Path.Combine(reportRoot,"comparison.json"),new{book.Title,Characters=text.Length,TextHash=ResultStore.Hash(text),HistoricalProvider=registry.Model,
            HistoricalRequests=requests.Length,HistoricalSessionSeconds=historicalSpans.Sum(s=>s.Seconds),HistoricalSessions=historicalSpans.Length,
            LocalModel=writer,Calls=calls,Seconds=watch.Elapsed.TotalSeconds,Links=map.Links.Length,Stages=rows,package,Attempt=attempt.Id});
    }

    internal static async Task Publish(string report,string target,string portable,string archive)
    {
        using var summary=JsonDocument.Parse(ResultStore.ReadText(Path.Combine(report,"comparison.json")));
        string id=summary.RootElement.GetProperty("Attempt").GetString()!;
        string data=Path.Combine(report,"data");
        var variant=ResultStore.Read<LibraryVariant>(Path.Combine(data,"library","variants",id+".json"));
        var book=ResultStore.Read<LibraryBook>(Path.Combine(target,"books",variant.BookId,"library-book.json"));
        var doc=ResultStore.Read<BookDocument>(Path.Combine(target,"books",variant.BookId,"book.json"));
        var (text,_,_)=HistoricalInput(archive);
        if(ResultStore.Hash(text)!=summary.RootElement.GetProperty("TextHash").GetString())throw new InvalidDataException("Изменилась редакция книги.");
        var options=new GraphThesisWorkflow.Options(data,doc,text,100,2000,"",QuickAbout.DefaultLocalModel,false,50){FastLocal=true};
        var flow=new GraphThesisWorkflow(options,(_,_)=>throw new InvalidOperationException("Повторное подключение к модели."),
            (_,_)=>throw new InvalidOperationException("Повторная генерация."),_=>throw new InvalidOperationException("Запрос каталога."));
        string graphFile=GraphThesisWorkflow.SavedGraph(GraphThesisWorkflow.Folder(options))!;
        string planFile=ExperimentRetellingPlan.PlanPath(graphFile,options.Illustrations);
        static string Inputs(string path)=>JsonSerializer.Serialize(ResultStore.Read<ExperimentRetellingPlan.Plan>(path).Sections.Select(s=>
            s.Groups.SelectMany(g=>g.Items).Select(i=>new{i.Id,i.Role,i.Meaning,i.Conditions,Original=i.Evidence[0]})));
        string prior=Inputs(planFile);
        var timing=Stopwatch.StartNew();
        foreach(var stage in new[]{GraphThesisWorkflow.Stage.Dependencies,GraphThesisWorkflow.Stage.Structure,GraphThesisWorkflow.Stage.Plan})
            await flow.RunStep(stage,new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{}),default);
        if(prior!=Inputs(planFile))throw new InvalidDataException("Изменились входные данные написания или проверки.");
        var package=GraphThesisWorkflow.CapturePackage(options)!()!;
        var graph=ResultStore.Read<ExperimentDependencyGraph.Graph>(graphFile);
        ResultStore.Write(Path.Combine(report,"link-check.json"),new{Seconds=timing.Elapsed.TotalSeconds,Calls=0,Nodes=graph.Nodes.Length,
            Edges=graph.Edges.GroupBy(e=>e.Kind).ToDictionary(g=>g.Key,g=>g.Count())});
        await ThesisAttemptStorage.Record(data,variant,variant.Stages.Single(),"Готов","Быстрый граф",()=>package);
        var folder=LibraryCatalog.Resolve(target,variant.RunFolder);
        string entry=Path.Combine(target,"library","variants",id+".json");
        if(!File.Exists(entry))
        {
            Directory.CreateDirectory(folder);
            await ThesisAttemptStorage.Record(target,variant,variant.Stages.Single(),"Готов","Быстрый локальный граф · проверено шесть этапов",()=>package);
        }
        var saved=ResultStore.Read<LibraryVariant>(entry);
        var published=LibraryCatalog.OpenThesisAttempt(target,saved);
        if(ResultStore.Hash(ResultStore.ReadText(package.RetellingPath))!=ResultStore.Hash(ResultStore.ReadText(published.RetellingPath)))throw new InvalidDataException("Различаются редакции текста.");
        await Fb2ReaderChecks.CheckRoundTrip(published);
        if(File.Exists(portable))throw new IOException("Пакет с таким именем уже существует.");
        ThesisPackage.Export(target,book,saved,portable,default);
    }

    // Два маршрута получают сопоставимый исходный материал. Раздельный учёт запусков позволяет сравнить
    // длительность и число обращений.
    internal static async Task Paired(string root,string bookFile,string firstTitle,string afterTitle)
    {
        var full=ResultStore.Read<BookDocument>(bookFile);
        var headings=BookStructure.For(full).Paragraphs.Where(p=>p.Heading).ToArray();
        int Boundary(string title)=>headings.Single(p=>full.Text[p.Start..p.End].Trim()==title).Start;
        string text=full.Text[Boundary(firstTitle)..Boundary(afterTitle)];
        using var http=NonfictionLocalModel.CreateClient();
        var models=await new ModelCatalog(http).LmStudio(default);
        const string writer=QuickAbout.DefaultLocalModel;
        var embedding=models.Embedding.First(m=>m.Id.Contains("nomic",StringComparison.OrdinalIgnoreCase)).Id;
        var runs=new List<object>();
        foreach(bool fast in new[]{false,true})
        {
            string data=Path.Combine(root,fast?"fast":"classic");Directory.CreateDirectory(data);
            var book=new BookDocument("paired.txt",full.Title+" — "+firstTitle,full.Author,text,"");
            ResultStore.SaveBook(data,book);
            int calls=0;
            var options=new GraphThesisWorkflow.Options(data,book,text,100,2000,embedding,writer,false,50){FastLocal=fast};
            var flow=new GraphThesisWorkflow(options,(s,_)=>Task.FromResult(s),(id,n)=>
                new Counted(new ThesisModelClient(http,"",id,StageModels.Defaults(),n,null),()=>Interlocked.Increment(ref calls)),_=>Task.FromResult(models));
            var stages=new List<object>();bool ready=true;string? problem=null;
            var elapsed=Stopwatch.StartNew();
            foreach(var stage in Enum.GetValues<GraphThesisWorkflow.Stage>())
            {
                double start=elapsed.Elapsed.TotalSeconds;int before=calls;
                try
                {
                    var r=await flow.RunStep(stage,new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{}),default);
                    ready=r.Passed;
                    if(!ready)problem=r.Message;
                }
                catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or InvalidOperationException)
                {ready=false;problem=ex.Message;}
                stages.Add(new{Stage=stage.ToString(),Seconds=elapsed.Elapsed.TotalSeconds-start,Calls=calls-before,ready,problem});
                ResultStore.Write(Path.Combine(data,"stage-times.json"),stages);
                if(!ready)break;
            }
            if(ready)ready=GraphThesisWorkflow.CapturePackage(options)?.Invoke()!=null;
            runs.Add(new{Fast=fast,Characters=text.Length,TextHash=ResultStore.Hash(text),Model=writer,Ready=ready,Seconds=elapsed.Elapsed.TotalSeconds,Calls=calls,Stages=stages,Problem=problem});
            ResultStore.Write(Path.Combine(root,"paired.json"),runs);
        }
    }

    private sealed class Counted(IThesisModel model,Action count):IThesisModel
    {
        public int Parallelism=>model.Parallelism;
        public Task<string> Ask(string op,string sys,string input,int output,string folder,CancellationToken ct,IProgress<ProgressInfo>? progress=null,string? legacyUser=null)
        {count();return model.Ask(op,sys,input,output,folder,ct,progress,legacyUser);}
        public ValueTask DisposeAsync()=>model.DisposeAsync();
    }
}
