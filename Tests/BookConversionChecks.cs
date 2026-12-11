// Кириллический документ и редакции тезисов проходят преобразование формата. Проверяются заголовки,
// текст и адреса оригинала после повторного открытия.

using BookForm;

static class BookConversionChecks
{
    internal static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        string input = Path.Combine(root, "Исходный текст.html");
        string body = string.Join("", Enumerable.Range(1, 70)
            .Select(i => $"<p>Проверка страницы и кириллицы. Абзац {i} содержит утверждение и его обоснование.</p>"));
        File.WriteAllText(input, "<!doctype html><html lang='ru'><head><meta charset='utf-8'>" +
            "<title>Книга о наблюдениях</title></head><body><h1>Глава первая</h1><p>Давление измеряется в паскалях.</p>" +
            body + "<h1>Итоги</h1><p>Завершающее утверждение сохраняется.</p></body></html>");
        var imported = BookReader.Read(input);
        assert(imported.Path == input && imported.Title == "Книга о наблюдениях" &&
            imported.Paragraphs!.Any(p => p.Heading) && imported.Text.Contains("Давление измеряется в паскалях."),
            "HTML did not preserve the original path, Cyrillic, title and sections");
        string library = Path.Combine(root, "library");
        string folder = ResultStore.SaveBook(library, imported);
        assert(File.Exists(Path.Combine(folder, "source.fb2")), "Converted canonical source was not saved");
        var book = LibraryCatalog.LoadIndex(library).Books.Single();
        foreach (string extension in BookConverters.ExportExtensions)
        {
            await test("book_conversion_roundtrip_" + extension[1..], () =>
            {
                string path = Path.Combine(root, "Готовый файл" + extension);
                BookConverters.ExportBook(library, book, [], path, default);
                var restored = BookReader.Read(path);
                assert(restored.Path == path && restored.Text.Contains("Давление измеряется в паскалях.") &&
                    restored.Text.Contains("Завершающее утверждение сохраняется."), "Roundtrip lost text or pages");
                if (extension is ".pdf" or ".djvu")
                    assert(restored.Text.Contains("Страница 2"), "Multi-page import lost page boundaries");
                return Task.CompletedTask;
            });
        }
        await test("book_conversion_exports_selected_theses_with_source_links", async () =>
        {
            var reader = new NonfictionGraphChecks.SemanticFixture((prompt, input) =>
            {
                if (prompt == NonfictionParts.BoundaryReviewPrompt) return new NonfictionParts.BoundaryReview([]);
                if (prompt == NonfictionPartReading.ReviewPrompt) return new NonfictionPartReading.Review(true, "Проверены строки контрольного текста.");
                var rows = input.GetProperty("core").EnumerateArray().ToArray();
                var pressure = rows.SingleOrDefault(r => r.GetProperty("text").GetString()!.Contains("измеряется в паскалях"));
                var theses = pressure.ValueKind == System.Text.Json.JsonValueKind.Undefined ? [] :
                    new[] { new NonfictionPartReading.Thesis("Давление измеряют в паскалях.", "definition", "Автор", "author",
                        "", [pressure.GetProperty("id").GetInt32()]) };
                var other = rows.Select(r => r.GetProperty("id").GetInt32()).Except(theses.SelectMany(t => t.Sources)).ToArray();
                var details = other.Length == 0 ? [] : new[] { new NonfictionPartReading.Detail("omit", "", "Автор",
                    other, 0, "Служебный текст контрольного импорта.") };
                return new NonfictionPartReading.Reading("Мера давления", theses, details, []);
            });
            var generated = await NonfictionGraphPipeline.Run(library, imported, NonfictionGraphPipeline.Original, 0, null, default,
                preparation: NonfictionGraphChecks.Preparation(reader) with { Settings = new ChunkSettings(1000) });
            assert(Nonfiction.Ready(generated), "Semantic work did not reach the normal export path.");
            var variant = LibraryCatalog.LoadIndex(library).Variants.Single(v => v.Mode == Nonfiction.Mode);
            string path = Path.Combine(root, "Тезисы и оригинал.html");
            BookConverters.ExportBook(library, book, [variant], path, default);
            string html = File.ReadAllText(path);
            var sources = System.Text.RegularExpressions.Regex.Matches(html, "href=\"#([^\"]+)\">Источник 1</a>");
            assert(sources.Count > 0 && sources.All(m => html.Contains("id=\"" + m.Groups[1].Value + "\"")),
                "Export lost an internal link to the exact source");
        });
        await test("book_conversion_cancel_preserves_destination", () =>
        {
            string existing = Path.Combine(root, "existing.fb2");
            File.WriteAllText(existing, "existing content");
            try { BookConverters.ExportBook(library, book, [], existing, new CancellationToken(true)); }
            catch (OperationCanceledException)
            {
                assert(File.ReadAllText(existing) == "existing content", "Cancellation overwrote a file");
                return Task.CompletedTask;
            }
            throw new Exception("Cancellation was ignored");
        });
    }
}
