// Ограничивает размер таблицы на экране одной страницей. Перевод между номером записи и позицией
// внутри страницы сохраняет выбор при навигации.

namespace BookForm;

// Keep the native accessibility tree bounded even for books with millions of sentences.
// All source rows remain addressable; only the displayed page is materialized.
internal sealed class PagedIndex
{
    internal const int PageSize = 100;
    readonly DataGridView grid;
    readonly FlowLayoutPanel bar = new() { Dock = DockStyle.Top, Height = 30, WrapContents = false, Visible = false };
    readonly NumericUpDown page = new() { Minimum = 1, Maximum = 1, Width = 70, AccessibleName = "Страница таблицы" };
    readonly Label range = new() { AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
    readonly Button previous = new() { Text = "←", Width = 34, AccessibleName = "Предыдущая страница" };
    readonly Button next = new() { Text = "→", Width = 34, AccessibleName = "Следующая страница" };
    Func<int, object[]> row = _ => [];
    bool changing;
    internal int Count { get; private set; }
    internal int Start => ((int)page.Value - 1) * PageSize;
    internal int? SelectedIndex => grid.CurrentRow?.Tag as int?;
    internal PagedIndex(Control host, DataGridView grid)
    {
        this.grid = grid;
        bar.Controls.AddRange([previous, new Label { Text = "Страница", AutoSize = true, Margin = new Padding(3, 7, 0, 0) }, page, next, range]);
        host.Controls.Add(bar);
        previous.Click += (_, _) => { if (page.Value > 1) page.Value--; };
        next.Click += (_, _) => { if (page.Value < page.Maximum) page.Value++; };
        page.ValueChanged += (_, _) => { if (!changing) Render(); };
    }
    internal void Reset(int count, Func<int, object[]> values)
    {
        changing = true;
        try { Count = count; row = values; page.Value = 1; page.Maximum = Math.Max(1, (count + PageSize - 1) / PageSize); }
        finally { changing = false; }
        Render();
    }
    internal void Select(int index)
    {
        if (index < 0 || index >= Count) return;
        page.Value = index / PageSize + 1;
        grid.CurrentCell = grid.Rows[index - Start].Cells[0];
    }
    internal void Update(int index, int column, object value)
    {
        int local = index - Start;
        if (local >= 0 && local < grid.Rows.Count) grid.Rows[local].Cells[column].Value = value;
    }
    void Render()
    {
        grid.Rows.Clear();
        int end = Math.Min(Count, Start + PageSize);
        var rows = Enumerable.Range(Start, end - Start).Select(i => {
            var item = new DataGridViewRow { Tag = i }; item.CreateCells(grid, row(i)); return item;
        }).ToArray();
        grid.Rows.AddRange(rows);
        bar.Visible = Count > PageSize;
        range.Text = Count == 0 ? "Нет строк" : $"{Start + 1:N0}–{end:N0} из {Count:N0}";
        previous.Enabled = page.Value > 1; next.Enabled = page.Value < page.Maximum;
    }
}
