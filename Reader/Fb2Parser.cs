// Разбирает разделы FB2, встроенные изображения и примечания в модель ридера. Идентификаторы элементов
// нужны для навигации и восстановления ссылок.

using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RetellsMello.Fb2Reader.OnePage;

public static partial class Fb2Parser
{
    public static Fb2Book Parse(string path)
    {
        using var stream = File.OpenRead(path);
        using var xml = System.Xml.XmlReader.Create(stream,new System.Xml.XmlReaderSettings{DtdProcessing=System.Xml.DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=128*1024*1024});
        var document = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
        var root = document.Root ?? throw new InvalidDataException("Файл FB2 не содержит корневого элемента.");
        XNamespace fb = root.Name.Namespace;
        XNamespace xlink = "http://www.w3.org/1999/xlink";

        var titleInfo = root.Descendants(fb + "title-info").FirstOrDefault();
        var title = Clean(titleInfo?.Element(fb + "book-title")?.Value) ?? Path.GetFileNameWithoutExtension(path);
        var authors = titleInfo?.Elements(fb + "author")
            .Select(a =>
            {
                var structured = string.Join(" ", new[]
                {
                    Clean(a.Element(fb + "first-name")?.Value),
                    Clean(a.Element(fb + "middle-name")?.Value),
                    Clean(a.Element(fb + "last-name")?.Value),
                }.Where(s => !string.IsNullOrWhiteSpace(s)));
                return string.IsNullOrWhiteSpace(structured)
                    ? Clean(a.Element(fb + "nickname")?.Value) ?? string.Empty
                    : structured;
            })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray() ?? [];

        var book = new Fb2Book
        {
            Title = title,
            Author = string.Join(", ", authors),
            CoverImageId = ImageReference(titleInfo?.Element(fb + "coverpage")?.Element(fb + "image"), xlink),
        };

        ReadBinaries(root, book, fb);
        ReadNotes(root, book, fb);

        var mainBodies = root.Elements(fb + "body").Where(body => !IsNotesBody(body)).ToArray();
        var sequence = 0;
        foreach (var body in mainBodies)
        {
            var directContent = body.Elements()
                .Where(element => element.Name != fb + "section" && element.Name != fb + "title")
                .ToArray();
            if (directContent.Length > 0 || body.Element(fb+"title") is not null)
            {
                var bodyTitle = Clean(string.Join(" ", body.Element(fb + "title")?.Elements(fb + "p").Select(p => p.Value) ?? []))
                                ?? book.Title;
                var chapter = new BookChapter
                {
                    Id = ((string?)body.Attribute("id")) ?? $"body-{++sequence}",
                    Title = bodyTitle,
                    Level = 0,
                    HasExplicitTitle = body.Element(fb + "title") is not null,
                    HasChildSections = body.Elements(fb + "section").Any(),
                    TitleInlines = ParseTitleInlines(body.Element(fb + "title"), fb, xlink),
                    TitleIds = TitleIds(body.Element(fb+"title")),
                };
                foreach (var element in directContent)
                    AddContentElement(chapter, element, ParagraphKind.Normal, fb, xlink);
                if (chapter.Paragraphs.Count > 0 || chapter.TitleIds.Length > 0 || chapter.HasExplicitTitle) book.Chapters.Add(chapter);
            }

            foreach (var section in body.Elements(fb + "section"))
                ParseSection(section, 0, book, fb, xlink, ref sequence);
        }

        if (book.Chapters.Count == 0)
        {
            var chapter = new BookChapter
            {
                Id = "book",
                Title = book.Title,
                Level = 0,
                HasExplicitTitle = true,
                HasChildSections = false,
            };
            foreach (var body in mainBodies)
            foreach (var element in body.Elements())
                AddContentElement(chapter, element, ParagraphKind.Normal, fb, xlink);
            book.Chapters.Add(chapter);
        }

        ClassifyOfficialChapters(book);
        return book;
    }

    // Встроенные ресурсы адресуются идентификаторами FB2. При дальнейшем разборе тело книги ссылается на
    // них через элементы изображения.
    private static void ReadBinaries(XElement root, Fb2Book book, XNamespace fb)
    {
        foreach (var binary in root.Elements(fb + "binary"))
        {
            var id = ((string?)binary.Attribute("id"))?.Trim().TrimStart('#');
            if (string.IsNullOrWhiteSpace(id)) continue;
            var contentType = ((string?)binary.Attribute("content-type"))?.Trim() ?? "application/octet-stream";
            try
            {
                var encoded = WhitespaceRegex().Replace(binary.Value, string.Empty);
                var bytes = Convert.FromBase64String(encoded);
                if (bytes.Length > 0) book.Images[id] = new BookImage(id, contentType, bytes);
            }
            catch (FormatException)
            {
                // A damaged illustration must not make the textual part unreadable.
            }
        }
    }

    private static void ReadNotes(XElement root, Fb2Book book, XNamespace fb)
    {
        foreach (var notesBody in root.Elements(fb + "body").Where(IsNotesBody))
        foreach (var section in notesBody.Descendants(fb + "section"))
        {
            var id = ((string?)section.Attribute("id"))?.Trim();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var noteText = string.Join(" ", section.Descendants(fb + "p").Select(p => Clean(p.Value))).Trim();
            if (!string.IsNullOrWhiteSpace(noteText)) book.Notes[id] = noteText;
        }
    }

    private static void ParseSection(
        XElement section,
        int level,
        Fb2Book book,
        XNamespace fb,
        XNamespace xlink,
        ref int sequence)
    {
        var titleElement = section.Element(fb + "title");
        var title = Clean(string.Join(" ", titleElement?.Elements(fb + "p").Select(p => p.Value) ?? []));
        var hasExplicitTitle = !string.IsNullOrWhiteSpace(title);
        title ??= $"Раздел {book.Chapters.Count + 1}";
        var chapter = new BookChapter
        {
            Id = ((string?)section.Attribute("id"))?.Trim() ?? $"chapter-{++sequence}",
            Title = title,
            Level = level,
            HasExplicitTitle = hasExplicitTitle,
            HasChildSections = section.Elements(fb + "section").Any(),
            TitleInlines = ParseTitleInlines(titleElement, fb, xlink),
            TitleIds = TitleIds(titleElement),
        };
        foreach (var child in section.Elements())
        {
            if (child.Name == fb + "title" || child.Name == fb + "section") continue;
            AddContentElement(chapter, child, ParagraphKind.Normal, fb, xlink);
        }
        book.Chapters.Add(chapter);
        foreach (var nested in section.Elements(fb + "section"))
            ParseSection(nested, level + 1, book, fb, xlink, ref sequence);
    }

    private static void AddContentElement(
        BookChapter chapter,
        XElement element,
        ParagraphKind inheritedKind,
        XNamespace fb,
        XNamespace xlink)
    {
        if (element.Name == fb + "p") AddParagraph(chapter, element, inheritedKind, fb, xlink);
        else if (element.Name == fb + "subtitle") AddParagraph(chapter, element, ParagraphKind.Subtitle, fb, xlink);
        else if (element.Name == fb + "v") AddParagraph(chapter, element, ParagraphKind.Poem, fb, xlink);
        else if (element.Name == fb + "text-author") AddParagraph(chapter, element, ParagraphKind.TextAuthor, fb, xlink);
        else if (element.Name == fb + "date") AddParagraph(chapter, element, ParagraphKind.Date, fb, xlink);
        else if (element.Name == fb + "empty-line") chapter.Paragraphs.Add(new BookParagraph("", ParagraphKind.Empty));
        else if (element.Name == fb + "image") AddImage(chapter, element, xlink);
        else if (element.Name == fb + "table") AddTable(chapter, element, fb, xlink);
        else
        {
            var nextKind = element.Name == fb + "epigraph" ? ParagraphKind.Epigraph
                : element.Name == fb + "cite" ? ParagraphKind.Cite
                : element.Name == fb + "poem" || element.Name == fb + "stanza" ? ParagraphKind.Poem
                : element.Name == fb + "annotation" ? ParagraphKind.Annotation
                : inheritedKind;
            foreach (var child in element.Elements())
                AddContentElement(chapter, child, nextKind, fb, xlink);
        }
    }

    private static void AddParagraph(
        BookChapter chapter,
        XElement element,
        ParagraphKind kind,
        XNamespace fb,
        XNamespace xlink)
    {
        var inlines = ParseInlines(element, fb, xlink);
        var text = Clean(element.Value) ?? string.Empty;
        if (text.Length == 0 && inlines.All(inline => string.IsNullOrWhiteSpace(inline.ImageId))) return;
        var noteLink = element.Descendants(fb + "a")
            .FirstOrDefault(a => string.Equals((string?)a.Attribute("type"), "note", StringComparison.OrdinalIgnoreCase));
        var noteId = ImageReference(noteLink, xlink);
        var id = ((string?)element.Attribute("id"))?.Trim();
        chapter.Paragraphs.Add(new BookParagraph(text, kind, noteId, id, inlines));
    }

    private static void AddImage(BookChapter chapter, XElement element, XNamespace xlink)
    {
        var imageId = ImageReference(element, xlink);
        if (string.IsNullOrWhiteSpace(imageId)) return;
        var alt = ((string?)element.Attribute("alt"))?.Trim() ?? ((string?)element.Attribute("title"))?.Trim();
        chapter.Paragraphs.Add(new BookParagraph(
            alt ?? string.Empty,
            ParagraphKind.Image,
            Id: ((string?)element.Attribute("id"))?.Trim(),
            ImageId: imageId,
            ImageAlt: alt));
    }

    private static void AddTable(BookChapter chapter, XElement element, XNamespace fb, XNamespace xlink)
    {
        var rows = element.Elements(fb + "tr").Select(row => new BookTableRow(
            row.Elements().Where(cell => cell.Name == fb + "td" || cell.Name == fb + "th")
                .Select(cell => new BookTableCell(
                    ParseTableCellInlines(cell, fb, xlink),
                    cell.Name == fb + "th",
                    PositiveInt((string?)cell.Attribute("colspan")),
                    PositiveInt((string?)cell.Attribute("rowspan")),
                    ((string?)cell.Attribute("align"))?.Trim(),cell.DescendantsAndSelf().Attributes("id").Select(a=>a.Value).ToArray()))
                .ToArray())).Where(row => row.Cells.Count > 0).ToArray();
        if (rows.Length == 0) return;
        chapter.Paragraphs.Add(new BookParagraph(
            Clean(element.Value) ?? string.Empty,
            ParagraphKind.Table,
            Id: ((string?)element.Attribute("id"))?.Trim(),
            Table: new BookTable(rows)));
    }

    private static IReadOnlyList<BookInline> ParseTableCellInlines(XElement cell, XNamespace fb, XNamespace xlink)
    {
        var paragraphs = cell.Elements(fb + "p").ToArray();
        if (paragraphs.Length == 0) return ParseInlines(cell, fb, xlink);
        var result = new List<BookInline>();
        for (var index = 0; index < paragraphs.Length; index++)
        {
            if (index > 0) result.Add(new BookInline("\n"));
            result.AddRange(ParseInlines(paragraphs[index], fb, xlink));
        }
        return result;
    }

    private static string[] TitleIds(XElement? title)=>title?.DescendantsAndSelf().Attributes("id").Select(a=>a.Value).ToArray()??[];

    private static IReadOnlyList<BookInline> ParseTitleInlines(XElement? title, XNamespace fb, XNamespace xlink)
    {
        if (title is null) return [];
        var result = new List<BookInline>();
        foreach (var paragraph in title.Elements(fb + "p"))
        {
            if (result.Count > 0) result.Add(new BookInline(" "));
            result.AddRange(ParseInlines(paragraph, fb, xlink));
        }
        return result;
    }

    private static IReadOnlyList<BookInline> ParseInlines(XElement element, XNamespace fb, XNamespace xlink)
    {
        var result = new List<BookInline>();
        foreach (var node in element.Nodes()) AddInlineNode(node, InlineStyle.None, null, result, fb, xlink);
        for (var index = result.Count - 1; index >= 0; index--)
        {
            var item = result[index];
            if (item.ImageId is null) result[index] = item with { Text = WhitespaceRegex().Replace(item.Text, " ") };
        }
        TrimInlineEdges(result);
        return MergeAdjacentInlines(result);
    }

    private static void AddInlineNode(
        XNode node,
        InlineStyle inheritedStyle,
        string? inheritedLink,
        List<BookInline> result,
        XNamespace fb,
        XNamespace xlink)
    {
        if (node is XText text)
        {
            if (text.Value.Length > 0) result.Add(new BookInline(text.Value, inheritedStyle, inheritedLink));
            return;
        }
        if (node is not XElement element) return;

        var style = inheritedStyle;
        var link = inheritedLink;
        if (element.Name == fb + "strong") style |= InlineStyle.Bold;
        else if (element.Name == fb + "emphasis") style |= InlineStyle.Italic;
        else if (element.Name == fb + "code") style |= InlineStyle.Code;
        else if (element.Name.LocalName.Equals("sup", StringComparison.OrdinalIgnoreCase)) style |= InlineStyle.Superscript;
        else if (element.Name.LocalName.Equals("sub", StringComparison.OrdinalIgnoreCase)) style |= InlineStyle.Subscript;
        else if (element.Name.LocalName.Equals("strikethrough", StringComparison.OrdinalIgnoreCase)) style |= InlineStyle.Strikethrough;
        else if (element.Name == fb + "style") style |= NamedStyle((string?)element.Attribute("name"));
        else if (element.Name == fb + "a")
        {
            link = ((string?)element.Attribute(xlink + "href"))?.Trim();
            style |= InlineStyle.Underline;
            if (string.Equals((string?)element.Attribute("type"), "note", StringComparison.OrdinalIgnoreCase))
                style |= InlineStyle.Superscript;
        }
        else if (element.Name == fb + "image")
        {
            var imageId = ImageReference(element, xlink);
            if (!string.IsNullOrWhiteSpace(imageId))
                result.Add(new BookInline(string.Empty, style, link, imageId,
                    ((string?)element.Attribute("alt"))?.Trim() ?? ((string?)element.Attribute("title"))?.Trim()));
            return;
        }
        foreach (var child in element.Nodes()) AddInlineNode(child, style, link, result, fb, xlink);
    }

    private static InlineStyle NamedStyle(string? name)
    {
        var value = name?.ToLowerInvariant() ?? string.Empty;
        var style = InlineStyle.None;
        if (value.Contains("bold")) style |= InlineStyle.Bold;
        if (value.Contains("italic")) style |= InlineStyle.Italic;
        if (value.Contains("underline")) style |= InlineStyle.Underline;
        if (value.Contains("strike")) style |= InlineStyle.Strikethrough;
        if (value.Contains("sup")) style |= InlineStyle.Superscript;
        if (value.Contains("sub")) style |= InlineStyle.Subscript;
        if (value.Contains("code")) style |= InlineStyle.Code;
        return style;
    }

    private static void TrimInlineEdges(List<BookInline> items)
    {
        var firstText = items.FindIndex(item => item.ImageId is null && item.Text.Length > 0);
        if (firstText >= 0) items[firstText] = items[firstText] with { Text = items[firstText].Text.TrimStart() };
        var lastText = items.FindLastIndex(item => item.ImageId is null && item.Text.Length > 0);
        if (lastText >= 0) items[lastText] = items[lastText] with { Text = items[lastText].Text.TrimEnd() };
        items.RemoveAll(item => item.ImageId is null && item.Text.Length == 0);
    }

    // Объединяет соседние элементы с совместимым оформлением. Значимые переходы между стилями должны
    // сохраниться для ридера.
    private static IReadOnlyList<BookInline> MergeAdjacentInlines(IReadOnlyList<BookInline> source)
    {
        var result = new List<BookInline>();
        foreach (var item in source)
        {
            if (result.Count > 0 && item.ImageId is null && result[^1].ImageId is null
                && item.Style == result[^1].Style && item.LinkTarget == result[^1].LinkTarget)
                result[^1] = result[^1] with { Text = result[^1].Text + item.Text };
            else result.Add(item);
        }
        return result;
    }

    private static string? ImageReference(XElement? element, XNamespace xlink) =>
        ((string?)element?.Attribute(xlink + "href"))?.Trim().TrimStart('#');

    private static int PositiveInt(string? value) =>
        int.TryParse(value, out var parsed) && parsed > 0 ? parsed : 1;

    // Выделяет тело книги с примечаниями, чтобы сноски можно было разрешать отдельно от линейной
    // последовательности глав.
    private static bool IsNotesBody(XElement body)
    {
        var name = ((string?)body.Attribute("name"))?.Trim();
        return string.Equals(name, "notes", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "comments", StringComparison.OrdinalIgnoreCase);
    }

    private static void ClassifyOfficialChapters(Fb2Book book)
    {
        var official = book.Chapters
            .Where(chapter => chapter.HasExplicitTitle
                              && !chapter.HasChildSections
                              && chapter.Paragraphs.Any(paragraph => paragraph.Kind != ParagraphKind.Empty)
                              && !IsTechnicalTitle(chapter.Title))
            .ToList();
        if (official.Count == 0)
            official = book.Chapters
                .Where(chapter => chapter.Paragraphs.Any(paragraph => paragraph.Kind != ParagraphKind.Empty)
                                  && !IsTechnicalTitle(chapter.Title))
                .ToList();
        foreach (var chapter in official) chapter.IsOfficialChapter = true;
    }

    private static bool IsTechnicalTitle(string title)
    {
        var normalized = title.Trim().ToLowerInvariant();
        return normalized.Contains("конец ознакомительного фрагмента")
               || normalized is "содержание" or "оглавление" or "примечания" or "комментарии"
               || normalized.StartsWith("об авторе")
               || normalized.StartsWith("издательств");
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return WhitespaceRegex().Replace(value, " ").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
