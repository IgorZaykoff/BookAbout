// Собирает пакет чтения из результата графовых тезисов. Внутри сохраняется соответствие между текстом
// тезиса и оригиналом.

namespace BookForm;

internal static class ExperimentReaderPackage
{
    internal static ReaderPackage Create(string bookFolder, BookDocument book, string edited,
        ExperimentRetellingPlan.Plan plan, ExperimentRetellingText.Review review)
    {
        if (!review.Passed || !plan.Sections.Select(section => section.Number).SequenceEqual(review.Parts.Select(part => part.Number)))
            throw new InvalidDataException("Для чтения нужна принятая тезисная структура.");

        var paragraphs = BookStructure.FromText(edited).Paragraphs;
        var original = paragraphs.Select((p, i) => new NonfictionSource("experiment-source-" + (i + 1),
                "body", i + 1, 0, p.Start, p.End, edited[p.Start..p.End], p.Chapter, p.Heading, ""))
            .Where(p => p.Start < plan.SourceEnd && p.End > plan.SourceStart).ToArray();
        var leads = (review.LeadIns ?? []).ToDictionary(lead => lead.Thesis);
        int number = 0;
        var fragments = plan.Sections.Zip(review.Parts).Select((pair, index) =>
        {
            var (section, written) = pair;
            string id = "experiment-part-" + section.Number;
            var rows = written.Rows.ToDictionary(row => row.Id);
            var ownedParagraphs = original.Where(p => (index == 0 || p.Start >= section.Start)
                && (index == plan.Sections.Length - 1 || p.Start < section.End)).ToArray();
            var blocks = new List<NonfictionBlock>();
            foreach (var group in section.Groups)
            {
                string claim = "experiment-thesis-" + (++number);
                if (leads.TryGetValue(group.Thesis, out var lead)) AddBlock("transition", lead.Text, [lead.Evidence]);
                foreach (var item in group.Items)
                    AddBlock(item.Role, rows[item.Id].Text, item.Evidence, NonfictionExport.ClaimNote(item.Voice,item.Conditions,item.Uncertainty));

                void AddBlock(string role, string prose, ExperimentEntities.Mention[] evidence, string? note = null)
                {
                    foreach (var quote in evidence)
                        ExperimentRetellingPlan.ValidateSource(quote, edited, plan.SourceStart, plan.SourceEnd);
                    var source = original.Where(p => evidence.Any(q => q.Start < p.End && q.End > p.Start)).ToArray();
                    if (source.Length == 0)
                        throw new InvalidDataException($"У элемента группы {group.Thesis} отсутствует адрес оригинала.");

                    blocks.Add(new(id + "-" + (blocks.Count + 1), role, ExperimentRetellingText.FormatRow(role, prose),
                        [claim], [], source.Select(p => p.Id).ToArray()) { ClaimNote = note });
                }
            }
            return (new NonfictionPassage(id, section.Title, blocks.ToArray(), new([], [], [])), ownedParagraphs);
        }).ToArray();
        return NonfictionExport.Workspace(bookFolder, book, edited, fragments, linkAcrossFragments: true,
            retellingTitle: book.Title + " — тезисы и объяснения", preserveBlockOrder: true);
    }
}
