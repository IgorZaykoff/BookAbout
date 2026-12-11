// Размещает органы управления художественными маршрутами. Выбор процента и способа синхронизируется с
// исполнительной частью формы.

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly ComboBox fictionMode = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 225, AccessibleName = "Объём или формат пересказа"
    };

    private readonly Label fictionCost = new() { AutoSize = true, Margin = new Padding(4), AccessibleName = "Стоимость художественного пересказа" };

    private void InitializeFictionWorkspace()
    {
        workPage.Padding = new(6);
        workPage.AutoScroll = false;
        workPage.AutoScrollMinSize = Size.Empty;

        var results = workPage.Controls.OfType<SplitContainer>().Single();
        var workflowPanel = workflowTitle.Parent!;
        var viewLog = workPage.Controls.OfType<Button>().Single(button => button.Text == "Лог");
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Absolute, 46));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Absolute, 116));
        layout.RowStyles.Add(new(SizeType.Percent, 100));

        static FlowLayoutPanel Toolbar() => new() { AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty };
        var options = Toolbar();
        var actions = Toolbar();
        foreach (var mode in retellingMode.Items.OfType<RetellingOption>()
                     .Where(mode => mode.Id != QuickAbout.Mode && mode.Id != Nonfiction.Mode))
            fictionMode.Items.Add(mode);
        fictionMode.SelectedItem = retellingMode.SelectedItem is RetellingOption saved && fictionMode.Items.Contains(saved)
            ? saved : fictionMode.Items[0];
        fictionMode.SelectedIndexChanged += (_, _) => retellingMode.SelectedItem = fictionMode.SelectedItem;
        options.Controls.AddRange([fictionMode, new Label
        {
            Text = "Способ художественного пересказа", AutoSize = true, Margin = new(12, 7, 3, 0)
        }, retellingMethod, new Label { Text="Профиль",AutoSize=true,Margin=new(10,7,3,0) }, fictionProfile,
            new Label { Text="Лимит Luna",AutoSize=true,Margin=new(10,7,3,0) }, fictionPaidLimit]);
        WireWorkModels(fictionProfile,fictionPaidLimit,()=>FictionWorkRoute,()=>{ PaintFictionModels(); RestoreRetelling(); });
        PaintFictionModels();
        actions.Controls.AddRange([createRetelling, cancelChunks, openResults, viewLog, fictionModelSummary]);
        openResults.Text = "Папка результатов";
        openResults.Width = 145;

        chunkStatus.Dock = workflowPanel.Dock = results.Dock = DockStyle.Fill;
        layout.Controls.Add(options, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(chunkStatus, 0, 2);
        layout.Controls.Add(fictionCost, 0, 3);
        layout.Controls.Add(workflowPanel, 0, 4);
        layout.Controls.Add(results, 0, 5);
        foreach (Control oldControl in workPage.Controls) oldControl.Hide();
        workPage.Controls.Add(layout);

        mainTabs.SelectedIndexChanged += (_, _) =>
        {
            processingStatus.Visible = mainTabs.SelectedTab == workPage;
            if (mainTabs.SelectedTab == workPage)
                retellingMode.SelectedItem = fictionMode.SelectedItem;
        };
    }
}
