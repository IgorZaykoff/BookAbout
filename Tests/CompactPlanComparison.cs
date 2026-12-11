// Сопоставляет варианты художественного пересказа на одной выборке. Измерения относятся к маршруту и
// материалу, переданным при запуске сравнения.

using BookForm;
using System.Text.Json;

internal static class CompactPlanComparison
{
    internal static async Task Run(string root, string bookFile, string mapFile)
    {
        var full = ResultStore.Read<BookDocument>(bookFile);
        var headings = BookStructure.For(full).Paragraphs.Where(p => p.Heading).ToArray();
        int Boundary(string chapter) => headings.Single(p => full.Text[p.Start..p.End].Trim() == chapter).Start;
        int start = Boundary("4"), end = Boundary("6");
        string text = full.Text[start..end];
        var structure = BookStructure.For(full);
        var sample = new BookDocument("sample.txt", full.Title + " — главы 4 и 5", full.Author, text, "",
            structure.Paragraphs.Where(p => p.Start >= start && p.End <= end)
                .Select(p => p with { Start = p.Start - start, End = p.End - start }).ToArray(),
            structure.Boundaries.Where(b => b.Position >= start && b.Position <= end)
                .Select(b => b with { Position = b.Position - start }).ToArray());
        var originals = SceneMapping.Split(TextIndex.For(full)).Where(s => s.Start >= start && s.End <= end).ToArray();
        var excerpt = SceneMapping.Split(TextIndex.For(sample));
        if (originals.Length != excerpt.Length || originals.Zip(excerpt).Any(p =>
            p.First.Start - start != p.Second.Start || p.First.End - start != p.Second.End ||
            p.First.Heading != p.Second.Heading || p.First.Chapter != p.Second.Chapter))
            throw new InvalidDataException("Разметка отрывка расходится с сохранённой картой.");
        var ids = originals.Zip(excerpt).ToDictionary(p => p.First.Id, p => p.Second.Id);
        var fullMap = ResultStore.Read<SceneMap>(mapFile);
        var projected = new SceneMap(fullMap.Scenes.Where(n => ids.ContainsKey(n.Id))
            .Select(n => n with { Id = ids[n.Id], CauseId = ids.GetValueOrDefault(n.CauseId), SetupId=ids.GetValueOrDefault(n.SetupId) }).ToArray(),
            fullMap.Links.Where(l => ids.ContainsKey(l.From) && ids.ContainsKey(l.To))
                .Select(l => l with { From = ids[l.From], To = ids[l.To] }).ToArray());
        if (projected.Scenes.Length != excerpt.Length) throw new InvalidDataException("На карте отсутствуют сцены отрывка.");
        string modelId = SceneRetelling.Model;
        string bookFolder = Path.Combine(root,"books",ResultStore.BookId(sample));
        string oldRun = SceneRetelling.Folder(bookFolder,false,modelId);
        ResultStore.Write(SceneRetelling.MapPath(oldRun,false),projected);
        var reports = new List<object>();
        await using var model = new NonfictionLocalModel(modelId);
        foreach (bool compact in new[] { false, true })
        {
            string run = SceneRetelling.Folder(bookFolder,false,modelId,compact);
            if (Directory.Exists(run)) throw new InvalidOperationException("Для измерения нужен пустой каталог текста.");
            AppLog.Folder = Path.Combine(root,compact?"compact-log":"classic-log");
            int writing = 0, verification = 0;
            WorkflowPhase phase = WorkflowPhase.Preparation;
            var progress = new NonfictionWork.Progress<ProcessingProgress>(p => phase = p.Phase ?? phase);
            var ask = SceneRetelling.Local(model, () =>
            {
                if (phase == WorkflowPhase.Writing) Interlocked.Increment(ref writing);
                else if (phase == WorkflowPhase.Verification) Interlocked.Increment(ref verification);
                else throw new InvalidOperationException("Запрос при подготовке сохранённой карты.");
            });
            var result = await SceneRetelling.Run(root,sample,"50",false,modelId,1,ask,progress,default,compact);
            using var timing = JsonDocument.Parse(ResultStore.ReadText(Path.Combine(run,"50","timing.json")));
            var data = timing.RootElement;
            if (!data.GetProperty("CachedMap").GetBoolean()) throw new InvalidDataException("Карта была пересчитана.");
            var report = new { Compact=compact, Source=text.Length, Scenes=excerpt.Length, modelId,
                Seconds=data.GetProperty("Seconds").GetProperty("Написание").GetDouble(),
                WritingRequests=writing, ReviewRequests=verification, result.Target, result.Actual,
                VerbatimCharacters=data.GetProperty("VerbatimCharacters").GetInt32(),
                Ready=ResultReadiness.Ready(result), Run=run };
            reports.Add(report);
            Console.WriteLine(JsonSerializer.Serialize(report));
            ResultStore.Write(Path.Combine(root,"comparison.json"),reports);
            if (result.Parts.SelectMany(p => p.Paragraphs).Any(p => RetellingPlanning.Evidence(result,p.Sources).Length == 0))
                throw new InvalidDataException("В пересказе потеряна привязка к оригиналу.");
        }
        var variants = LibraryCatalog.Scan(root).Variants;
        if (!variants.Any(v=>v.Method==SceneRetelling.CompactMethod) || !variants.Any(v=>v.Method=="retelling"))
            throw new InvalidDataException("Два варианта не появились в библиотеке.");
    }
}
