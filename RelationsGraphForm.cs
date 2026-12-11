namespace BookForm;

public sealed class RelationsGraphForm : Form
{
    private readonly RelationsGraphView graphView = new() { Dock = DockStyle.Fill };
    private readonly DataGridView evidence = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = Color.White
    };
    private readonly RichTextBox reader = new() { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.FromArgb(255, 253, 247), BorderStyle = BorderStyle.None };
    private readonly Label description = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly Label location = new() { Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Color.FromArgb(75, 95, 120) };
    private readonly KinshipGraph graph;
    private readonly BookDocument book;
    private readonly CrossGraphView navigation = new() { Dock = DockStyle.Fill };
    public string? RequestedEventId { get; private set; }

    public RelationsGraphForm(KinshipGraph graph, BookDocument book, EventGraph? events = null, KinshipGraph? registry = null)
    {
        this.graph = graph; this.book = book;
        Text = "Связи персонажей — " + book.Title; StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1380, 900); MinimumSize = new Size(900, 600);
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = new Size(1360, 820), SplitterDistance = 820, Panel1MinSize = 350, Panel2MinSize = 340 };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, WrapContents = false };
        void Button(string text, Action action, int width)
        {
            var b = new Button { Text = text, Width = width, Height = 28 }; b.Click += (_, _) => action(); actions.Controls.Add(b);
        }
        Button("Вписать", graphView.Fit, 80); Button("+", () => graphView.ZoomBy(1.25f), 35); Button("−", () => graphView.ZoomBy(.8f), 35);
        actions.Controls.Add(new Label { Text = "Выберите ребро · Пунктир — неоднозначно · Без стрелки — взаимно", AutoSize = true, Margin = new Padding(6, 8, 0, 0) });
        split.Panel1.Controls.Add(graphView); split.Panel1.Controls.Add(actions);
        var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 95)); details.RowStyles.Add(new RowStyle(SizeType.Percent, 36));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); details.RowStyles.Add(new RowStyle(SizeType.Percent, 64));
        foreach (var column in new[] { ("chunk", "Чанк", 45), ("paragraph", "Абзац", 45), ("sentence", "Предл.", 45), ("check", "Проверка", 90), ("quote", "Цитата", 240) })
        {
            evidence.Columns.Add(column.Item1, column.Item2); evidence.Columns[column.Item1]!.FillWeight = column.Item3;
            evidence.Columns[column.Item1]!.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        details.Controls.Add(description, 0, 0); details.Controls.Add(evidence, 0, 1); details.Controls.Add(location, 0, 2); details.Controls.Add(reader, 0, 3);
        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = new Size(510, 820), SplitterDistance = 330 };
        right.Panel1.Controls.Add(navigation); right.Panel2.Controls.Add(details);
        split.Panel2.Controls.Add(right); Controls.Add(split);
        navigation.SetData(events, registry ?? graph);
        navigation.EventRequested += id => { RequestedEventId = id; Close(); };
        navigation.CitationSelected += citation => {
            evidence.Rows.Clear(); int row=evidence.Rows.Add(citation.ChunkNumber,citation.ParagraphNumber,citation.SentenceNumber,CitationPresentation.Status(citation),citation.Quote);
            evidence.Rows[row].Tag=citation;ShowCitation();
        };
        graphView.NodeSelected += id => {
            var person=graph.Characters.FirstOrDefault(c=>c.Id==id);if(person==null)return;
            navigation.ShowCharacter(id);description.Text=person.Name+"\n"+person.Description;
            evidence.Rows.Clear();foreach(var citation in person.Mentions){int row=evidence.Rows.Add(citation.ChunkNumber,citation.ParagraphNumber,citation.SentenceNumber,CitationPresentation.Status(citation),citation.Quote);evidence.Rows[row].Tag=citation;}ShowCitation();
        };
        graphView.RelationSelected += SelectRelation;
        evidence.CurrentCellChanged += (_, _) => ShowCitation();
        evidence.CellDoubleClick += (_, _) => { if (evidence.CurrentRow?.Tag is KinshipCitation citation) CitationPresentation.ShowComparison(this, citation); };
        graphView.SetGraph(graph);
        Shown += (_, _) => { graphView.Fit(); if (graph.Relations.FirstOrDefault() is { } first) SelectRelation(first.Id); };
    }

    public void SelectRelation(string id)
    {
        var relation = graph.Relations.FirstOrDefault(r => r.Id == id); if (relation == null) return;
        navigation.ClearSelection();
        graphView.SelectRelation(id);
        string Name(string key) => graph.Characters.First(c => c.Id == key).Name;
        description.Text = $"{Name(relation.SubjectId)} — {relation.Term} {(relation.Symmetric ? "↔" : "→")} {Name(relation.ObjectId)}\n" +
            (relation.Status == "ambiguous" ? "Неоднозначно. " : "Прямое сообщение по оценке LLM. ") + relation.NarrativeTime + "\n" + relation.Explanation;
        evidence.Rows.Clear();
        foreach (var e in relation.Evidence)
        {
            int row = evidence.Rows.Add(e.ChunkNumber, e.ParagraphNumber, e.SentenceNumber, CitationPresentation.Status(e), e.Quote);
            evidence.Rows[row].Tag = e;
            foreach (DataGridViewCell cell in evidence.Rows[row].Cells) cell.ToolTipText = CitationPresentation.Details(e);
            if (e.CheckStatus == "review") evidence.Rows[row].DefaultCellStyle.ForeColor = Color.DarkOrange;
        }
        ShowCitation();
    }
    private void ShowCitation()
    {
        if (evidence.CurrentRow?.Tag is not KinshipCitation e) return;
        var paragraphs = TextIndex.For(book).Paragraphs;
        if (e.ParagraphNumber < 1 || e.ParagraphNumber > paragraphs.Length)
        { location.Text = "Адрес предложения от модели отсутствует в книге"; reader.Text = e.Quote; return; }
        var paragraph = paragraphs[e.ParagraphNumber - 1];
        location.Text = $"Чанк №{e.ChunkNumber} · Абзац №{e.ParagraphNumber} · Предложение №{e.SentenceNumber}\n" +
            CitationPresentation.Status(e) + " · Двойной щелчок по цитате — сравнение";
        reader.Rtf = BookFormatting.ToRtf(book, paragraph.Start, paragraph.End);
        string quote = (string.IsNullOrEmpty(e.MatchedText) ? e.Quote : e.MatchedText).Replace("\r\n", "\n"); int at = string.IsNullOrEmpty(quote) ? -1 : reader.Text.IndexOf(quote, StringComparison.Ordinal);
        if (at >= 0) { reader.Select(at, quote.Length); reader.SelectionBackColor = Color.FromArgb(255, 232, 151); reader.ScrollToCaret(); }
    }
}

internal static class CitationPresentation
{
    public static string Status(KinshipCitation citation) => citation.CheckStatus switch
    {
        "source" => "Из оригинала",
        "words" => "Слова совпали",
        "forms" => "Совпали словоформы",
        "review" => "Для просмотра",
        _ => "Не проверена"
    };

    public static string Details(KinshipCitation citation) => Status(citation) + ". " + citation.CheckNote +
        "\r\nЦитата: " + citation.Quote + (citation.CheckStatus == "source"
            ? "\r\nПринадлежность цитаты персонажу и смысловая связь определены моделью."
            : "\r\nПредложение оригинала: " + (string.IsNullOrEmpty(citation.SourceSentence)
                ? "Адрес оригинала не указан или проверка ещё не выполнялась." : citation.SourceSentence));

    public static void ShowComparison(IWin32Window owner, KinshipCitation citation)
    {
        using var dialog = new Form
        {
            Text = $"Цитата · Чанк {citation.ChunkNumber}, абзац {citation.ParagraphNumber}, предложение {citation.SentenceNumber}",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(900, 590),
            MinimumSize = new Size(620, 420)
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 65));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        layout.Controls.Add(new TextBox
        {
            Text = Status(citation) + ". " + citation.CheckNote + (citation.CheckStatus == "source"
                ? "\r\nВыбор доказательства и толкование связи — оценка модели."
                : "\r\nЗамечание к цитате не удаляет результат и не останавливает обработку."),
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = dialog.BackColor
        }, 0, 0);
        layout.Controls.Add(new Label { Text = "Цитата (сохранена без изменений)", Dock = DockStyle.Fill }, 0, 1);
        layout.Controls.Add(new RichTextBox { Text = citation.Quote, ReadOnly = true, Dock = DockStyle.Fill, BackColor = Color.White, Font = new Font("Segoe UI", 11) }, 0, 2);
        layout.Controls.Add(new Label { Text = "Предложение оригинала", Dock = DockStyle.Fill }, 0, 3);
        layout.Controls.Add(new RichTextBox { Text = citation.SourceSentence, ReadOnly = true, Dock = DockStyle.Fill, BackColor = Color.FromArgb(255, 253, 247), Font = new Font("Segoe UI", 11) }, 0, 4);
        dialog.Controls.Add(layout); dialog.ShowDialog(owner);
    }
}
