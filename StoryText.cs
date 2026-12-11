// Разбивает книгу на адресуемые порции для анализа персонажей. Номера предложений сохраняют связь
// модельного ответа с оригиналом.

namespace BookForm;

public static class StoryText
{
    public static List<StoryWork> Plan(BookDocument book, IReadOnlyList<TextChunk> chunks, LogicalBlockIndex? logical = null)
    {
        int end = 0, number = 0;
        foreach (var c in chunks) { if (c.Number != ++number || c.Start != end || c.End <= c.Start || c.End > book.Text.Length || c.Text != book.Text[c.Start..c.End]) throw new InvalidDataException("Чанки не соответствуют книге."); end = c.End; }
        if (end != book.Text.Length) throw new InvalidDataException("Разбиение книги не завершено.");
        var index = TextIndex.For(book); var result = new List<StoryWork>();
        var all = index.Sentences.Select(s => new StoryLine(s.Number, s.ParagraphNumber, s.Start, s.End, book.Text[s.Start..s.End])).ToArray();
        int firstSentence = 0;
        foreach (var chunk in chunks)
        {
            // Both collections follow source order. A sentence crossing a chunk boundary
            // remains excluded and is rejected by the same coverage check below.
            while (firstSentence < all.Length && all[firstSentence].Start < chunk.Start) firstSentence++;
            int afterSentence = firstSentence;
            while (afterSentence < all.Length && all[afterSentence].End <= chunk.End) afterSentence++;
            var lines = all[firstSentence..afterSentence]; firstSentence = afterSentence;
            if (lines.Length == 0) continue;
            var context = Context(book, lines[0].Start, logical);
            var work = Make(chunk.Number, lines, context); var queue = new Queue<StoryWork>(); queue.Enqueue(work);
            while (queue.Count > 0) { var next = queue.Dequeue(); if (next.Lines.Sum(l => l.Text.Length) > 10000) { foreach (var part in Split(next, logical)) queue.Enqueue(part); } else result.Add(next); }
        }
        if (!result.SelectMany(w => w.Lines).Select(l => l.Sentence).Distinct().Order().SequenceEqual(all.Select(l => l.Sentence))) throw new InvalidDataException("Граница чанка разрезала предложение; повторите разбиение.");
        return result.OrderBy(w => w.Lines[0].Start).ToList();
    }
    public static StoryWork[] Split(StoryWork work, LogicalBlockIndex? logical = null)
    {
        var lines = work.Lines;
        if (lines.Length > 1)
        {
            int half = lines.Sum(l => l.Text.Length) / 2, at = 0, total = 0;
            for (int i = 0; i < lines.Length - 1; i++) { total += lines[i].Text.Length; at = i + 1; if (total >= half) break; }
            var paragraphCuts = Enumerable.Range(1, lines.Length - 1).Where(i => lines[i - 1].Paragraph != lines[i].Paragraph).ToArray();
            var blockCuts = logical == null ? [] : paragraphCuts.Where(i => logical.Blocks.Any(b => b.Start == lines[i].Start)).ToArray();
            if (blockCuts.Length > 0) paragraphCuts = blockCuts;
            if (paragraphCuts.Length > 0) at = paragraphCuts.MinBy(i => Math.Abs(lines.Take(i).Sum(l => l.Text.Length) - half));
            var left = lines[..at]; var right = lines[at..]; return [Make(work.Chunk, left, work.Context), Make(work.Chunk, right, Tail(work.Context.Concat(left).ToArray(), logical))];
        }
        var line = lines[0]; if (line.Text.Length < 256) throw new InvalidDataException("Модель не обработала минимальный фрагмент. Исходный текст и ответы сохранены; фрагмент не отмечен завершённым.");
        int cut = line.Text.Length / 2; int space = line.Text.IndexOf(' ', cut); if (space > 0 && space < line.Text.Length - 1) cut = space + 1;
        if (char.IsHighSurrogate(line.Text[cut - 1]) && char.IsLowSurrogate(line.Text[cut])) cut++;
        var a = line with { End = line.Start + cut, Text = line.Text[..cut] }; var b = line with { Start = line.Start + cut, Text = line.Text[cut..] };
        return [Make(work.Chunk, [a], work.Context), Make(work.Chunk, [b], Tail(work.Context.Concat([a]).ToArray(), logical))];
    }
    public static StoryWork Make(int chunk, StoryLine[] lines, StoryLine[] context) => new($"{lines[0].Start:D9}-{lines[^1].End:D9}", chunk, lines, context);
    public static StoryLine[] Context(BookDocument book, int position, LogicalBlockIndex? logical = null)
    {
        int sectionStart = BookStructure.For(book).Boundaries.Where(b => b.Position <= position).Select(b => b.Position).DefaultIfEmpty(0).Max();
        var sentences = TextIndex.For(book).Sentences;
        int low = 0, high = sentences.Length;
        while (low < high) { int middle = low + (high - low) / 2; if (sentences[middle].Start < position) low = middle + 1; else high = middle; }
        int last = low - 1;
        if (last < 0 || sentences[last].Start < sectionStart) return [];
        var final = sentences[last];
        var block = logical == null ? null : LogicalBlocks.At(logical, final.Start);
        var selected = new List<StoryLine>(); int length = 0;
        for (int i = last; i >= 0 && sentences[i].Start >= sectionStart; i--)
        {
            var s = sentences[i]; int end = Math.Min(s.End, position), size = end - s.Start;
            if ((block == null ? s.ParagraphNumber != final.ParagraphNumber : s.Start < block.Start) || length + size > 1200) break;
            selected.Add(new(s.Number, s.ParagraphNumber, s.Start, end, book.Text[s.Start..end])); length += size;
        }
        if (selected.Count == 0)
        {
            int end = Math.Min(final.End, position);
            // Keep the existing long-sentence, word-boundary and UTF-16 handling.
            return Tail([new(final.Number, final.ParagraphNumber, final.Start, end, book.Text[final.Start..end])], logical);
        }
        selected.Reverse(); return selected.ToArray();
    }
    private static StoryLine[] Tail(StoryLine[] lines, LogicalBlockIndex? logical = null)
    {
        if (lines.Length == 0) return []; int paragraph = lines[^1].Paragraph; var selected = new List<StoryLine>(); int length = 0;
        var block = logical == null ? null : LogicalBlocks.At(logical, lines[^1].Start);
        foreach (var line in lines.Reverse())
        {
            if ((block == null ? line.Paragraph != paragraph : line.Start < block.Start) || length + line.Text.Length > 1200) break; selected.Add(line); length += line.Text.Length;
        }
        if (selected.Count == 0)
        {
            var last = lines[^1]; int offset = Math.Max(0, last.Text.Length - 1200); int space = last.Text.IndexOf(' ', offset); if (space >= 0 && space < last.Text.Length - 1) offset = space + 1;
            if (offset > 0 && char.IsLowSurrogate(last.Text[offset]) && char.IsHighSurrogate(last.Text[offset - 1])) offset++;
            return [last with { Start = last.Start + offset, Text = last.Text[offset..] }];
        }
        selected.Reverse(); return selected.ToArray();
    }
}
