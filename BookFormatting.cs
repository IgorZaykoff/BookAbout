// Переносит разметку исходных элементов в RTF. Текстовые символы экранируются отдельно от управляющих
// последовательностей форматирования.

using System.Text;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace BookForm;

[Flags]
public enum BookTextStyle { Normal = 0, Bold = 1, Italic = 2, Underline = 4, Strike = 8, Superscript = 16, Subscript = 32, Code = 64 }
public sealed record BookStyleRun(int Start, int Length, BookTextStyle Style);
public sealed record BookParagraphFormat(int Start, int End, string Kind, BookStyleRun[] Runs);

public static class BookFormatting
{
    // A loaded BookDocument is a snapshot, as in TextIndex.For; a new record gets a new index.
    private static readonly ConditionalWeakTable<BookDocument, ReadingIndex> Cache = new();
    private sealed class ReadingIndex
    {
        public readonly TextParagraph[] Paragraphs;
        public readonly Dictionary<int, BookParagraphFormat> Formatting;
        public readonly bool Ordered = true;
        public ReadingIndex(BookDocument book)
        {
            Paragraphs = BookStructure.For(book).Paragraphs;
            Formatting = (book.Formatting ?? []).ToDictionary(p => p.Start);
            for (int i = 1; i < Paragraphs.Length; i++)
                if (Paragraphs[i].Start < Paragraphs[i - 1].Start || Paragraphs[i].End < Paragraphs[i - 1].End) { Ordered = false; break; }
        }
        public int First(int position)
        {
            if (!Ordered) return 0;
            int lo = 0, hi = Paragraphs.Length;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (Paragraphs[mid].End <= position) lo = mid + 1; else hi = mid; }
            return lo;
        }
    }

    // Match the importer's whitespace normalization, including whitespace across inline tags.
    public static BookParagraphFormat FromElement(XElement element, int start, string expected, bool heading)
    {
        var characters = new List<(char Character, BookTextStyle Style)>();
        void Walk(XNode node, BookTextStyle style)
        {
            if (node is XText text)
                foreach (char c in text.Value) characters.Add((c, style));
            else if (node is XElement child)
            {
                style |= child.Name.LocalName switch
                {
                    "strong" => BookTextStyle.Bold, "emphasis" => BookTextStyle.Italic,
                    "strikethrough" => BookTextStyle.Strike, "sup" => BookTextStyle.Superscript,
                    "sub" => BookTextStyle.Subscript, "code" => BookTextStyle.Code,
                    "a" => BookTextStyle.Underline, _ => BookTextStyle.Normal
                };
                foreach (var part in child.Nodes()) Walk(part, style);
            }
        }
        Walk(element, BookTextStyle.Normal);
        var normalized = new List<(char Character, BookTextStyle Style)>();
        bool space = false;
        foreach (var item in characters)
        {
            if (char.IsWhiteSpace(item.Character)) { space = normalized.Count > 0; continue; }
            if (space) normalized.Add((' ', BookTextStyle.Normal));
            space = false;
            normalized.Add(item);
        }
        if (new string(normalized.Select(x => x.Character).ToArray()) != expected)
            throw new InvalidDataException("Форматирование FB2 не совпадает с текстом абзаца.");
        var runs = new List<BookStyleRun>();
        for (int i = 0; i < normalized.Count;)
        {
            int end = i + 1;
            while (end < normalized.Count && normalized[end].Style == normalized[i].Style) end++;
            runs.Add(new(i, end - i, normalized[i].Style)); i = end;
        }
        string kind = heading ? "title" : element.Name.LocalName == "subtitle" ? "subtitle" :
            element.Name.LocalName == "text-author" ? "author" : element.Ancestors().Any(x => x.Name.LocalName == "epigraph") ? "epigraph" :
            element.Ancestors().Any(x => x.Name.LocalName == "cite") ? "cite" : element.Name.LocalName == "v" ? "verse" : "paragraph";
        return new(start, start + expected.Length, kind, runs.ToArray());
    }

    public static string ToRtf(BookDocument book, int start, int end)
    {
        if (start < 0 || end < start || end > book.Text.Length) throw new ArgumentOutOfRangeException(nameof(start));
        var result = new StringBuilder(@"{\rtf1\ansi\deff0\uc1{\fonttbl{\f0 Georgia;}{\f1 Consolas;}}\viewkind4 ");
        var index = Cache.GetValue(book, value => new ReadingIndex(value));
        for (int paragraph = index.First(start); paragraph < index.Paragraphs.Length; paragraph++)
        {
            var p = index.Paragraphs[paragraph];
            if (index.Ordered && p.Start >= end) break;
            if (p.Start >= end || p.End <= start) continue;
            index.Formatting.TryGetValue(p.Start, out var format);
            string kind = format?.Kind ?? (p.Heading ? "title" : "paragraph");
            result.Append(@"\pard\plain\f0\fs24\sa120\sl320\slmult1 ");
            result.Append(kind switch
            {
                "title" => @"\qc\b\fs30\sb180\sa160 ",
                "subtitle" => @"\qc\b\sa140 ",
                "author" => @"\qr\i ",
                "epigraph" => @"\li900\ri180\i ",
                "cite" => @"\li360\ri360\i ",
                "verse" => @"\li360\sa0 ",
                _ => @"\qj\fi300 "
            });
            int from = Math.Max(start, p.Start), until = Math.Min(end, p.End);
            // A paragraph terminator becomes an RTF paragraph, never an invisible LF in a Win32 TextBox.
            if (until > from && book.Text[until - 1] == '\n') until--;
            for (int i = from; i < until;)
            {
                int relative = i - p.Start;
                var run = format?.Runs.FirstOrDefault(r => relative >= r.Start && relative < r.Start + r.Length);
                int stop = run == null ? until : Math.Min(until, p.Start + run.Start + run.Length);
                result.Append('{');
                var style = run?.Style ?? BookTextStyle.Normal;
                if (style.HasFlag(BookTextStyle.Bold)) result.Append(@"\b ");
                if (style.HasFlag(BookTextStyle.Italic)) result.Append(@"\i ");
                if (style.HasFlag(BookTextStyle.Underline)) result.Append(@"\ul ");
                if (style.HasFlag(BookTextStyle.Strike)) result.Append(@"\strike ");
                if (style.HasFlag(BookTextStyle.Superscript)) result.Append(@"\super ");
                if (style.HasFlag(BookTextStyle.Subscript)) result.Append(@"\sub ");
                if (style.HasFlag(BookTextStyle.Code)) result.Append(@"\f1 ");
                AppendRtfText(result, book.Text.AsSpan(i, stop-i));
                i=stop;
                result.Append('}');
            }
            result.Append(@"\par ");
        }
        return result.Append('}').ToString();
    }

    internal static void AppendRtfText(StringBuilder result, ReadOnlySpan<char> text)
    {
        foreach(char c in text)
        {
            if (c is '\\' or '{' or '}') result.Append('\\').Append(c);
            else if (c == '\n') result.Append(@"\par ");
            else if (c == '\t') result.Append(@"\tab ");
            else if (c > 127) result.Append(@"\u").Append((short)c).Append('?');
            else result.Append(c);
        }
    }
}
