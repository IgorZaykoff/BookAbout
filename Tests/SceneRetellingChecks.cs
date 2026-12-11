// Проверяет сценовую карту, написание и сборку пересказа. Существенны связь с оригиналом и возможность
// продолжения по ранее сохранённым частям.

using BookForm;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

internal static class SceneRetellingChecks
{
    // Без внешней книги использует небольшой фиктивный текст. Варианты проверок сценовой сборки
    // воспроизводятся по адресным ответам стенда.
    internal static async Task Run(string root,string? file,string modeToTest="50")
    {
        var book=file==null?new BookDocument("test.txt","Путешествие","",
            string.Join("\n\n",Enumerable.Range(1,96).Select(i=>$"В гавани Лев заметил лодку с номером {i}. Юлия подала ему верёвку. Они закрепили груз на палубе и направились к маяку.")),""):
            BookReader.Read(file);
        var sw=Stopwatch.StartNew();
        if(file!=null)
        {
            var full=TextIndex.For(book);
            string dir=Path.Combine(ResultStore.DefaultRoot,"books",full.BookId);
            var map=SceneMapping.Split(full);
            Console.WriteLine($"Вся книга: {map.Length} сцен, {SceneMapping.Pack(map,14000).Length} пакетов, {SceneMapping.Import(dir,book.Text,map,default).Count} сцен покрывают сохранённые карточки; {sw.Elapsed}.");
            var middle=SceneMapping.Pack(map,14000).SkipWhile(p=>p[0].Id<map.Length/2).First(p=>p[^1].End-p[0].Start>10000);
            book=new BookDocument("sample.txt","Пламя над бездной — проба","",book.Text[middle[0].Start..middle[^1].End],"");
            await using var local=new NonfictionLocalModel(SceneRetelling.Model);
            int calls=0;
            var ask=SceneRetelling.Local(local);
            async Task<string?> Count(string p,string input,object schema,CancellationToken t)
            {Console.WriteLine($"Запрос {++calls}: {p[..24]}, {input.Length} знаков");return await ask(p,input,schema,t);}
            var result=await SceneRetelling.Run(root,book,modeToTest,true,SceneRetelling.Model,1,Count,null,default);
            Console.WriteLine($"{result.Actual}/{result.Target} знаков, готов={ResultReadiness.Ready(result)}, запросов={calls}, {sw.Elapsed}");
            Console.WriteLine(result.Text);
            if(!ResultReadiness.Ready(result))throw new InvalidDataException("Образец вне допуска.");
            return;
        }
        int requests=0;
        Task<string?> Fake(string p,string input,object schema,CancellationToken ct)
        {
            Interlocked.Increment(ref requests);
            using var doc=JsonDocument.Parse(input);
            object answer=p.StartsWith("Для каждой сцены дай")?doc.RootElement.EnumerateArray().Select(x=>new{id=x.GetProperty("id").GetInt32(),@event="Лев ведёт лодку",actors=new[]{"Лев"},thread="Путь",consequence="Лодка у маяка",weight=3}).ToArray():
                p.StartsWith("Сравни")?Array.Empty<object>():doc.RootElement.EnumerateArray().Select(x=>new{id=x.GetProperty("id").GetInt32(),text=new string('а',x.GetProperty("target").GetInt32())}).ToArray();
            return Task.FromResult<string?>(JsonSerializer.Serialize(answer));
        }
        foreach(var method in new[]{true,false})
        foreach(var mode in new[]{"25","50","75"})
        {
            var r=await SceneRetelling.Run(root,book,mode,method,"test",2,Fake,null,default);
            if(!ResultReadiness.Ready(r)||r.Parts.SelectMany(p=>p.Paragraphs).Any(p=>RetellingPlanning.Evidence(r,p.Sources).Length==0))
                throw new InvalidDataException(mode+" / "+method);
            int before=requests;
            var saved=await SceneRetelling.Run(root,book,mode,method,"test",2,Fake,null,default);
            if(requests!=before||r.Text!=saved.Text)throw new InvalidDataException("Не использован кэш.");
        }
        var compactRoot = Path.Combine(root, "compact");
        int mapRequests = 0, combinedRequests = 0;
        Task<string?> Combined(string p,string input,object schema,CancellationToken ct)
        {
            if (p.StartsWith("Для каждой сцены дай")) Interlocked.Increment(ref mapRequests);
            if (!p.Contains("Для этой же сцены")) return Fake(p,input,schema,ct);
            Interlocked.Increment(ref combinedRequests);
            using var doc = JsonDocument.Parse(input);
            var rows = doc.RootElement.EnumerateArray().Select(x => new
            {
                id = x.GetProperty("id").GetInt32(), text = x.GetProperty("id").GetInt32()==1
                    ? "Он " + new string('а', x.GetProperty("target").GetInt32()-3) + ". Ошибочная роль."
                    : new string('а', x.GetProperty("target").GetInt32()),
                @event = "Лев готовит лодку", actors = new[] { "Лев" }, thread = "Путь",
                consequence = "", weight = 3, causeId = 0, aliases = Array.Empty<string>()
            }).ToArray();
            return Task.FromResult<string?>(JsonSerializer.Serialize(rows));
        }
        var compact = await SceneRetelling.Run(compactRoot,book,"50",false,"test",2,Combined,null,default,compact:true);
        string run = SceneRetelling.Folder(Path.Combine(compactRoot,"books",compact.BookId),false,"test",compact:true);
        var compactMap = ResultStore.Read<SceneMap>(SceneRetelling.MapPath(run,true));
        if (!ResultReadiness.Ready(compact) || compactMap.Scenes.Length == 0 || mapRequests != 0 || combinedRequests == 0 ||
            compact.Parts.SelectMany(p=>p.Paragraphs).Any(p=>RetellingPlanning.Evidence(compact,p.Sources).Length==0))
            throw new InvalidDataException("Сжатый пересказ, карта или привязки.");
        int requestsBeforeResume = combinedRequests + requests;
        var compactSaved = await SceneRetelling.Run(compactRoot,book,"50",false,"test",2,Combined,null,default,compact:true);
        if (requestsBeforeResume != combinedRequests + requests || compactSaved.Text != compact.Text)
            throw new InvalidDataException("Сжатый пересказ отправил запросы при открытии готового результата.");
        var compactEntry = LibraryCatalog.Scan(compactRoot).Variants.Single(v=>v.Method==SceneRetelling.CompactMethod);
        if (compactEntry.Status!="Готов") throw new InvalidDataException("Сжатый пересказ не опубликован.");
        await Fb2ReaderChecks.CheckRoundTrip(Fb2Export.Ensure(compactRoot,compactEntry));

        int retried = 0;
        var attemptedScenes = new System.Collections.Concurrent.ConcurrentDictionary<int,int>();
        Task<string?> Attribution(string prompt,string input,object schema,CancellationToken ct)
        {
            if(SceneRetelling.Operation(schema)!="scene-actors")
                throw new InvalidDataException("Повторно запрошен текст или выборочная проверка.");
            using var doc=JsonDocument.Parse(input);
            var rows=doc.RootElement.EnumerateArray().ToArray();
            foreach(var row in rows)attemptedScenes.AddOrUpdate(row.GetProperty("id").GetInt32(),1,(_,count)=>count+1);
            // An omitted verdict must be requested again without replaying the valid rows.
            var returned=Interlocked.Increment(ref retried)==1?rows.Skip(1):rows;
            var reply=returned.Select(row=>
            {
                int id=row.GetProperty("id").GetInt32();
                var edits=id==1?new[]
                {
                    new {before="Он ",after="Лев ",reason="Действие совершил Лев."},
                    new {before="Ошибочная роль.",after="",reason="В оригинале этой роли нет."},
                    new {before="Этой фразы в черновике нет.",after="Лев",reason="Невозможно привязать."}
                }:[];
                return new {id,edits};
            });
            return Task.FromResult<string?>(JsonSerializer.Serialize(reply));
        }
        var audited=await SceneRetelling.Run(compactRoot,book,"50",false,"test",2,Attribution,null,default,compact:true,auditActors:true);
        var attribution=audited.Integrity!.Checks.Single(check=>check.Kind=="actor-attribution");
        if(!ResultReadiness.Ready(audited) || !SceneRetelling.ActorAuditCompleted(audited) ||
            attribution.Paragraphs.Length!=SceneMapping.Split(TextIndex.For(book)).Count(scene=>!scene.Heading) ||
            attemptedScenes.Count!=attribution.Paragraphs.Length || attemptedScenes.Values.Count(count=>count>1)!=1 ||
            !audited.Text.StartsWith("Лев",StringComparison.Ordinal) || audited.Text.Contains("Ошибочная роль.") ||
            !attribution.Summary.Contains("Не удалось привязать к тексту правок: 1"))
            throw new InvalidDataException("Сверка персонажей потеряла сцену, исправление или повторила весь пакет.");
        var reopened=await SceneRetelling.Run(compactRoot,book,"50",false,"test",2,
            (_,_,_,_)=>throw new InvalidDataException("Повторно запущена готовая сверка."),null,default,compact:true,auditActors:true);
        if(reopened.Text!=audited.Text)throw new InvalidDataException("При открытии пропала правка действий персонажа.");

        var notes=new[]{new SceneNote(1,"Отплытие",["Лев"],"Путь","",3),new SceneNote(2,"Встреча",["Капитан"],"Путь","",4){Aliases=["Капитан=Лев"],CauseId=1}};
        var mapTest=SceneMapping.Graph(notes);
        if(!mapTest.Links.Any(l=>l.From==1 && l.To==2 && l.Kind=="причина"))throw new InvalidDataException("Причинная связь потеряна.");
        string resume=Path.Combine(root,"resume");
        using var cancel=new CancellationTokenSource();
        Task<string?> Interrupt(string p,string input,object schema,CancellationToken ct)
        {
            if(p.StartsWith("Сравни")){cancel.Cancel();ct.ThrowIfCancellationRequested();}
            return Fake(p,input,schema,ct);
        }
        try{await SceneRetelling.Run(resume,book,"50",false,"test",1,Interrupt,null,cancel.Token);throw new InvalidDataException("Отмена проигнорирована.");}
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        int continued=0;
        Task<string?> Resume(string p,string input,object schema,CancellationToken ct)
        {
            if(!p.StartsWith("Сравни"))throw new InvalidDataException("Повторно отправлен сохранённый пакет.");
            continued++;return Fake(p,input,schema,ct);
        }
        if(!ResultReadiness.Ready(await SceneRetelling.Run(resume,book,"50",false,"test",1,Resume,null,default))||continued!=1)
            throw new InvalidDataException("Продолжение после отмены.");
        var library=LibraryCatalog.Scan(root);
        if(library.Variants.Count(v=>v.Version==SceneRetelling.Version)!=6 || !Directory.EnumerateFiles(root,"*.fb2",SearchOption.AllDirectories).Any())
            throw new InvalidDataException("Библиотека или FB2.");
        foreach(var variant in library.Variants.Where(v=>v.Version==SceneRetelling.Version))
        {
            var package=Fb2Export.Ensure(root,variant);
            var manifest=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
            HashSet<string> Ids(string path)=>System.Xml.Linq.XDocument.Load(path).Descendants().Attributes("id").Select(a=>a.Value).ToHashSet();
            var original=Ids(package.OriginalPath);var retold=Ids(package.RetellingPath);
            if(manifest.Links.Length==0 || manifest.Links.Any(l=>!retold.Contains(l.ThesisId)||l.SourceIds.Length==0||!l.SourceIds.All(original.Contains)))
                throw new InvalidDataException("Адрес ридера отсутствует в FB2.");
        }
        Console.WriteLine($"Семь вариантов, включая сжатый, ссылки, библиотека, FB2 и повторный запуск проверены.");
    }
}
