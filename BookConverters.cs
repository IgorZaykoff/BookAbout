// Приводит входные форматы к представлению, которое читает BookReader. При экспорте сохраняет адреса
// цитат для перехода из переработки к оригиналу.

using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BookForm;

internal static partial class BookConverters
{
    internal const string OpenFilter = "Книги и документы|*.fb2;*.txt;*.pdf;*.docx;*.html;*.htm;*.epub;*.djvu;*.djv|" +
        "FictionBook|*.fb2|Текст|*.txt|PDF|*.pdf|Word|*.docx|HTML|*.html;*.htm|EPUB|*.epub|DjVu|*.djvu;*.djv";
    internal const string ExportFilter = "FictionBook (*.fb2)|*.fb2|PDF (*.pdf)|*.pdf|Word (*.docx)|*.docx|" +
        "HTML (*.html)|*.html|EPUB (*.epub)|*.epub|DjVu (*.djvu)|*.djvu";
    internal static readonly string[] ExportExtensions = [".fb2", ".pdf", ".docx", ".html", ".epub", ".djvu"];

    internal static BookDocument Import(string path, CancellationToken token)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        string fallbackTitle = Path.GetFileNameWithoutExtension(path);
        using var temp = new ConversionFolder();
        string fb2 = temp.File("canonical.fb2");
        string note;
        if (extension is ".pdf" or ".djvu" or ".djv")
        {
            string text = temp.File("pages.txt");
            ExtractText(path, extension, text, temp.Path, token);
            note = SavePages(text, fb2, fallbackTitle, extension);
        }
        else
        {
            string format = extension switch
            {
                ".html" or ".htm" => "html-raw_html",
                ".epub" => "epub",
                ".docx" => "docx",
                _ => throw new InvalidDataException("Выберите FB2, TXT, PDF, DOCX, HTML, EPUB или DjVu.")
            };
            Run("pandoc", ["--sandbox", "-f", format, "-t", "fb2", "-s", "-o", fb2, path], temp.Path, token);
            note = "Ссылки открывают сохранённое текстовое представление документа.";
            if (extension is ".html" or ".htm") note += " Внешние ресурсы страницы пропущены.";
        }
        token.ThrowIfCancellationRequested();
        var book = BookReader.ReadCanonical(fb2, path);
        return book with { ImportNote = note, ConvertedFb2 = File.ReadAllBytes(fb2) };
    }

    internal static void ExportBook(string root, LibraryBook book, IEnumerable<LibraryVariant> selection,
        string destination, CancellationToken token)
    {
        destination = Path.GetFullPath(destination);
        string extension = Path.GetExtension(destination).ToLowerInvariant();
        if (!ExportExtensions.Contains(extension)) throw new InvalidDataException("Неподдерживаемый формат экспорта книги.");
        using var temp = new ConversionFolder();
        string from = Fb2Export.ExportBook(root, book, selection, temp.Path, token);
        string finished = temp.File("book" + extension);
        if (extension == ".fb2")
        {
            Publish(from, destination, token);
            return;
        }
        string[] anchorFilter = PreserveCitationAnchors(from, temp);
        if (extension is ".pdf" or ".djvu")
        {
            string pdf = temp.File("book.pdf");
            string markup = temp.File("book.typ");
            Run("pandoc", ["--sandbox", "-f", "fb2", "-t", "typst", "-s", ..anchorFilter, "--extract-media=media",
                "-V", "mainfont=Arial", "-o", markup, from], temp.Path, token);
            Run("typst", ["compile", "--root", temp.Path, markup, pdf], temp.Path, token);
            if (extension == ".djvu") ConvertToDjvu(pdf, finished, temp, token);
        }
        else
        {
            string format = extension[1..];
            string[] options = format == "html" ? ["--embed-resources"] : [];
            Run("pandoc", ["--sandbox", "-f", "fb2", "-t", format, "-s", ..anchorFilter, ..options, "-o", finished, from], temp.Path, token);
        }
        Publish(finished, destination, token);
    }

    // Pandoc's FB2 reader preserves links but drops the id attribute of a paragraph.
    // Mark the citation targets in the temporary FB2 and restore them as Pandoc spans.
    private static string[] PreserveCitationAnchors(string fb2, ConversionFolder temp)
    {
        var doc = XDocument.Load(fb2);
        XNamespace ns = doc.Root!.Name.Namespace;
        XNamespace xlink = "http://www.w3.org/1999/xlink";
        var ids = doc.Descendants(ns + "a")
            .Where(a => a.Value.StartsWith(Fb2Export.ExportSourceLabel, StringComparison.Ordinal))
            .Select(a => (string?)a.Attribute(xlink + "href"))
            .Where(href => href?.StartsWith('#') == true).Select(href => href![1..])
            .ToHashSet(StringComparer.Ordinal);
        var targets = doc.Descendants(ns + "p").Where(p => (string?)p.Attribute("id") is { } id && ids.Contains(id)).ToArray();
        if (targets.Length == 0) return [];
        string marker = "BookAboutAnchor" + Guid.NewGuid().ToString("N");
        for (int i = 0; i < targets.Length; i++)
            targets[i].AddFirst(new XElement(ns + "strong", marker + (i + 1)), " ");
        var luaIds = string.Join(", ", targets.Select(target => LuaString(target.Attribute("id")!.Value)));
        doc.Save(fb2);
        string script = temp.File("bookabout-anchors.lua");
        File.WriteAllText(script, $$"""
            local ids = { {{luaIds}} }
            function Strong(item)
              if #item.content ~= 1 or item.content[1].t ~= "Str" then return end
              local number = item.content[1].text:match("^{{marker}}(%d+)$")
              local id = number and ids[tonumber(number)]
              if id then return pandoc.Span({}, pandoc.Attr(id)) end
            end
            """);
        return ["--lua-filter", script];
    }

    private static string LuaString(string value) =>
        "\"" + string.Concat(Encoding.UTF8.GetBytes(value).Select(b => "\\" + b.ToString("D3", System.Globalization.CultureInfo.InvariantCulture))) + "\"";

    private static void ExtractText(string input, string extension, string output, string work, CancellationToken token)
    {
        if (extension == ".pdf") Run("pdftotext", ["-enc", "UTF-8", input, output], work, token);
        else Run("djvutxt", [input, output], work, token);
    }

    private static string[] Pages(string file)
    {
        string text = File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n").Replace('\r', '\n');
        var pages = text.Split('\f');
        return pages.Length > 1 && string.IsNullOrWhiteSpace(pages[^1]) ? pages[..^1] : pages;
    }

    private static string SavePages(string textFile, string fb2, string title, string extension)
    {
        XNamespace ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
        var pages = Pages(textFile);
        int skipped = 0;
        var body = new XElement(ns + "body");
        for (int i = 0; i < pages.Length; i++)
        {
            string clean = new(pages[i].Where(c => c >= ' ' || c is '\n' or '\t').ToArray());
            if (!clean.Any(char.IsLetterOrDigit)) { skipped++; continue; }
            var paragraphs = BlankLine().Split(clean.Trim())
                .Select(p => Whitespace().Replace(p, " ").Trim()).Where(p => p.Length > 0);
            body.Add(new XElement(ns + "section",
                new XElement(ns + "title", new XElement(ns + "p", $"Страница {i + 1}")),
                paragraphs.Select(p => new XElement(ns + "p", p))));
        }
        if (!body.HasElements)
            throw new InvalidDataException($"{extension[1..].ToUpperInvariant()} без извлекаемого текста. Распознайте скан (OCR) и повторите импорт.");
        new XDocument(new XElement(ns + "FictionBook",
            new XElement(ns + "description", new XElement(ns + "title-info",
                new XElement(ns + "genre", "other"), new XElement(ns + "book-title", title),
                new XElement(ns + "lang", "ru"))), body)).Save(fb2);
        return "Импортирован текстовый слой со страницами." +
            (skipped == 0 ? "" : $" Страниц без извлекаемого текста: {skipped}.");
    }

    [GeneratedRegex(@"\n(?:[ \t]*\n)+")]
    private static partial Regex BlankLine();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
