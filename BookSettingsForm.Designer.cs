// Создаёт базовые контролы WinForms. Частичные классы формы затем распределяют эти экземпляры по
// рабочим вкладкам и подключают обработчики.

namespace BookForm;

partial class BookSettingsForm
{
    private TextBox bookPath = null!;
    private ComboBox provider = null!;
    private ComboBox llmModel = null!;
    private ComboBox embeddingModel = null!;
    private Button refreshModels = null!;
    private Button browse = null!;

    private void InitializeComponent()
    {
        const int actionButtonWidth = 126;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(246, 245, 241);
        Font = new Font("Segoe UI", 9F);
        Text = "О чем эта книга";
        ClientSize = new Size(1564, 222);
        MinimumSize = new Size(820, 261);
        StartPosition = FormStartPosition.CenterScreen;

        var title = new Label
        {
            Text = "О чем эта книга", AutoSize = true,
            Font = new Font("Segoe UI", 18F, FontStyle.Bold), Location = new Point(16, 18)
        };
        var subtitle = new Label
        {
            Text = "Художественная литература: герои, события и пересказ. Научпоп: полные тезисы, аргументы и точные источники.",
            AutoSize = true, ForeColor = Color.FromArgb(75, 95, 120), Location = new Point(16, 53)
        };
        bookPath = new TextBox
        {
            Text = @"D:\2Sort\Бывший сын.txt", Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 8, 0), Multiline = true
        };
        browse = new Button
        {
            Text = "Выбрать книгу...", Dock = DockStyle.Fill,
            Margin = Padding.Empty, UseVisualStyleBackColor = true, TabIndex = 1
        };
        browse.Click += ChooseBook;
        var fileRow = new TableLayoutPanel
        {
            Location = new Point(16, 78), Size = new Size(1532, 34),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty
        };
        fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, actionButtonWidth));
        fileRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        fileRow.Controls.Add(bookPath, 0, 0);
        fileRow.Controls.Add(browse, 1, 0);

        var providerLabel = new Label
        {
            Text = "Источник LLM", AutoSize = true, Location = new Point(16, 120)
        };
        provider = MakeCombo("LM Studio");
        provider.Items.Clear();
        provider.Items.AddRange(LlmProviderOption.ForSettings);
        provider.SelectedIndex=0;
        provider.Location = new Point(16, 137);
        provider.Size = new Size(238, 27);
        provider.TabIndex = 2;

        var models = new TableLayoutPanel
        {
            Location = new Point(16, 172), Size = new Size(1532, 45),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            ColumnCount = 3, RowCount = 2, Padding = Padding.Empty, Margin = Padding.Empty
        };
        models.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        models.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        models.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, actionButtonWidth + 8));
        models.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        models.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        models.Controls.Add(new Label { Text = "Модель LLM", AutoSize = true, Margin = Padding.Empty }, 0, 0);
        models.Controls.Add(new Label { Text = "Модель эмбеддингов — LM Studio", AutoSize = true, Margin = new Padding(6, 0, 0, 0) }, 1, 0);
        llmModel = MakeCombo("Gemma 4 12B QAT — контекст 50 176");
        llmModel.Dock = DockStyle.Fill;
        llmModel.Margin = new Padding(0, 0, 6, 0);
        llmModel.TabIndex = 3;
        embeddingModel = MakeCombo("Qwen3 Embedding 8B");
        embeddingModel.Dock = DockStyle.Fill;
        embeddingModel.Margin = new Padding(6, 0, 0, 0);
        embeddingModel.TabIndex = 4;
        refreshModels = new Button
        {
            Text = "Обновить модели", Dock = DockStyle.Fill,
            Margin = new Padding(8, 0, 0, 0), UseVisualStyleBackColor = true, TabIndex = 5
        };
        models.Controls.Add(llmModel, 0, 1);
        models.Controls.Add(embeddingModel, 1, 1);
        models.Controls.Add(refreshModels, 2, 1);

        Controls.AddRange([title, subtitle, fileRow, providerLabel, provider, models]);
        AcceptButton = browse;
        ResumeLayout(false);
        PerformLayout();
    }

    private static ComboBox MakeCombo(string item)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, IntegralHeight = true };
        combo.Items.Add(item);
        combo.SelectedIndex = 0;
        return combo;
    }
}

