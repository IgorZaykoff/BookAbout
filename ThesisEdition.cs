// Собирает редакцию тезисов из готовых материалов. Перед публикацией определяет, достаточно ли данных
// для чтения.

namespace BookForm;

public sealed record ThesisEditionRow(string Kind, string Text, int[] SourceParagraphs);
public sealed record ThesisEditionSection(string Title, ThesisEditionRow[] Rows, bool ReferenceSection = false);

public static class ThesisEdition
{
    public const string Mode = "book-theses";
    public const string Method = "thesis-edition";
    public const string Version = "thesis-edition-v1";

    internal static bool Ready(RetellingResult result) =>
        result.Version == Version && result.Complete && result.Completed == result.Total &&
        result.Parts.Length > 0 && result.Parts.Length == result.Total &&
        result.Parts.All(part => part.Reviewed && part.Paragraphs.Length > 0 &&
            part.Paragraphs.All(paragraph => paragraph.Sources.Length > 0 && paragraph.IntegrityChecked));

    internal static RetellingResult Compose(BookDocument book, ThesisEditionSection[] sections)
    {
        string bookId = ResultStore.BookId(book);
        var original = BookStructure.For(book).Paragraphs;
        var chapterOrder = original.Where(p => p.Chapter.Length > 0).Select(p => p.Chapter).Distinct().ToArray();
        if (sections.Length == 0 || !sections.Select(section => section.Title).SequenceEqual(chapterOrder))
            throw new InvalidDataException("Переложение должно содержать все разделы оригинала в исходном порядке.");

        var citations = new Dictionary<int, KinshipCitation>();
        string Link(int number, string chapter)
        {
            if (number <= 0 || number > original.Length || original[number - 1].Chapter != chapter)
                throw new InvalidDataException($"Абзац {number} не входит в раздел «{chapter}».");
            if (!citations.TryGetValue(number, out var cite))
            {
                var paragraph = original[number - 1];
                cite = new(bookId, 0, number, number, 1, paragraph.Start, paragraph.End,
                    book.Text[paragraph.Start..paragraph.End].TrimEnd(), "thesis-edition");
                citations.Add(number, cite);
            }
            return $"s:{cite.SentenceNumber}:{cite.Start}:{cite.End}";
        }

        var parts = sections.Select((section, index) =>
        {
            if (section.Rows.Length == 0 || section.Rows[0].Kind != "Т" || !section.ReferenceSection &&
                section.Rows.Select((row, i) => (row, i)).Any(entry => entry.row.Kind == "Т" &&
                    (entry.i == section.Rows.Length - 1 || section.Rows[entry.i + 1].Kind == "Т")))
                throw new InvalidDataException($"В разделе «{section.Title}» есть тезис без опор.");
            var paragraphs = section.Rows.Select(row =>
            {
                string label = row.Kind switch
                {
                    "Т" => "",
                    "П" => "Подводка",
                    "А" => "Аргумент",
                    "Е" => "Пример",
                    "О" => "Оговорка",
                    _ => throw new InvalidDataException($"Неизвестный вид опоры «{row.Kind}».")
                };
                if (string.IsNullOrWhiteSpace(row.Text) || row.SourceParagraphs.Length == 0)
                    throw new InvalidDataException($"Нет текста или опоры в разделе «{section.Title}».");
                return new RetellingParagraph(label.Length == 0 ? row.Text : $"{label}. {row.Text}",
                    row.SourceParagraphs.Distinct().Select(number => Link(number, section.Title)).ToArray())
                {
                    FormatKind = label.Length == 0 ? "thesis-heading" : "thesis-support",
                    IntegrityChecked = true
                };
            }).ToArray();
            return new RetellingPart($"chapter-{index + 1}", section.Title, 0, paragraphs, [], true);
        }).ToArray();

        return new(Version, bookId, ResultStore.Hash(book.Text), Mode, book.Text.Length, 0,
            parts.Length, parts.Length, true, parts, [], citations.Values.OrderBy(c => c.Start).ToArray(), []);
    }
}

public static partial class LibraryCatalog
{
    public static LibraryVariant PublishThesisEdition(string root, BookDocument book,
        string provider, string model, ThesisEditionSection[] sections)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Укажите поставщика и модель переложения.");
        var result = ThesisEdition.Compose(book, sections);
        string editionKey = ResultStore.Hash($"{provider}|{model}");
        string id = ResultStore.Hash($"{result.BookId}|{ThesisEdition.Method}|{editionKey}");
        string run = Path.Combine(root, "books", result.BookId, "thesis-editions", editionKey);
        string revision = ResultStore.Hash(System.Text.Json.JsonSerializer.Serialize(result, ResultStore.Json));
        string path = Path.Combine(run, revision, "result.json");
        string snapshot = Path.Combine(root, "library", "results", revision + ".json");
        LibraryStage[] stages =
        [
            new("writing", "Тезисы и опоры", provider, model),
            new("verification", "Повторная сверка с оригиналом", provider, model)
        ];
        lock (Gate)
        {
            ResultStore.SaveBook(root, book);
            if (!File.Exists(path)) ResultStore.Write(path, result);
            if (!File.Exists(snapshot)) ResultStore.Write(snapshot, result);
            var variant = new LibraryVariant(id, result.BookId, ThesisEdition.Method, ThesisEdition.Mode,
                stages, Relative(root, run), Relative(root, path), Relative(root, snapshot),
                result.Version, result.Actual, ResultReadiness.Status(result), File.GetLastWriteTimeUtc(path));
            var package = Fb2Export.Ensure(root, variant, result);
            if (package.Warnings.Any(warning => warning.StartsWith("Абзацев без подтверждённой связи", StringComparison.Ordinal)))
                throw new InvalidDataException("Часть тезисов не удалось связать с оригиналом.");
            if (IsRemoved(root, id)) File.Delete(RemovedPath(root, id));
            SaveEntry(root, variant);
            return variant;
        }
    }
}
