// Строит индекс предложений и абзацев в координатах оригинала. Сохранённые границы используются всеми
// переходами к исходному тексту.

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace BookForm;

public sealed record IndexedParagraph(int Number, int Start, int End, bool Heading, string Chapter, int[] SentenceNumbers);
public sealed record IndexedSentence(int Number, int ParagraphNumber, int NumberInParagraph, int Start, int End);
public sealed record BookTextIndex(string Version, string BookId, string OffsetUnit, IndexedParagraph[] Paragraphs, IndexedSentence[] Sentences);
public sealed record ChunkTextLink(int ChunkNumber, int Start, int End, int[] ParagraphNumbers, int[] SentenceNumbers);
public sealed record ChunkTextIndex(string Version, string BookId, ChunkTextLink[] Chunks);

public static class TextIndex
{
    public const string Version = "paragraph-sentence-v1";
    private static readonly ConditionalWeakTable<BookDocument, BookTextIndex> Cache = new();
    private static readonly Regex Initials = new(@"\b(?:[А-ЯЁA-Z]\.\s*){1,2}(?=[А-ЯЁA-Z][а-яёa-z])", RegexOptions.Compiled);
    private static readonly Regex Compound = new(@"\b(?:т\.\s*[едп]|и\.\s*о|т\.\s*к)\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> Prefixes = new(StringComparer.OrdinalIgnoreCase)
        { "ул", "им", "стр", "рис", "проф", "акад", "тов", "г-н", "г-жа", "д-р", "пер", "просп", "тел", "см" };

    public static BookTextIndex For(BookDocument book) => Cache.GetValue(book, Build);

    private static BookTextIndex Build(BookDocument book)
    {
        var paragraphs = new List<IndexedParagraph>();
        var sentences = new List<IndexedSentence>();
        foreach (var p in BookStructure.For(book).Paragraphs)
        {
            int number = paragraphs.Count + 1, local = 0;
            var numbers = new List<int>();
            foreach (var (start, end) in SentenceRanges(book.Text, p.Start, p.End, p.Heading))
            {
                int sentenceNumber = sentences.Count + 1;
                sentences.Add(new(sentenceNumber, number, ++local, start, end));
                numbers.Add(sentenceNumber);
            }
            paragraphs.Add(new(number, p.Start, p.End, p.Heading, p.Chapter, numbers.ToArray()));
        }
        return new(Version, ResultStore.BookId(book), "UTF-16; Start inclusive, End exclusive; numbers start at 1",
            paragraphs.ToArray(), sentences.ToArray());
    }

    // Sentences remain within their source paragraph. Whitespace belongs to the preceding
    // sentence, so joining all indexed slices reproduces the imported text byte-for-byte in UTF-16.
    private static IEnumerable<(int Start, int End)> SentenceRanges(string text, int start, int end, bool heading)
    {
        if (heading) { yield return (start, end); yield break; }
        string paragraph = text[start..end];
        var protectedDots = new HashSet<int>();
        foreach (Match match in Initials.Matches(paragraph))
            for (int i = match.Index; i < match.Index + match.Length; i++)
                if (paragraph[i] == '.') protectedDots.Add(start + i);
        foreach (Match match in Compound.Matches(paragraph))
            for (int i = match.Index; i < match.Index + match.Length - 1; i++)
                if (paragraph[i] == '.') protectedDots.Add(start + i);
        int sentenceStart = start;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c is not ('.' or '!' or '?' or '…')) continue;
            if (protectedDots.Contains(i)) continue;
            if (c == '.' && i > start && i + 1 < end && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1])) continue;
            int punctuationEnd = i + 1;
            while (punctuationEnd < end && text[punctuationEnd] is '.' or '!' or '?' or '…') punctuationEnd++;
            int next = punctuationEnd;
            while (next < end && text[next] is '»' or '”' or '"' or '\'' or ')' or ']') next++;
            while (next < end && char.IsWhiteSpace(text[next])) next++;
            if (next >= end) break;
            bool attribution = text[next] is '—' or '–' or '-';
            int nextWord = next;
            while (nextWord < end && (char.IsWhiteSpace(text[nextWord]) || text[nextWord] is '—' or '–' or '-' or '«' or '“' or '"')) nextWord++;
            bool lower = nextWord < end && char.IsLower(text[nextWord]);
            if (attribution && lower) { i = punctuationEnd - 1; continue; }
            bool ellipsis = c == '…' || (c == '.' && punctuationEnd > i + 1);
            if ((ellipsis || c == '.') && lower) { i = punctuationEnd - 1; continue; }
            if (c == '.' && !ellipsis)
            {
                int wordStart = i;
                while (wordStart > start && (char.IsLetter(text[wordStart - 1]) || text[wordStart - 1] == '-')) wordStart--;
                string word = text[wordStart..i];
                if (Prefixes.Contains(word)) continue;
                if (word is "г" or "гг")
                {
                    int previous = wordStart - 1;
                    while (previous >= start && char.IsWhiteSpace(text[previous])) previous--;
                    if (previous < start || !char.IsDigit(text[previous])) continue;
                }
            }
            yield return (sentenceStart, next);
            sentenceStart = next; i = next - 1;
        }
        if (sentenceStart < end) yield return (sentenceStart, end);
    }

    public static BookTextIndex Save(string bookFolder, BookDocument book)
    {
        var index = For(book);
        string path = Path.Combine(bookFolder, $"text-index-{Version}.json");
        if (!File.Exists(path))
        {
            ResultStore.Write(path, index);
            AppLog.Write("text.index.saved", new { index.BookId, Paragraphs = index.Paragraphs.Length, Sentences = index.Sentences.Length, path });
        }
        return index;
    }

    public static ChunkTextLink Link(BookTextIndex index, TextChunk chunk) => new(chunk.Number, chunk.Start, chunk.End,
        Within(index.Paragraphs, chunk, p => p.Start, p => p.End, p => p.Number),
        Within(index.Sentences, chunk, s => s.Start, s => s.End, s => s.Number));

    // Index entries are ordered, non-overlapping source ranges.
    private static int[] Within<T>(T[] rows, TextChunk chunk, Func<T,int> start, Func<T,int> end, Func<T,int> number)
    {
        int lo=0,hi=rows.Length;
        while(lo<hi){int mid=lo+(hi-lo)/2;if(start(rows[mid])<chunk.Start)lo=mid+1;else hi=mid;}
        int last=lo;
        while(last<rows.Length&&start(rows[last])<chunk.End&&end(rows[last])<=chunk.End)last++;
        var numbers=new int[last-lo];
        for(int i=lo;i<last;i++)numbers[i-lo]=number(rows[i]);
        return numbers;
    }

    public static void SaveLinks(string folder, BookDocument book, IEnumerable<TextChunk> chunks)
    {
        var index = For(book);
        SaveLinks(folder,index,chunks.Select(c=>Link(index,c)));
    }

    internal static void SaveLinks(string folder, BookTextIndex index, IEnumerable<ChunkTextLink> links)
    {
        var result = new ChunkTextIndex(Version, index.BookId, links.ToArray());
        ResultStore.Write(Path.Combine(folder, $"text-links-{Version}.json"), result);
    }
}
