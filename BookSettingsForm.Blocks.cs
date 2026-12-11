// Связывает список логических блоков с выделением текста в форме. При смене книги представление
// заполняется из её собственного индекса.

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TabPage blocksTab = new("Блоки");
    private readonly DataGridView blocksGrid = IndexGrid();
    private LogicalBlockIndex? logicalIndex;
    private PagedIndex blockPages = null!;

    private void InitializeBlockView()
    {
        foreach (var (name, title, width) in new[] { ("number", "Блок", 45), ("paragraphs", "Абзацы №", 75),
            ("kind", "Вид / оценка", 120), ("reason", "Основание", 200) })
        {
            blocksGrid.Columns.Add(name, title); blocksGrid.Columns[name]!.FillWeight = width;
            blocksGrid.Columns[name]!.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        blocksTab.Controls.Add(blocksGrid); indexTabs.TabPages.Insert(1, blocksTab);
        blockPages = new(blocksTab, blocksGrid);
        blocksGrid.CurrentCellChanged += (_, _) => { if (indexTabs.SelectedTab == blocksTab) ShowBlockSelection(); };
    }
    private void ShowLogicalBlocks(LogicalBlockIndex index)
    {
        int selected=blockPages.SelectedIndex??0;
        logicalIndex = index;
        var decisions=index.Decisions.ToLookup(d=>d.BeforeParagraph);
        blockPages.Reset(index.Blocks.Length,i=>
        {
            var b = index.Blocks[i];
            string label = b.Kind == "dialogue" ? b.Status == "provisional" ? "Диалог · предварительно" : "Диалог · оценка LLM" : b.Kind == "heading" ? "Заголовок" : "Абзац";
            string reasons = string.Join("; ", b.Paragraphs.Append(b.Paragraphs[^1]+1).Distinct().SelectMany(n=>decisions[n]).OrderBy(d=>d.BeforeParagraph)
                .Select(d => $"Перед абз. {d.BeforeParagraph}: {(d.Decision == "join" ? "вместе" : d.Decision == "split" ? "граница" : "неоднозначно")} — {d.Reason}"));
            return [i+1,NumberRange(b.Paragraphs),label,reasons.Length==0?b.Reason:reasons];
        });
        if(index.Blocks.Length>0)blockPages.Select(Math.Min(selected,index.Blocks.Length-1));
        blocksTab.Text = $"Блоки ({index.Blocks.Length})";
    }
    private void ShowBlockSelection()
    {
        if (LoadedBook == null || logicalIndex==null || blockPages.SelectedIndex is not int selected || selected>=logicalIndex.Blocks.Length) return;
        var b=logicalIndex.Blocks[selected];
        readingLocation.Text = $"{b.Id} · Абзацы №{NumberRange(b.Paragraphs)} · {(b.Status == "provisional" ? "Предварительная группировка" : "Исходные номера сохранены")}";
        ShowTextRange(b.Start, b.End);
    }
}
