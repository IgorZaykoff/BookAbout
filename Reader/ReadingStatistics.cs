// Подсчитывает объём читаемого текста по содержимому элементов документа. Расчёт должен учитывать
// вложенное форматирование одного абзаца.

using System.Text;
using System.Text.RegularExpressions;
using RetellsMello.Fb2Reader.OnePage;

namespace RetellsMello.Fb2Reader.TwoPages;

internal readonly partial record struct ReadingStatistics(long Characters, long Words, long Paragraphs)
{
    internal static ReadingStatistics Count(Fb2Book book)
    {
        long characters = 0, words = 0, paragraphs = 0;
        foreach (var chapter in book.Chapters)
        {
            Add(InlineText(chapter.TitleInlines));
            foreach (var paragraph in chapter.Paragraphs)
            {
                if (paragraph.Table is { } table)
                {
                    foreach (var cell in table.Rows.SelectMany(row => row.Cells))
                        Add(InlineText(cell.Inlines));
                }
                else if (paragraph.Kind is not (ParagraphKind.Image or ParagraphKind.Empty))
                {
                    Add(paragraph.Text);
                }
            }
        }
        return new(characters, words, paragraphs);

        void Add(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            paragraphs++;
            foreach (var rune in text.EnumerateRunes()) characters++;
            words += WordPattern().Count(text);
        }
    }

    private static string InlineText(IReadOnlyList<BookInline> inlines) =>
        string.Concat(inlines.Where(inline => inline.ImageId is null).Select(inline => inline.Text)).Trim();

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*(?:[-‐‑'’][\p{L}\p{N}][\p{L}\p{M}\p{N}]*)*")]
    private static partial Regex WordPattern();

    public override string ToString() => $"{Characters:N0} симв. · {Words:N0} слов · {Paragraphs:N0} абз.";
}
