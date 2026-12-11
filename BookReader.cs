// Читает книгу в единую модель с абзацами и границами. В FB2 основной текст и примечания разбираются
// раздельно, поскольку их координаты имеют разное назначение.

using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BookForm;

public sealed record BookDocument(string Path, string Title, string Author, string Text, string Notes,
    TextParagraph[]? Paragraphs = null, NaturalBoundary[]? Boundaries = null, BookParagraphFormat[]? Formatting = null)
{
    public BookImportCleanup? ImportCleanup { get; init; }
    public string? ImportNote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludesOpeningEpigraph { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal byte[]? ConvertedFb2 { get; init; }
}

public static class BookReader
{
    static BookReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static BookDocument Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = System.IO.Path.GetFullPath(path);
        var extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".fb2" or ".txt"))
        {
            try { return BookConverters.Import(path, token); }
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException)
            { throw new InvalidDataException($"Импорт «{System.IO.Path.GetFileName(path)}» ({extension}): {e.Message}",e); }
        }
        return ReadNative(path, path, extension);
    }

    internal static BookDocument ReadCanonical(string canonicalPath, string sourcePath, bool includeOpeningEpigraph = false) =>
        ReadNative(canonicalPath, sourcePath, ".fb2", includeOpeningEpigraph);

    private static BookDocument ReadNative(string path, string sourcePath, string extension, bool includeOpeningEpigraph = false)
    {
        bool converted = path != sourcePath;
        string title = System.IO.Path.GetFileNameWithoutExtension(sourcePath), author = "", text, notes = "";
        BookStructure? structure = null;
        BookImportCleanup? cleanup = null;
        var formatting = new List<BookParagraphFormat>();
        if (extension == ".fb2")
        {
            try
            {
                // Read bytes, not a predecoded string: XML declares its own encoding.
                using var stream = File.OpenRead(path);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 128 * 1024 * 1024
                });
                var document = XDocument.Load(reader);
                var root = document.Root;
                if (root?.Name.LocalName != "FictionBook")
                    throw new InvalidDataException("Это не книга FictionBook (FB2).");
                var ns = root.Name.Namespace;
                var info = root.Element(ns + "description")?.Element(ns + "title-info");
                if (info?.Element(ns + "book-title")?.Value.Trim() is { Length: > 0 } name &&
                    (!converted || name != "Untitled"))
                    title = name;
                if (converted) info?.SetElementValue(ns + "book-title", title);
                author = string.Join(", ", info?.Elements(ns + "author").Select(a =>
                {
                    var name = string.Join(" ", new[] { "first-name", "middle-name", "last-name" }
                        .Select(p => a.Element(ns + p)?.Value.Trim()).Where(s => !string.IsNullOrEmpty(s)));
                    return name.Length > 0 ? name : a.Element(ns + "nickname")?.Value.Trim() ?? "";
                }).Where(s => s.Length > 0) ?? []);
                var bodies = root.Elements(ns + "body").ToArray();
                static bool IsNotes(XElement body) => body.Attribute("name")?.Value.ToLowerInvariant()
                    is "notes" or "comments" or "footnotes";
                var separated = Fb2FrontMatter.Separate(bodies.Where(b => !IsNotes(b)).ToArray(), info, includeOpeningEpigraph);
                cleanup = separated.Cleanup;
                structure = BookStructure.FromFb2(separated.Bodies, formatting);
                text = structure.Text;
                notes = string.Join("\n\n", bodies.Where(IsNotes).Select(ReadBody));
            }
            catch (XmlException ex)
            {
                throw new InvalidDataException($"Повреждён FB2: ошибка XML в строке {ex.LineNumber}, столбце {ex.LinePosition}.", ex);
            }
        }
        else text = Decode(File.ReadAllBytes(path));
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("В книге нет основного текста.");
        structure ??= BookStructure.FromText(text);
        return new(sourcePath, title, author, structure.Text, notes, structure.Paragraphs, structure.Boundaries, formatting.ToArray())
            { ImportCleanup = cleanup, IncludesOpeningEpigraph = includeOpeningEpigraph };
    }

    internal static IEnumerable<XElement> TextBlocks(XElement body)
    {
        static bool IsBlock(XElement e) => e.Name.LocalName is "p" or "v" or "subtitle" or "text-author" or "td" or "th";
        // Inline emphasis and links remain in the paragraph; each paragraph is emitted once.
        return body.Descendants().Where(e => (IsBlock(e) && !e.Descendants().Any(IsBlock)) || e.Name.LocalName == "empty-line");
    }
    private static string ReadBody(XElement body)=>string.Join("\n",TextBlocks(body).Select(e=>Regex.Replace(e.Value,@"\s+"," ").Trim()));

    private static string Decode(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return new UTF32Encoding(true, true).GetString(bytes, 4, bytes.Length - 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1251).GetString(bytes); }
    }
}
