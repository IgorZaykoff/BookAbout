// Охватывает отметки о проверке результата и изоляцию книг при удалении. В тестовой библиотеке
// соседняя книга служит контролем сохранности.

using BookForm;
using System.Xml.Linq;

internal static class ImprovementAuditChecks
{
    internal static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("unchecked_result_requires_an_explicit_review_status", () =>
        {
            var document = new NonfictionDocument(Nonfiction.PartsPolicy, "fixture", "", [], [],
                [], [], [], [], [], [], [], "") { LiteraryPolicy = NonfictionUnchecked.Policy };
            var empty = new RetellingResult(Nonfiction.PartsVersion, "fixture", "", Nonfiction.Mode,
                100, 0, 0, 0, true, [], [], [], []) { Nonfiction = document };
            assert(!ResultReadiness.Ready(empty) && ResultReadiness.Status(empty) == "Ошибка получения текста",
                "An empty experimental result was treated as verified");
            return Task.CompletedTask;
        });
        await test("delete_book_removes_private_graph_and_keeps_other_books", () =>
        {
            string data = Path.Combine(root, "remove");
            var first = SaveText(data, "Первая", "Проверка удаления.", root);
            var second = SaveText(data, "Вторая", "Отдельная книга.", root);
            var books = LibraryCatalog.LoadIndex(data).Books;
            string firstGraph = Path.Combine(LibraryCatalog.BookExperimentsFolder(data, books.Single(b => b.Title == "Первая").Id), "graph.json");
            string secondGraph = Path.Combine(LibraryCatalog.BookExperimentsFolder(data, books.Single(b => b.Title == "Вторая").Id), "graph.json");
            string shared = Path.Combine(data, "fragment-boundaries", "shared.json");
            foreach (string path in new[] { firstGraph, secondGraph, shared }) ResultStore.Text(path, "{}");
            LibraryCatalog.DeleteBook(data, books.Single(b => b.Title == "Первая"));
            assert(!File.Exists(firstGraph) && File.Exists(secondGraph) && File.Exists(shared), "Wrong graph data removed");
            assert(File.Exists(first) && File.Exists(second) && LibraryCatalog.LoadIndex(data).Books.Single().Title == "Вторая",
                "An external source or another book was removed");
            return Task.CompletedTask;
        });
        await test("combined_export_preserves_two_distinct_edited_sources", () =>
        {
            string data = Path.Combine(root, "linked");
            SaveText(data, "Источники", "Общий исходный текст.", root);
            var book = LibraryCatalog.LoadIndex(data).Books.Single();
            var variants = new List<LibraryVariant>();
            XNamespace ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
            XNamespace xlink = "http://www.w3.org/1999/xlink";
            for (int version = 1; version <= 2; version++)
            {
                string folder = Path.Combine(data, "fixture", version.ToString());
                string left = Path.Combine(folder, "left.fb2"), right = Path.Combine(folder, "right.fb2"), map = Path.Combine(folder, "links.json");
                var writer = new LibraryStage("writing", "Тезисы", "LM Studio", "fixture");
                var variant = LibraryCatalog.BeginThesisAttempt(data, book.Id, version == 2, writer, "");
                Write(left, "workspace-source-1", $"Исправленная редакция {version}.");
                Write(right, "workspace-result-1", $"Тезис {version}.");
                ResultStore.Write(map, new ReaderTraceManifest(3, book.Id, 0, 0, left, right,
                    [new("workspace-result-1", ["workspace-source-1"])]));
                LibraryCatalog.SaveThesisAttempt(data, variant, writer, "Готов", "", new(left, right, map, []));

                void Write(string path, string id, string text) => ResultStore.Text(path,
                    new XElement(ns + "FictionBook", new XElement(ns + "body", new XElement(ns + "section",
                        new XElement(ns + "p", new XAttribute("id", id), text)))).ToString());
            }
            variants.AddRange(LibraryCatalog.LoadIndex(data).Variants.Where(LibraryCatalog.IsThesisAttempt));
            var exported = XDocument.Load(Fb2Export.ExportBook(data, book, variants, root));
            var ids = exported.Descendants().Where(element => element.Attribute("id") != null)
                .ToDictionary(element => (string)element.Attribute("id")!);
            var links = exported.Descendants(ns + "a").Where(link => link.Value == "Источник 1").ToArray();
            assert(links.Length == 2, "One of the two editions lost its source link");
            for (int version = 1; version <= 2; version++)
            {
                var link = links.Single(a => a.Parent!.Value.StartsWith($"Тезис {version}.", StringComparison.Ordinal));
                string target = link.Attribute(xlink + "href")!.Value[1..];
                assert(ids[target].Value == $"Исправленная редакция {version}.", "Link pointed to another edition");
            }
            assert(exported.Descendants(ns + "p").Any(p => p.Value == "Общий исходный текст."), "Original missing");
            return Task.CompletedTask;
        });
        await test("cached_graph_boundaries_are_shared_and_depend_on_embedding_selection", async () =>
        {
            const string text = "Первый абзац.\nВторой абзац.";
            string data = Path.Combine(root, "graph-cache");
            int end = FragmentBoundaries.Scope(text, 100)[^1].End;
            const int target = 500;
            var models = new FragmentBoundaries.GraphBoundaryModels("embedding-old", "gemma-12b");
            ResultStore.Write(FragmentBoundaries.GraphSelectionPath(data, models.Embedding), models);
            var cache = FragmentBoundaries.Location(text, end, target, data, models.Embedding, models.Reviewer);
            FragmentBoundaries.Fragment[] expected = [new(1, 3, 0, end)];
            ResultStore.Write(cache.Final, new FragmentBoundaries.Plan(expected, expected, [""], [0]));
            var progress = new Progress<string>();
            int catalogCalls = 0;
            Task<LocalModels> Catalog(CancellationToken _)
            {
                catalogCalls++;
                throw new InvalidOperationException("catalog fixture");
            }

            var restored = await FragmentBoundaries.PrepareForGraph(text, 100, target, data, models.Embedding, Catalog, progress, default);
            assert(restored.SequenceEqual(expected) && catalogCalls == 0, "Resolved boundaries need network access");
            try
            {
                await FragmentBoundaries.PrepareForGraph(text, 100, target, data, "embedding-new", Catalog, progress, default);
                throw new Exception("A change of embedder reused earlier boundaries");
            }
            catch (InvalidOperationException e) when (e.Message == "catalog fixture")
            {
                assert(catalogCalls == 1, "The new embedder was not resolved");
            }
        });
        await test("android_export_respects_reader_entry_and_total_limits", () =>
        {
            const long mib = 1024 * 1024;
            assert(ThesisPackage.FitsEntries([64 * mib, 47 * mib, mib]), "Reader's exact limit was rejected");
            assert(!ThesisPackage.FitsEntries([64 * mib + 1, 1, 1]) &&
                !ThesisPackage.FitsEntries([64 * mib, 48 * mib, 1]), "Reader's limits were not enforced");
            return Task.CompletedTask;
        });
    }

    private static string SaveText(string data, string title, string text, string root)
    {
        string path = Path.Combine(root, title + ".txt");
        File.WriteAllText(path, text);
        ResultStore.SaveBook(data, BookReader.Read(path));
        return path;
    }
}
