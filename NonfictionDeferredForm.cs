// Показывает отложенные элементы обработки научпопа. Пользователь может изучить сохранившийся материал
// после остановки.

namespace BookForm;

internal sealed class NonfictionDeferredForm : Form
{
    internal NonfictionDeferredForm(NonfictionDeferredFragment[] fragments)
    {
        Text = "Незавершённые фрагменты — повторная оплата заблокирована";
        Size = new Size(1050, 780);
        StartPosition = FormStartPosition.CenterParent;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            Size = new Size(1000, 720), SplitterDistance = 190 };
        var list = new ListBox { Dock = DockStyle.Fill };
        var original = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Georgia", 11) };
        var partial = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Consolas", 10) };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var sourceTab = new TabPage("Оригинал");
        var responseTab = new TabPage("Сохранённый ответ — не принят как результат");
        sourceTab.Controls.Add(original); responseTab.Controls.Add(partial);
        tabs.TabPages.AddRange([sourceTab, responseTab]);
        var reason = new TextBox { Dock = DockStyle.Bottom, Height = 85, Multiline = true, ReadOnly = true };
        split.Panel1.Controls.Add(list); split.Panel2.Controls.Add(tabs); split.Panel2.Controls.Add(reason);
        Controls.Add(split);
        foreach (var item in fragments)
            list.Items.Add($"{item.Section} · абз. {item.FirstParagraph}–{item.LastParagraph} · {item.Stage} · резерв {NonfictionRunStatus.Money(item.ReservedUsd)}");
        list.SelectedIndexChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            var item = fragments[list.SelectedIndex];
            original.Text = item.OriginalText;
            partial.Text = item.PartialResponse.Length == 0 ? "Частичный ответ в журнале отсутствует." : item.PartialResponse;
            reason.Text = item.Reason + Environment.NewLine + "Резерв: " + NonfictionRunStatus.Money(item.ReservedUsd) +
                ". Остальные фрагменты обрабатываются независимо. Запрос: " + item.RequestKey;
        };
        if (list.Items.Count > 0) list.SelectedIndex = 0;
    }
}
