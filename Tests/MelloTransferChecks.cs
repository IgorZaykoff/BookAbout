// Сопоставляет перенесённые алгоритмы на сохранённых данных и в отдельном живом прогоне. Результат
// привязан к книге, переданной при запуске.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using BookForm;

internal static class MelloTransferChecks
{
    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidDataException(message);
    }

    internal static async Task Saved(string output, string source)
    {
        string root = Path.Combine(output,"library");
        var files = Directory.GetFiles(Path.Combine(source,"library","variants"),"*.json");
        var variants = files.Select(ResultStore.Read<LibraryVariant>).Where(v=>v.Status=="Готов").ToArray();
        var summaries = Directory.GetDirectories(Path.Combine(source,"books"))
            .Select(folder=>Path.Combine(folder,"library-book.json")).Where(File.Exists)
            .Select(ResultStore.Read<LibraryBook>).ToArray();
        var report = new List<object>();
        string snapshotEvidence = Path.Combine("library","results","evidence.jsonl");
        if (File.Exists(Path.Combine(source,snapshotEvidence))) Copy(snapshotEvidence);
        foreach (var book in summaries)
        {
            var versions = variants.Where(v=>v.BookId == book.Id && v.Mode != QuickAbout.Mode).ToArray();
            if (versions.Length == 0) continue;
            var oldFolder = LibraryCatalog.Resolve(source,book.Folder);
            var newFolder = Path.Combine(root,book.Folder);
            Directory.CreateDirectory(newFolder);
            foreach (string name in new[] {"book.json","library-book.json","source.fb2","evidence.jsonl"})
            {
                string old = Path.Combine(oldFolder,name);
                if (File.Exists(old)) File.Copy(old,Path.Combine(newFolder,name),true);
            }

            var staged = new List<(LibraryVariant Variant, ReaderEditions.Edition Edition)>();
            foreach (var variant in versions)
            {
                foreach (string file in new[] {variant.ResultFile,variant.SnapshotFile}.Where(p=>p.Length>0))
                    Copy(file);
                if (LibraryCatalog.IsThesisAttempt(variant))
                    foreach (string name in new[] {"original.fb2","retelling.fb2"})
                        Copy(Path.Combine(Path.GetDirectoryName(variant.ResultFile)!,name));
                LibraryCatalog.RegisterManualEdition(root,variant);
                var parent = ReaderEditions.Read(Fb2Export.Ensure(root,variant));
                var selected = parent.Rows.First(row=>row.Link.SourceIds.Length>0 && row.Text.Length>80);
                string previousText = selected.Text;
                string changed = previousText + " [проверка редакции]";
                string parentHash = ResultStore.Hash(ResultStore.ReadText(parent.Package.RetellingPath));
                var revision = ReaderEditions.Save(root,variant,new Dictionary<string,string> { [selected.Id]=changed });
                var published = ReaderEditions.Read(Fb2Export.Ensure(root,revision));
                Check(parentHash == ResultStore.Hash(ResultStore.ReadText(parent.Package.RetellingPath)), "Родительская версия изменилась.");
                Check(revision.ParentVariantId == variant.Id && published.Rows.Length == parent.Rows.Length, "Редакция потеряла родителя или абзацы.");
                foreach (var (before,after) in parent.Rows.Zip(published.Rows))
                    Check(before.Id == after.Id && before.Link.SourceIds.SequenceEqual(after.Link.SourceIds) &&
                        after.Text == (after.Id == selected.Id ? changed : before.Text) &&
                        after.Link.SourceEdited == (after.Id == selected.Id), "Редакция изменила соседний абзац или потеряла точную привязку.");

                var comparison = new ReaderEditions.Comparison(parent,published).At(selected);
                Check(comparison.Original.Length>0 && comparison.Other.Any(row=>row.Text==changed), "Сравнение не нашло исправленный абзац.");
                string archive = Path.Combine(output,revision.Id+".thesis");
                ThesisPackage.Export(root,book,revision,archive,default);
                using (var zip = ZipFile.OpenRead(archive))
                    Check(new[] {"theses.fb2","transcript.fb2","links.json"}.All(name=>(zip.GetEntry(name)?.Length??0)>0),
                        "Экспорт для планшета потерял один из элементов.");
                File.Delete(Path.Combine(root,"library","variants",revision.Id+".json"));
                File.Delete(Path.Combine(root,"library","variant-recovery",revision.Id+".json"));
                Check(LibraryCatalog.LoadIndex(root).Variants.Any(v=>v.Id==revision.Id), "Редакция потерялась при восстановлении каталога.");
                if (staged.Count == 0) await Fb2ReaderChecks.CheckRoundTrip(published.Package);
                staged.Add((variant,parent));
                report.Add(new { book=book.Title, variant.Method, paragraphs=parent.Rows.Length,
                    stored=published.Rows.Length, matched=comparison.Other.Length, portable=true });
            }

            if (staged.Count > 1)
            {
                var pair = new ReaderEditions.Comparison(staged[0].Edition,staged[1].Edition);
                int samePassages = staged[0].Edition.Rows.Count(row=>pair.At(row).Other.Length>0);
                Check(samePassages>0,"Две сохранённые редакции не сопоставились по оригиналу.");
                report.Add(new { book=book.Title, compared=staged[0].Edition.Rows.Length, samePassages });
            }
        }
        string repeated = "Последняя фраза, которую автор оставил в сохранённой части.";
        string beforeSeam = "Связка уже передала важное действие. " + repeated;
        Check(RetellingSeam.TrimDuplicate(beforeSeam,repeated+" Текст продолжается.",repeated) ==
            "Связка уже передала важное действие.", "Дубль на стыке не удалён.");
        Check(RetellingSeam.TrimDuplicate(beforeSeam,repeated,repeated+" "+repeated) == beforeSeam,
            "Удалён осознанный повтор в оригинале.");
        var plot = QuickAboutHints.FromMap(new([
            new(1,"Павел обвиняет Андрея",["Павел"],"Письмо","",2) { Perspective = "слух Павла" },
            new(2,"Андрей открывает коробку",["Андрей"],"Письмо","",4),
            new(3,"Письмо раскрывает правду",["Андрей"],"Письмо","",5)],[]));
        Check(plot is [{Label:"Письмо"}] && plot[0].Excerpts[0].Contains("слух Павла") &&
            plot[0].Excerpts[^1].Contains("раскрывает правду"),"Подсказка смешала последовательность раскрытия или потеряла носителя слуха.");
        string fb2 = Path.Combine(output,"epigraph.fb2");
        ResultStore.Text(fb2,"""
            <FictionBook xmlns="http://www.gribuser.ru/xml/fictionbook/2.0"><description><title-info>
            <book-title>Книга с эпиграфом</book-title></title-info></description><body>
            <epigraph><p>Эпиграф задаёт смысл.</p></epigraph>
            <section><title><p>Глава первая</p></title><p>Здесь начинается рассказ.</p></section>
            </body></FictionBook>
            """);
        var oldBook = BookReader.Read(fb2);
        string newEdition = BookImport.WithOpeningEpigraph(root,fb2,fb2);
        var withE = ResultStore.Read<BookDocument>(Path.Combine(newEdition,"book.json"));
        Check(!oldBook.Text.Contains("Эпиграф задаёт смысл") && withE.Text.Contains("Эпиграф задаёт смысл") &&
            ResultStore.BookId(oldBook) != ResultStore.BookId(withE), "Эпиграф не стал отдельной подготовкой.");
        Check(Fb2Export.PrepareOriginal(newEdition,withE).ParagraphIds.Length==BookStructure.For(withE).Paragraphs.Length,"Эпиграф нарушил навигацию.");
        ResultStore.Write(Path.Combine(output,"saved-results.json"),report);
        foreach (object row in report) Console.WriteLine(JsonSerializer.Serialize(row));
        Console.WriteLine("Стыки, намеренный авторский повтор, отдельная подготовка FB2 и архивы для Android проверены.");

        void Copy(string relative)
        {
            string target = LibraryCatalog.Resolve(root,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(LibraryCatalog.Resolve(source,relative),target,true);
        }
    }

    internal static async Task Live(string output,string source)
    {
        string root = Path.Combine(output,"data");
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",root);
        using var http = NonfictionLocalModel.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = timeout.Token;
        const string modelId = QuickAbout.DefaultLocalModel;
        using var catalog = JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:1234/api/v1/models",token));
        var model = catalog.RootElement.GetProperty("models").EnumerateArray().Single(m=>m.GetProperty("key").GetString()==modelId);
        var config = model.GetProperty("loaded_instances").EnumerateArray().First().GetProperty("config");
        new LocalModelSettings(config.GetProperty("context_length").GetInt32(),config.GetProperty("parallel").GetInt32()).Save(modelId,null);
        var report = new List<object>();
        var summaries = Directory.GetDirectories(Path.Combine(source,"books"))
            .Select(folder=>Path.Combine(folder,"library-book.json")).Where(File.Exists).Select(ResultStore.Read<LibraryBook>).ToArray();
        foreach (var (startTitle, fiction) in new[] { ("Путеводитель",true), ("Пламя",true), ("Иллюзия",false), ("Краткая история денег",false) })
        {
            var summary = summaries.Single(b=>b.Title.StartsWith(startTitle,StringComparison.Ordinal));
            var full = ResultStore.Read<BookDocument>(Path.Combine(source,summary.Folder,"book.json"));
            var paragraphs = BookStructure.For(full).Paragraphs.Where(p=>!p.Heading).ToArray();
            int skip = paragraphs.Length / 6;
            var segment = paragraphs.Skip(skip).TakeWhile(p=>p.End-paragraphs[skip].Start<=4800).ToArray();
            Check(segment.Length>1,"В отрывке слишком мало абзацев.");
            string text = full.Text[segment[0].Start..segment[^1].End];
            var book = new BookDocument("fixture.txt",full.Title,full.Author,text,"");
            ResultStore.SaveBook(root,book);
            var watch = Stopwatch.StartNew();
            int calls = 0;
            int links;
            int characters;
            if (fiction)
            {
                using var local = new KinshipModel(http,"LM Studio",modelId,"",localOutputTokens:4096);
                async Task<string?> Ask(string system,string input,object schema,CancellationToken cancel)
                {
                    Interlocked.Increment(ref calls);
                    string response = await local.ExtractAttempt(system,input,cancel,
                        new {type="object",properties=new { rows=schema },required=new[]{"rows"},additionalProperties=false});
                    using var parsed = JsonDocument.Parse(response);
                    return parsed.RootElement.GetProperty("rows").GetRawText();
                }
                var result = await SceneRetelling.Run(root,book,"50",false,modelId,local.Parallelism,Ask,null,token,compact:true);
                Check(ResultReadiness.Ready(result),"Художественный пересказ не прошёл проверку объёма или привязок.");
                characters = result.Actual;
                links = result.References.Length;
                ResultStore.Text(Path.Combine(output,startTitle+".txt"),result.Text);
            }
            else
            {
                var options = new GraphThesisWorkflow.Options(root,book,text,100,2000,"",modelId,false,100);
                var flow = FastGraphTheses.ForFragments(options,(s,_)=>Task.FromResult(s),
                    (id,n)=>new ThesisModelClient(http,"",id,StageModels.Defaults(),n,null));
                var package = await flow.Fragments(new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{}),token);
                var edition = ReaderEditions.Read(package);
                Check(edition.Rows.Length>0 && edition.Rows.All(row=>row.Link.SourceIds.Length>0),"Тезисы потеряли источники.");
                links = edition.Manifest.Links.Length;
                characters = edition.Rows.Sum(row=>row.Text.Length);
                ResultStore.Text(Path.Combine(output,startTitle+".txt"),string.Join("\n\n",edition.Rows.Select(row=>row.Text)));
                await Fb2ReaderChecks.CheckRoundTrip(package);
                calls = Directory.EnumerateFiles(AppLog.Folder,"inference-receipts.jsonl",SearchOption.AllDirectories).Sum(f=>File.ReadLines(f).Count())
                    - report.OfType<LiveRow>().Sum(row=>row.Requests);
            }
            var item = new LiveRow(book.Title,fiction?"Сжатый пересказ":"Быстрые тезисы по фрагментам",text.Length,characters,links,calls,watch.Elapsed.TotalSeconds);
            Console.WriteLine(JsonSerializer.Serialize(item));
            report.Add(item);
            ResultStore.Write(Path.Combine(output,"live-results.json"),report);
        }
    }

    private sealed record LiveRow(string Book,string Route,int Source,int Characters,int Links,int Requests,double Seconds);
}
