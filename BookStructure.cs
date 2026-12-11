// Выделяет абзацы, заголовки и границы исходного текста. Эти смещения используются при разбивке,
// цитировании и переходах читателя.

using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BookForm;

public sealed record TextParagraph(int Start, int End, string Chapter, bool Heading, bool Speech);
public sealed record NaturalBoundary(int Position, string Kind, string Name);
public sealed record BookStructure(string Text, TextParagraph[] Paragraphs, NaturalBoundary[] Boundaries)
{
    public const string Version = "paragraph-structure-v1";
    public static BookStructure For(BookDocument book) => book.Paragraphs != null && book.Boundaries != null
        ? new(book.Text, book.Paragraphs, book.Boundaries) : FromText(book.Text);

    public static BookStructure FromFb2(IEnumerable<XElement> bodies, List<BookParagraphFormat>? formatting = null)
    {
        var builder = new Builder();
        foreach (var body in bodies)
        {
            builder.Mark("часть", body.Attribute("name")?.Value ?? "");
            Walk(body, "", false);
        }
        return builder.Finish();

        void Walk(XElement element, string chapter, bool heading)
        {
            var name = element.Name.LocalName;
            bool section = name == "section";
            if (section)
            {
                var title = element.Elements().FirstOrDefault(e => e.Name.LocalName == "title");
                var label = title == null ? "" : Regex.Replace(title.Value, @"\s+", " ").Trim();
                if (label.Length > 0) chapter = label;
                builder.Mark("раздел FB2", chapter);
            }
            heading |= name == "title";
            if (name == "empty-line") builder.Add("", chapter, false);
            else if (name is "p" or "v" or "subtitle" or "text-author" ||
                (name is "td" or "th" && !element.Descendants().Any(e => e.Name.LocalName is "p" or "v")))
            {
                var text = Regex.Replace(element.Value, @"\s+", " ").Trim();
                if (formatting != null && text.Length > 0)
                    formatting.Add(BookFormatting.FromElement(element, builder.Position, text, heading));
                builder.Add(text, chapter, heading);
                if (IsSeparator(text)) builder.Mark("сцена", chapter);
            }
            else foreach (var child in element.Elements()) Walk(child, chapter, heading);
            if (section) builder.Mark("раздел FB2", chapter);
        }
    }

    public static BookStructure FromText(string text)
    {
        // The importer owns normalization. Structural analysis must not change even one source character.
        var paragraphs = new List<TextParagraph>();
        var boundaries = new List<NaturalBoundary>();
        var lines = Regex.Matches(text, @"[^\n]+(?:\n|$)").Cast<Match>().ToArray();
        string chapter = "";
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var value = line.Value.Trim();
            if (value.Length == 0) continue;
            bool heading = Regex.IsMatch(value,
                @"^(?:(?:глава|часть|книга|chapter|part|book)\s+.{1,90}|эпилог|пролог|epilogue|prologue|#{1,3}\s+.{1,90})$",
                RegexOptions.IgnoreCase);
            // Standalone numbered headings require blank lines around them; years are excluded.
            bool isolated = (line.Index == 0 || (line.Index >= 2 && text[line.Index - 2] == '\n')) &&
                (line.Index + line.Length >= text.Length || text[line.Index + line.Length] == '\n');
            heading |= isolated && Regex.IsMatch(value, @"^(?:\d{1,3}|[IVXLCDM]{1,8})[.)]?$", RegexOptions.IgnoreCase);
            int start = paragraphs.Count == 0 ? 0 : line.Index;
            if (heading) { chapter = value; boundaries.Add(new(start, "глава / часть", chapter)); }
            if (paragraphs.Count > 0) paragraphs[^1] = paragraphs[^1] with { End = line.Index };
            paragraphs.Add(new(start, line.Index + line.Length, chapter, heading, IsSpeech(value)));
            if (IsSeparator(value))
            {
                int next = i + 1;
                while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next].Value)) next++;
                if (next < lines.Length) boundaries.Add(new(lines[next].Index, "сцена", chapter));
            }
        }
        if (paragraphs.Count > 0) paragraphs[^1] = paragraphs[^1] with { End = text.Length };
        boundaries.Add(new(text.Length, "конец книги", chapter));
        return new(text, paragraphs.ToArray(), boundaries.Where(b => b.Position > 0).DistinctBy(b => b.Position).OrderBy(b => b.Position).ToArray());
    }

    private static bool IsSpeech(string value) => value.FirstOrDefault() is '—' or '–' or '-' or '«' or '"';
    internal static bool IsSeparator(string value) => Regex.IsMatch(value.Trim(), @"^(?:(?:\*\s*){3,}|[-—_=]{3,}|[•●◆◇]{3,})$");
    private sealed class Builder
    {
        readonly StringBuilder text = new();
        readonly List<TextParagraph> paragraphs = [];
        readonly List<NaturalBoundary> boundaries = [];
        public int Position => text.Length;
        public void Mark(string kind, string name) => boundaries.Add(new(text.Length, kind, name));
        public void Add(string value, string chapter, bool heading)
        {
            if (value.Length == 0)
            {
                if (paragraphs.Count > 0) { text.Append('\n'); paragraphs[^1] = paragraphs[^1] with { End = text.Length }; }
                return;
            }
            int start = text.Length;
            text.Append(value).Append('\n');
            paragraphs.Add(new(start, text.Length, chapter, heading, IsSpeech(value)));
        }
        public BookStructure Finish()
        {
            var result = text.ToString().TrimEnd('\n');
            if (paragraphs.Count > 0) paragraphs[^1] = paragraphs[^1] with { End = result.Length };
            boundaries.RemoveAll(b => b.Position <= 0 || b.Position >= result.Length);
            boundaries.Add(new(result.Length, "конец книги", ""));
            // Empty lines belong to the preceding paragraph, so snap boundary markers to the next paragraph.
            var starts = paragraphs.Select(p => p.Start).Append(result.Length).ToArray();
            return new(result, paragraphs.ToArray(), boundaries.Select(b => b with
                { Position = starts.FirstOrDefault(p => p >= b.Position, result.Length) })
                .DistinctBy(b => b.Position).OrderBy(b => b.Position).ToArray());
        }
    }
}
