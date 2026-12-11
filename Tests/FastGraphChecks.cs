// Проверяет ускоренный граф и ускоренные тезисы по фрагментам. Команда локального эксперимента
// отделена от сценариев с подставной моделью.

using System.Text.Json;
using System.Xml.Linq;
using BookForm;
using BookForm.Providers;

internal static class FastGraphChecks
{
    private sealed class LocalFixture: IThesisModel
    {
        internal readonly List<string> Calls=[];
        public int Parallelism=>1;
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        public Task<string> Ask(string operation,string system,string input,int output,string folder,CancellationToken token,IProgress<ProgressInfo>? progress=null,string? legacyUser=null)
        {
            token.ThrowIfCancellationRequested();Calls.Add(operation);
            using var doc=JsonDocument.Parse(input);var rows=doc.RootElement.EnumerateArray().ToArray();
            if(operation is "fast-graph-cards" or "fast-fragment-cards"){
                int source=rows[^1].GetProperty("source").GetInt32();
                int firstSource=rows[0].GetProperty("source").GetInt32();
                return Task.FromResult(JsonSerializer.Serialize(new {cards=new[]{
                    new {source=firstSource,claim="В обследованной группе сон был связан с памятью.",concept="Память",condition="Только в этой выборке.",example="Наблюдение участников.",exampleSource=source,needs=0,relation=""},
                    new {source,claim="Авторы ограничивают вывод условиями наблюдения.",concept="Выборка",condition="Причинность не установлена.",example="",exampleSource=0,needs=firstSource>2 && firstSource!=source?firstSource:1,relation="оговорка"}}}));
            }
            if(operation=="fast-graph-write")return Task.FromResult(JsonSerializer.Serialize(new{rows=rows.Select(i=>new{id=i.GetProperty("Id").GetString(),text=i.GetProperty("Meaning").GetString()+" "+i.GetProperty("Conditions").GetString()})}));
            if(operation=="fast-graph-review")return Task.FromResult(JsonSerializer.Serialize(new{verdicts=rows.Select(i=>new{id=i.GetProperty("Id").GetString(),ok=false,reason="Использовать точно адресованный текст."})}));
            throw new InvalidOperationException("Лишний запрос: "+operation);
        }
    }

    internal static async Task LocalDigest(string root,string bookFile)
    {
        var full=ResultStore.Read<BookDocument>(bookFile);
        var paragraphs=BookStructure.For(full).Paragraphs.Where(p=>p.Heading).ToArray();
        int Start(string title)=>paragraphs.Single(p=>full.Text[p.Start..p.End].Trim()==title).Start;
        string text=full.Text[Start("Когда потери кажутся огромными")..Start("Торгующийся мозг")];
        var book=new BookDocument("sample.txt",full.Title,full.Author,text,"");
        ResultStore.SaveBook(root,book);
        using var http=NonfictionLocalModel.CreateClient();
        var options=new GraphThesisWorkflow.Options(root,book,text,100,2000,"",QuickAbout.DefaultLocalModel,false,100);
        var flow=FastGraphTheses.ForFragments(options,(s,_)=>Task.FromResult(s),(id,n)=>new ThesisModelClient(http,"",id,StageModels.Defaults(),n,null));
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var package=await flow.Fragments(new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{}),default);
        var links=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath).Links;
        Console.WriteLine($"{text.Length} знаков, {links.Length} блоков, {timer.Elapsed.TotalSeconds:F1} с.");
        await Fb2ReaderChecks.CheckRoundTrip(package);
    }

    internal static async Task Run(string root)
    {
        var text=string.Join("\n",Enumerable.Range(1,8).Select(n=>$"Глава {n} Выборка\n"+string.Join(" ",Enumerable.Repeat("Исследователи наблюдали связь между сном и памятью. Это наблюдение в конкретной группе.",20))));
        var book=new BookDocument("fixture.txt","Наблюдения","",text,"");
        ResultStore.SaveBook(root,book);
        var options=new GraphThesisWorkflow.Options(root,book," \n"+text,100,300,"","fixture",false,50){FastLocal=true};
        var model=new LocalFixture();
        var wf=new GraphThesisWorkflow(options,(s,_)=>Task.FromResult(s),(_,_)=>model,_=>throw new InvalidOperationException("Эмбеддер вызван"));
        var progress=new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{});
        var stages=new List<GraphThesisWorkflow.Result>();
        foreach(var stage in Enum.GetValues<GraphThesisWorkflow.Stage>())
        {
            int before=model.Calls.Count;
            var result=await wf.RunStep(stage,progress,default);
            if(!result.Passed || (stage is GraphThesisWorkflow.Stage.Dependencies or GraphThesisWorkflow.Stage.Structure or GraphThesisWorkflow.Stage.Plan) && model.Calls.Count!=before)
                throw new InvalidDataException("Этап "+stage);
            stages.Add(result);
        }
        var graph=stages[1].Graph!;
        if(!graph.Edges.Any(e=>e.Kind=="общее понятие")||graph.Edges.Count(e=>e.Kind=="оговорка")!=stages[0].Entities!.Fragments.Length||!graph.Edges.Any(e=>e.Kind=="пример"))
            throw new InvalidDataException("Потеряны типы связей.");
        var plan=stages[3].Plan!;
        if(plan.IncludedOptional<=0||plan.IncludedOptional>=plan.OptionalCount)throw new InvalidDataException("Доля примеров.");
        if(plan.Sections.SelectMany(s=>s.Groups).SelectMany(g=>g.Items).SelectMany(i=>i.Links).Any(l=>l.Kind=="общее понятие"))
            throw new InvalidDataException("Совпадение понятия попало в логические предпосылки.");
        var package=GraphThesisWorkflow.CapturePackage(options)!()!;
        await Fb2ReaderChecks.CheckRoundTrip(package);
        var stageModel = new LibraryStage("writing","Написание","LM Studio","fixture");
        var trial = ThesisAttemptStorage.Begin(root,book,true,stageModel,100,300,50,null,true);
        await ThesisAttemptStorage.Record(root,trial,stageModel,"Готов","Тест читалки",()=>package);
        string entry = Path.Combine(root,"library","variants",trial.Id+".json");
        string bookFolder = ResultStore.SaveBook(root,book);
        string portable = Path.Combine(root,"navigation.thesis");
        ThesisPackage.Export(root,ResultStore.Read<LibraryBook>(Path.Combine(bookFolder,"library-book.json")),
            ResultStore.Read<LibraryVariant>(entry),portable,default);
        using(var reopened=ThesisPackage.Open(root,portable,default)) await Fb2ReaderChecks.CheckRoundTrip(reopened.Files);
        var links=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath).Links;
        HashSet<string> Ids(string file)=>XDocument.Load(file).Descendants().Attributes("id").Select(a=>a.Value).ToHashSet();
        var targets=Ids(package.OriginalPath);var theses=Ids(package.RetellingPath);
        if(links.Length==0||links.Any(l=>!theses.Contains(l.ThesisId)||l.SourceIds.Length==0||!l.SourceIds.All(targets.Contains)))throw new InvalidDataException("Навигация FB2.");
        int calls=model.Calls.Count;
        if(!await wf.Run(progress,new NonfictionWork.Progress<GraphThesisWorkflow.Result>(_=>{}),default))throw new InvalidDataException("Повторный запуск.");
        await wf.RunStep(GraphThesisWorkflow.Stage.Review,progress,default);
        if(model.Calls.Count!=calls)throw new InvalidDataException("Повторился запрос проверки.");
        if(GraphThesisWorkflow.Folder(options)==GraphThesisWorkflow.Folder(options with{FastLocal=false}))throw new InvalidDataException("Пересечение двух версий графа.");
        var digest=FastGraphTheses.ForFragments(options,(s,_)=>Task.FromResult(s),(_,_)=>model);
        int beforeDigest=model.Calls.Count;
        var digestPackage=await digest.Fragments(progress,default);
        if(model.Calls.Count-beforeDigest!=stages[0].Entities!.Fragments.Length ||
            model.Calls.Skip(beforeDigest).Any(call=>call!="fast-fragment-cards"))
            throw new InvalidDataException("Лишние запросы для конспекта.");
        await Fb2ReaderChecks.CheckRoundTrip(digestPackage);
        int afterDigest=model.Calls.Count;
        if((await digest.Fragments(progress,default)).ManifestPath!=digestPackage.ManifestPath || model.Calls.Count!=afterDigest)
            throw new InvalidDataException("Конспект не восстановлен.");
        Console.WriteLine($"6 этапов, частичный граф, выбор примеров, повторный запуск, {links.Length} адресов ридера проверены.");
    }
}
