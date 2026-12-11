// Описывает документ, изображения, закладки и настройки ридера. Сериализуемые имена свойств
// используются и при открытии прежних настроек.

namespace RetellsMello.Fb2Reader.OnePage;

[Flags]
public enum InlineStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Underline = 4,
    Strikethrough = 8,
    Superscript = 16,
    Subscript = 32,
    Code = 64,
}

public sealed record BookInline(
    string Text,
    InlineStyle Style = InlineStyle.None,
    string? LinkTarget = null,
    string? ImageId = null,
    string? ImageAlt = null);

public sealed record BookImage(string Id, string ContentType, byte[] Data);

public sealed record BookTableCell(
    IReadOnlyList<BookInline> Inlines,
    bool IsHeader = false,
    int ColumnSpan = 1,
    int RowSpan = 1,
    string? Alignment = null,
    string[]? Ids = null);

public sealed record BookTableRow(IReadOnlyList<BookTableCell> Cells);

public sealed record BookTable(IReadOnlyList<BookTableRow> Rows);

public sealed record BookParagraph(
    string Text,
    ParagraphKind Kind = ParagraphKind.Normal,
    string? NoteId = null,
    string? Id = null,
    IReadOnlyList<BookInline>? Inlines = null,
    string? ImageId = null,
    string? ImageAlt = null,
    BookTable? Table = null);

public enum ParagraphKind
{
    Normal,
    Subtitle,
    Epigraph,
    Poem,
    Cite,
    TextAuthor,
    Date,
    Annotation,
    Image,
    Table,
    Empty,
}

public sealed class BookChapter
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public int Level { get; init; }
    public bool HasExplicitTitle { get; init; }
    public bool HasChildSections { get; init; }
    public bool IsOfficialChapter { get; set; }
    public IReadOnlyList<BookInline> TitleInlines { get; init; } = [];
    public string[] TitleIds { get; init; } = [];
    public List<BookParagraph> Paragraphs { get; } = [];
    public string DisplayTitle => $"{new string(' ', Math.Min(Level, 3) * 4)}{Title}";
    public override string ToString() => DisplayTitle;
}

public sealed class Fb2Book
{
    public string Title { get; init; } = "Без названия";
    public string Author { get; init; } = "";
    public List<BookChapter> Chapters { get; } = [];
    public IReadOnlyList<BookChapter> OfficialChapters => Chapters.Where(chapter => chapter.IsOfficialChapter).ToList();
    public Dictionary<string, string> Notes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BookImage> Images { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? CoverImageId { get; set; }
}

public sealed record BookmarkRecord(string BookPath, int PageNumber, string Label, DateTime CreatedAt);

public sealed record SearchHit(string ChapterId, string ChapterTitle, string Excerpt)
{
    public string DisplayText => $"{ChapterTitle}\n{Excerpt}";
}

public sealed class ReaderSettings
{
    public string FontFamily { get; set; } = "Georgia";
    public double FontSize { get; set; } = 19;
    public double LineHeightMultiplier { get; set; } = 1.55;
    public double ParagraphSpacing { get; set; } = 11;
    public bool Justify { get; set; } = true;
    public bool Hyphenation { get; set; } = true;
    public bool FootnotesOnPage { get; set; } = true;
    public bool KeepWidowLines { get; set; } = true;
    public bool HangingPunctuation { get; set; } = true;
    public bool ChapterOnNewPage { get; set; } = true;
    public string? LastBookPath { get; set; }
}
