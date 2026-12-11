// Показывает персонажей, их упоминания и отношения. При восстановлении проверяются книга, поставщик и
// модель, чтобы чужой граф не появился в текущем окне.

using System.Net.Http;
using System.Text.Json;
using System.Diagnostics;

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly GroupBox analysisModeGroup = new()
    {
        Text = "Путь 1 — герои, отношения и события",
        Location = new Point(16, 466),
        Size = new Size(1532, 64),
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
    };
    private readonly RadioButton modeA = new() { Text = "A — совместно + неоднозначности", Visible = false, AutoSize = true, Checked = true, Margin = new Padding(0, 7, 16, 0) };
    private readonly RadioButton modeB = new() { Text = "B — сначала герои, затем связи", Visible = false, AutoSize = true, Margin = new Padding(0, 7, 16, 0) };
    private string SelectedAnalysisMode => "A";
    private readonly ToolTip analysisTips = new();
    private readonly RadioButton principalOnly = new() { Text = "Основные", AutoSize = true, Checked = true, Margin = new Padding(0, 5, 14, 0) };
    private readonly RadioButton allCharacters = new() { Text = "Все персонажи", AutoSize = true, Margin = new Padding(0, 5, 0, 0) };
    private string? filterGraphKey;
    private string selectedEvidenceExplanation = "";
    private KinshipGraph? displayedKinshipGraph;
    private readonly TabPage kinshipTab = new("Связи");
    private readonly RelationsGraphView relationsGraphView = new() { Dock = DockStyle.Fill };
    private readonly DataGridView kinshipGrid = IndexGrid();
    private readonly DataGridView evidenceGrid = IndexGrid();
    private readonly DataGridView charactersGrid = IndexGrid(), aliasesGrid = IndexGrid(), identitiesGrid = IndexGrid();
    private readonly TabControl relationshipViews = new() { Dock = DockStyle.Fill, Multiline = true };
    private readonly TabPage graphPage = new("Граф"), listPage = new("Таблица"), charactersPage = new("Герои"), aliasesPage = new("Aliases"), identitiesPage = new("Отождествления");
    private readonly TextBox evidenceDetails = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BackColor = Color.FromArgb(255, 253, 247),
        Text = "Выберите цитату. Двойной щелчок откроет сравнение с оригиналом."
    };
    private readonly Label kinshipSummary = new()
    {
        Dock = DockStyle.Top,
        Height = 58,
        AutoEllipsis = true,
        Text = "Выберите книгу и завершите разбиение на чанки. Затем нажмите «Определить героев и связи»."
    };
    private KinshipGraph? kinshipGraph;
    private int kinshipViewRead;
    private string? kinshipFolder;
    private bool kinshipRunning, updatingKinship;
    private readonly Label graphSources=new(){AutoSize=true,Margin=new Padding(10,3,0,0)};
    private void RefreshGraphSources()
    {
        graphSources.Text=kinshipGraph==null?"Основные герои, их обозначения и отношения":
            $"Граф героев: {kinshipGraph.Provider} / {kinshipGraph.Model}"+
            (eventGraph==null?"":$"\nГраф событий: {eventModelSource}");
    }

    private void InitializeKinshipControls()
    {
        var modes = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(7, 0, 0, 0), WrapContents = false, AutoScroll = true };
        modes.Controls.Add(retellingMode);InitializeNonfictionOptions(modes);modes.Controls.Add(createRetelling); analysisModeGroup.Text="Создание текста"; modes.Controls.Add(graphSources);RefreshGraphSources();
        analysisModeGroup.Controls.Add(modes); Controls.Add(analysisModeGroup);
        analysisTips.SetToolTip(principalOnly, "Основной состав уточняется по мере чтения книги. Полный реестр остаётся доступен в разделе «Все персонажи».");
        FormClosed += (_, _) => { analysisTips.Dispose(); modeA.Dispose(); modeB.Dispose(); };
        void FilterChanged(object? sender, EventArgs args)
        {
            if (!updatingKinship && kinshipGraph != null && sender is RadioButton { Checked: true }) ShowKinshipGraph(kinshipGraph);
        }
        principalOnly.CheckedChanged += FilterChanged; allCharacters.CheckedChanged += FilterChanged;
        foreach (var column in new[] { ("a", "Персонаж А", 100), ("term", "Отношение", 100), ("b", "Персонаж Б", 100), ("status", "Оценка LLM", 100) })
        {
            kinshipGrid.Columns.Add(column.Item1, column.Item2);
            kinshipGrid.Columns[column.Item1]!.FillWeight = column.Item3;
            kinshipGrid.Columns[column.Item1]!.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        foreach (var column in new[] { ("chunk", "Чанк", 45), ("paragraph", "Абзац", 45), ("sentence", "Предл.", 45), ("check", "Проверка", 85), ("quote", "Цитата", 220) })
        {
            evidenceGrid.Columns.Add(column.Item1, column.Item2);
            evidenceGrid.Columns[column.Item1]!.FillWeight = column.Item3;
            evidenceGrid.Columns[column.Item1]!.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        void Columns(DataGridView grid, params (string Name, string Title, int Weight)[] columns)
        {
            foreach (var c in columns) { grid.Columns.Add(c.Name, c.Title); grid.Columns[c.Name]!.FillWeight = c.Weight; grid.Columns[c.Name]!.SortMode = DataGridViewColumnSortMode.NotSortable; }
        }
        Columns(charactersGrid, ("name", "Герой", 100), ("aliases", "Обозначения / aliases", 160),
            ("importance", "Роль", 85), ("mentions", "Предложения", 70), ("scenes", "Эпизоды", 60), ("reason", "Основание оценки", 210));
        Columns(aliasesGrid, ("name", "Герой", 90), ("alias", "Alias", 100), ("scope", "Область / оценка", 110), ("reason", "Основание", 180));
        Columns(identitiesGrid, ("left", "Персонаж А", 90), ("right", "Персонаж Б", 90), ("result", "Решение", 100), ("reason", "Основание", 190));
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 124));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 65)); table.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, WrapContents = false };
        void ActionButton(string title, Action action, int width)
        {
            var button = new Button { Text = title, Width = width, Height = 26, Margin = new Padding(2, 0, 2, 0) };
            button.Click += (_, _) => action(); bar.Controls.Add(button);
        }
        ActionButton("Вписать", relationsGraphView.Fit, 75);
        ActionButton("Развернуть", () =>
        {
            if (kinshipGraph == null || LoadedBook == null) return;
            using var window = new RelationsGraphForm(displayedKinshipGraph ?? kinshipGraph, LoadedBook, eventGraph, kinshipGraph);
            window.ShowDialog(this);
            if (window.RequestedEventId is { } eventId) NavigateToEvent(eventId);
        }, 92);
        ActionButton("+", () => relationsGraphView.ZoomBy(1.25f), 32);
        ActionButton("−", () => relationsGraphView.ZoomBy(.8f), 32);
        bar.Controls.Add(new Label { Text = "Пунктир: спорно · Без стрелки: взаимно", AutoSize = true, Margin = new Padding(4, 6, 0, 0) });
        graphPage.Controls.Add(relationsGraphView); graphPage.Controls.Add(bar);
        listPage.Controls.Add(kinshipGrid); charactersPage.Controls.Add(charactersGrid); aliasesPage.Controls.Add(aliasesGrid); identitiesPage.Controls.Add(identitiesGrid);
        relationshipViews.TabPages.AddRange([graphPage, listPage, charactersPage, aliasesPage, identitiesPage]);
        relationshipViews.SelectedIndexChanged += (_, _) => { if (relationshipViews.SelectedTab == graphPage) relationsGraphView.Fit(); ShowSelectedKinshipItem(); };
        relationsGraphView.RelationSelected += id =>
        {
            var row = kinshipGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as KinshipRelation)?.Id == id);
            if (row != null) { kinshipGrid.CurrentCell = row.Cells[0]; ShowKinshipRelation(); }
        };
        var filterBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, WrapContents = false };
        filterBar.Controls.AddRange([principalOnly, allCharacters]);
        var summaryPanel = new Panel { Dock = DockStyle.Fill };
        kinshipSummary.Dock = DockStyle.Fill;
        summaryPanel.Controls.Add(kinshipSummary); summaryPanel.Controls.Add(filterBar);
        table.Controls.Add(summaryPanel, 0, 0); table.Controls.Add(relationshipViews, 0, 1); table.Controls.Add(evidenceGrid, 0, 2); table.Controls.Add(evidenceDetails, 0, 3);
        kinshipTab.Controls.Add(table); indexTabs.TabPages.Add(kinshipTab);
        kinshipGrid.CurrentCellChanged += (_, _) => { if (relationshipViews.SelectedTab == listPage || relationshipViews.SelectedTab == graphPage) ShowKinshipRelation(); };
        charactersGrid.CurrentCellChanged += (_, _) => { if (relationshipViews.SelectedTab == charactersPage) ShowSelectedKinshipItem(); };
        aliasesGrid.CurrentCellChanged += (_, _) => { if (relationshipViews.SelectedTab == aliasesPage) ShowSelectedKinshipItem(); };
        identitiesGrid.CurrentCellChanged += (_, _) => { if (relationshipViews.SelectedTab == identitiesPage) ShowSelectedKinshipItem(); };
        evidenceGrid.CurrentCellChanged += (_, _) => ShowKinshipEvidence();
        evidenceGrid.CellDoubleClick += (_, _) => { if (evidenceGrid.CurrentRow?.Tag is KinshipCitation citation) CitationPresentation.ShowComparison(this, citation); };
    }

    private static bool HasImportance(KinshipGraph graph) => graph.Version.StartsWith("relations-v5", StringComparison.Ordinal);

    internal static KinshipGraph SelectCharacters(KinshipGraph graph, bool onlyMain)
    {
        if (!onlyMain || !HasImportance(graph)) return graph;
        var ids = graph.Importance.Where(i => i.Status == "main").Select(i => i.CharacterId).ToHashSet(StringComparer.Ordinal);
        string Canonical(string id)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (visited.Add(id) && graph.Redirects.FirstOrDefault(r => r.SourceId == id) is { } redirect) id = redirect.CanonicalId;
            return id;
        }
        return graph with
        {
            Characters = graph.Characters.Where(c => ids.Contains(c.Id)).ToArray(),
            Relations = graph.Relations.Where(r => ids.Contains(r.SubjectId) && ids.Contains(r.ObjectId)).ToArray(),
            AliasFacts = graph.AliasFacts.Where(a => ids.Contains(Canonical(a.CharacterId))).ToArray(),
            IdentityDecisions = graph.IdentityDecisions.Where(d => ids.Contains(Canonical(d.LeftId)) || ids.Contains(Canonical(d.RightId))).ToArray()
        };
    }

    private static int MentionSentences(KinshipCharacter person) => person.Mentions.Where(m => m.SentenceNumber > 0)
        .Select(m => (m.BookId, m.SentenceNumber)).Distinct().Count();

    private static string ImportanceLabel(string? status) => status switch
    {
        "main" => "Основной",
        "supporting" => "Второстепенный",
        "incidental" => "Эпизодический",
        "uncertain" => "Не определено",
        _ => "Не оценено"
    };

    private void ShowKinshipGraph(KinshipGraph graph)
    {
        kinshipGraph = graph;
        string? selected = (kinshipGrid.CurrentRow?.Tag as KinshipRelation)?.Id;
        updatingKinship = true;
        try
        {
            bool modern = HasImportance(graph);
            string key = graph.BookId + "|" + graph.Version;
            principalOnly.Enabled = modern;
            if (filterGraphKey != key)
            {
                filterGraphKey = key;
                principalOnly.Checked = modern; allCharacters.Checked = !modern;
            }
            if (!modern) allCharacters.Checked = true;
            var view = displayedKinshipGraph = SelectCharacters(graph, principalOnly.Checked);
            var importance = graph.Importance.GroupBy(i => i.CharacterId).ToDictionary(g => g.Key, g => g.Last());
            kinshipGrid.Rows.Clear(); charactersGrid.Rows.Clear(); aliasesGrid.Rows.Clear(); identitiesGrid.Rows.Clear();
            var people = graph.Characters.ToDictionary(c => c.Id);
            foreach (var r in view.Relations)
            {
                if (!people.TryGetValue(r.SubjectId, out var subject) || !people.TryGetValue(r.ObjectId, out var obj)) continue;
                int row = kinshipGrid.Rows.Add(subject.Name, (r.Symmetric ? "↔ " : "→ ") + r.Term, obj.Name,
                    r.Status == "explicit" ? "Прямое сообщение" : "Неоднозначно");
                kinshipGrid.Rows[row].Tag = r;
                if (r.Status != "explicit") kinshipGrid.Rows[row].DefaultCellStyle.ForeColor = Color.DarkOrange;
            }
            var previous = kinshipGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as KinshipRelation)?.Id == selected);
            if (previous != null) kinshipGrid.CurrentCell = previous.Cells[0];
            foreach (var c in view.Characters)
            {
                importance.TryGetValue(c.Id, out var evaluation);
                int row = charactersGrid.Rows.Add(c.Name, string.Join(", ", c.Aliases), modern ? ImportanceLabel(evaluation?.Status) : "Не оценивалась",
                    MentionSentences(c), modern && evaluation != null ? (object)evaluation.SceneCount : "—", modern ? evaluation?.Reason ?? "Оценка ещё не получена" : "Архив v4");
                charactersGrid.Rows[row].Cells["mentions"].ToolTipText = "Число разных предложений, связанных с персонажем. Несколько цитат одного предложения учитываются один раз.";
                charactersGrid.Rows[row].Cells["reason"].ToolTipText = modern ? evaluation?.Reason ?? "Оценка ещё не получена" : "В прежнем анализе основные герои отдельно не выделялись.";
                charactersGrid.Rows[row].Tag = c;
            }
            string Name(string id) => graph.SourceCharacters.FirstOrDefault(c => c.Id == id)?.Name ?? people.GetValueOrDefault(id)?.Name ?? id;
            foreach (var alias in view.AliasFacts)
            {
                int row = aliasesGrid.Rows.Add(Name(alias.CharacterId), alias.Text, alias.Scope + " / " + alias.Certainty, alias.Explanation);
                aliasesGrid.Rows[row].Tag = alias;
            }
            foreach (var decision in view.IdentityDecisions)
            {
                int row = identitiesGrid.Rows.Add(Name(decision.LeftId), Name(decision.RightId), IdentityOutcome(decision.Outcome), decision.Explanation);
                identitiesGrid.Rows[row].Tag = decision;
                if (decision.Outcome != "merged" && decision.Outcome != "different") identitiesGrid.Rows[row].DefaultCellStyle.ForeColor = Color.DarkOrange;
            }
            charactersPage.Text = $"Герои ({view.Characters.Length})"; aliasesPage.Text = $"Aliases ({view.AliasFacts.Length})";
            identitiesPage.Text = $"Отождествления ({view.IdentityDecisions.Length})";
            kinshipTab.Text = $"Связи ({view.Relations.Length})";
            relationsGraphView.SetGraph(view);
            int reviews = graph.Characters.SelectMany(c => c.Mentions).Concat(graph.Relations.SelectMany(r => r.Evidence))
                .Concat(graph.AliasFacts.SelectMany(a => a.Evidence)).Concat(graph.IdentityDecisions.SelectMany(d => d.Evidence))
                .DistinctBy(e => (e.SentenceNumber, e.Quote)).Count(e => e.CheckStatus == "review");
            if (modern)
            {
                string state = graph.ImportanceFinal ? "Основной состав определён" : "Основной состав предварительный";
                int mainCount = graph.Characters.Count(c => importance.GetValueOrDefault(c.Id)?.Status == "main");
                kinshipSummary.Text = $"{state}. Фрагменты: {graph.CompletedUnits}/{graph.TotalUnits}. Основных: {mainCount}; всего персонажей: {graph.Characters.Length}.\n" +
                    (principalOnly.Checked && mainCount == 0 ? "Основные герои пока не определены. Полный реестр доступен в разделе «Все персонажи»." :
                    $"Показано героев: {view.Characters.Length}; связей: {view.Relations.Length}. Цитат для просмотра: {reviews}. Основание оценки — в таблице героев.");
                if(graph.FactIssues.Length>0)kinshipSummary.Text+=$"\nПроверка фактов: ожидают решения {graph.FactIssues.Count(f=>f.Verdict=="pending")}, неоднозначны {graph.FactIssues.Count(f=>f.Verdict=="uncertain")}. Основания сохранены в fact-review.json (кнопка «Результаты»).";
                if(graph.SafetyVersion!=StoryFactSafety.Version)kinshipSummary.Text+="\nАрхивный граф: новая проверка ID и смысловых связей ещё не выполнена.";
            }
            else kinshipSummary.Text = $"Архив v4. Фрагменты: {graph.CompletedUnits}/{graph.TotalUnits}. Персонажей: {graph.Characters.Length}; связей: {graph.Relations.Length}.\n" +
                "В прежнем анализе основные герои не выделялись. Новый запуск создаст отдельный результат.";
        }
        finally { updatingKinship = false; }
        if (displayedKinshipGraph?.Characters.Any(c => c.Id == selectedCharacterId) != true) selectedCharacterId = null;
        graphNavigation.SetData(eventGraph, graph);
        ShowSelectedKinshipItem();
        RefreshGraphSources();
    }

    private static string IdentityOutcome(string outcome) => outcome switch
    {
        "merged" => "Объединены",
        "different" => "Разные герои",
        "uncertain" => "Неоднозначно",
        "conflict" => "Противоречие",
        "missing-evidence" => "Нет основания",
        "unknown-endpoint" => "Герой не определён",
        _ => outcome
    };

    private void ShowSelectedKinshipItem()
    {
        if (updatingKinship) return;
        if (relationshipViews.SelectedTab == charactersPage)
        {
            if (charactersGrid.CurrentRow?.Tag is KinshipCharacter c)
            {
                ShowKinshipCharacter(c.Id);
            }
            else {selectedCharacterId=null;RefreshGraphNavigation();ShowKinshipCitations([], "");}
        }
        else if (relationshipViews.SelectedTab == aliasesPage)
        {
            if (aliasesGrid.CurrentRow?.Tag is AliasFact a) {selectedCharacterId=CanonicalCharacter(a.CharacterId);RefreshGraphNavigation();ShowKinshipCitations(a.Evidence, a.Explanation + "\nОбласть: " + a.Scope);}
            else {selectedCharacterId=null;RefreshGraphNavigation();ShowKinshipCitations([], "");}
        }
        else if (relationshipViews.SelectedTab == identitiesPage)
        {
            selectedCharacterId=null;RefreshGraphNavigation();
            if (identitiesGrid.CurrentRow?.Tag is IdentityDecision d) ShowKinshipCitations(d.Evidence, IdentityOutcome(d.Outcome) + ". " + d.Explanation);
            else ShowKinshipCitations([], "");
        }
        else if (relationshipViews.SelectedTab == graphPage && selectedCharacterId is { } id) ShowKinshipCharacter(id);
        else ShowKinshipRelation();
    }

    private void ShowKinshipRelation()
    {
        if (updatingKinship) return;
        selectedCharacterId = null; RefreshGraphNavigation();
        if (kinshipGrid.CurrentRow?.Tag is not KinshipRelation relation) { ShowKinshipCitations([], ""); return; }
        relationsGraphView.SelectRelation(relation.Id);
        ShowKinshipCitations(relation.Evidence, relation.Explanation + "\n" + relation.NarrativeTime);
    }

    // Показывает исходные места, подтверждающие выбранную связь. Цитаты отображаются в контексте
    // соответствующей карточки персонажа.
    private void ShowKinshipCitations(IEnumerable<KinshipCitation> citations, string explanation)
    {
        evidenceGrid.Rows.Clear(); selectedEvidenceExplanation = explanation.ReplaceLineEndings(Environment.NewLine); evidenceDetails.Text = selectedEvidenceExplanation;
        foreach (var e in citations)
        {
            int row = evidenceGrid.Rows.Add(e.ChunkNumber, e.ParagraphNumber, e.SentenceNumber, CitationPresentation.Status(e), e.Quote);
            evidenceGrid.Rows[row].Tag = e;
            foreach (DataGridViewCell cell in evidenceGrid.Rows[row].Cells) cell.ToolTipText = explanation + "\n" + CitationPresentation.Details(e);
            if (e.CheckStatus == "review") evidenceGrid.Rows[row].DefaultCellStyle.ForeColor = Color.DarkOrange;
        }
        ShowKinshipEvidence();
    }

    private void ShowKinshipEvidence()
    {
        if (indexTabs.SelectedTab != kinshipTab || LoadedBook == null || evidenceGrid.CurrentRow?.Tag is not KinshipCitation e) return;
        evidenceDetails.Text = (string.IsNullOrEmpty(selectedEvidenceExplanation) ? "" : selectedEvidenceExplanation + "\r\n\r\n") + CitationPresentation.Details(e);
        var paragraphs = TextIndex.For(LoadedBook).Paragraphs;
        if (e.ParagraphNumber < 1 || e.ParagraphNumber > paragraphs.Length)
        { readingLocation.Text = "Адрес предложения от модели отсутствует в книге"; chunkPreview.Text = e.Quote; return; }
        var p = paragraphs[e.ParagraphNumber - 1];
        readingLocation.Text = $"Связи · Чанк №{e.ChunkNumber} · Абзац №{e.ParagraphNumber} · Предложение №{e.SentenceNumber}";
        ShowTextRange(p.Start, p.End);
        // RTF normalizes paragraph separators. Locate the actual quotation in rendered text before highlighting.
        string match = (string.IsNullOrEmpty(e.MatchedText) ? e.Quote : e.MatchedText).Replace("\r\n", "\n");
        int at = string.IsNullOrEmpty(match) ? -1 : chunkPreview.Text.IndexOf(match, StringComparison.Ordinal);
        if (at >= 0) { chunkPreview.Select(at, match.Length); chunkPreview.SelectionBackColor = Color.FromArgb(255, 232, 151); chunkPreview.ScrollToCaret(); }
    }

    private void ResetKinshipView()
    {
        kinshipViewRead++;
        selectedCharacterId = null;
        ResetEvents();
        kinshipGraph = null; displayedKinshipGraph = null; kinshipFolder = null; filterGraphKey = null; selectedEvidenceExplanation = ""; kinshipGrid.Rows.Clear(); evidenceGrid.Rows.Clear(); kinshipTab.Text = "Связи";
        charactersGrid.Rows.Clear(); aliasesGrid.Rows.Clear(); identitiesGrid.Rows.Clear(); evidenceDetails.Clear();
        charactersPage.Text = "Герои"; aliasesPage.Text = "Aliases"; identitiesPage.Text = "Отождествления";
        relationsGraphView.SetGraph(null);
        graphNavigation.SetData(null,null);RefreshGraphNavigation();
        kinshipSummary.Text = "Нажмите «Определить героев и связи»: основные персонажи, aliases и отношения с цитатами и сохранением результатов.";
        RefreshGraphSources();
    }

    // Последовательно восстанавливает граф и связанные с ним представления. Прежде чем применять
    // прочитанное, сопоставляет запрос с текущим выбором формы.
    private async Task RestoreKinshipView(BookDocument book)
    {
        ResetKinshipView();
        RestoreWorkflow();
        if (resultsFolder == null) return;
        string chunksFolder=resultsFolder,source=OperationProvider("characters"),model=OperationModel("characters"),mode=SelectedAnalysisMode;
        int read=kinshipViewRead,run=processingRun;
        bool Current()=>!IsDisposed&&!Disposing&&read==kinshipViewRead&&run==processingRun&&ReferenceEquals(book,LoadedBook)&&
            resultsFolder==chunksFolder&&OperationProvider("characters")==source&&OperationModel("characters")==model&&SelectedAnalysisMode==mode;
        try
        {
            var restored=await Task.Run(()=>{
            string expected=KinshipAnalysis.Folder(chunksFolder,KinshipDictionary.LoadDefault(),source,model,mode);
            var folder=SavedResultFolder(expected,"relations.json",Path.Combine(chunksFolder,"latest-kinship.json"),Path.Combine(chunksFolder,"kinship"));
            if(folder==null)return (Folder:(string?)null,Graph:(KinshipGraph?)null);
            string saved = Path.Combine(folder, "relations.json");
            if (!File.Exists(saved)) return (Folder:(string?)null,Graph:(KinshipGraph?)null);
            var graph = LibraryCatalog.ReadPeople(saved);
            // A finished graph is an input artifact, independent of the model chosen for retelling.
            // An unfinished analysis remains available only to its original model.
            if((graph.Provider!=source||graph.Model!=model)&&(!graph.Complete||!graph.ImportanceFinal))return (Folder:(string?)null,Graph:(KinshipGraph?)null);
            if (graph.BookId != TextIndex.For(book).BookId || graph.ChunkHash != KinshipAnalysis.ChunkHash(Chunking.LoadChunks(chunksFolder, book)))
                throw new InvalidDataException("Результат относится к другой книге или разбиению.");
            return (Folder:folder,Graph:graph);
            },lifetime.Token);
            if(!Current()||restored.Graph==null)return;
            kinshipFolder = restored.Folder; ShowKinshipGraph(restored.Graph); await RestoreEvents();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        { if(!Current())return;AppLog.Write("kinship.restore.failed", error: ex); kinshipSummary.Text = "Не удалось восстановить родство: " + ex.Message; }
        finally{if(Current())RestoreWorkflow();}
    }

    private async Task FindKinshipAsync()
    {
        if (chunkRunning || kinshipRunning || eventRunning || retellingRunning || refreshing) return;
        if (LoadedBook == null || resultsFolder == null) { chunkStatus.Text = "Сначала выберите книгу и завершите разбиение на чанки."; return; }
        if (!stageProfile.Enabled && string.IsNullOrWhiteSpace(LlmModel)) { chunkStatus.Text = "Выберите модель LLM."; return; }
        string providerName = OperationProvider("characters"), model = OperationModel("characters"), mode = SelectedAnalysisMode;
        SaveSettings();
        var book = LoadedBook; string folder = resultsFolder;
        kinshipRunning = true; SetChunkBusy(true);
        StartProcessingStatus("Подготовка анализа героев",WorkflowPhase.Characters);
        chunkCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        indexTabs.SelectedTab = kinshipTab; chunkStatus.ForeColor = Color.FromArgb(75, 95, 120);
        try
        {
            var chunks = Chunking.LoadChunks(folder, book);
            var dictionary = KinshipDictionary.LoadDefault();
            kinshipFolder = KinshipAnalysis.Folder(folder, dictionary, providerName, model, mode);
            using var guard = new FileStream(Path.Combine(ResultStore.DefaultRoot, "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var progress = new Progress<string>(s => { if (!IsDisposed && kinshipRunning && processingCompletionSummary==null) chunkStatus.Text = s; });
            await using var operation = CreateOperationModel(client); var llm = operation.Model;
            SaveOperationProfile(kinshipFolder);
            var blocks = PublishOnUi<LogicalBlockIndex>(ShowLogicalBlocks,latestOnly:true);
            var publish = PublishOnUi<KinshipGraph>(ShowKinshipGraph,latestOnly:true);
            string prepProvider=OperationProvider("preparation"),prepModel=OperationModel("preparation");
            var logical = await Task.Run(() => LogicalBlocks.Resolve(book, ResultStore.DefaultRoot, prepProvider, prepModel, llm, progress, blocks, chunkCancellation.Token, measuredProgress),chunkCancellation.Token);
            ShowLogicalBlocks(logical);
            var graph = await Task.Run(() => KinshipAnalysis.Run(book, chunks, folder, dictionary, providerName, model,
                llm, progress, publish, chunkCancellation.Token, mode, logical, measuredProgress),chunkCancellation.Token);
            ShowKinshipGraph(graph);
            await RestoreEvents();
            chunkStatus.ForeColor = graph.Complete ? Color.FromArgb(35, 105, 65) : Color.DarkOrange;
            chunkStatus.Text = (graph.Complete ? "Анализ завершён. " : "Частичные результаты сохранены. ") +
                $"Основных героев: {graph.Importance.Count(i => i.Status == "main")}; всего персонажей: {graph.Characters.Length}. " +
                $"Цитаты — на вкладке «Связи», файлы — кнопка «Результаты».";
            int provisionalBlocks = logical.Blocks.Count(b => b.Status == "provisional");
            if (provisionalBlocks > 0) chunkStatus.Text += $" Предварительных блоков диалога: {provisionalBlocks}; см. вкладку «Блоки».";
            if(!graph.Complete)chunkStatus.Text+=" "+string.Join(" ",graph.Warnings.TakeLast(3));
            // Async model disposal can yield to a timer or queued progress callbacks.
            // Freeze the terminal result before releasing resources so N/N cannot hide it.
            processingCompletionSummary=chunkStatus.Text;
        }
        catch (OperationCanceledException)
        { chunkStatus.Text = "Анализ остановлен или истекло время ответа. Готовые результаты сохранены; повторный запуск продолжит работу."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            AppLog.Write("kinship.failed", new { BookId = ResultStore.BookId(book), providerName, model }, ex);
            chunkStatus.ForeColor = Color.Firebrick; chunkStatus.Text = "Связи: " + AppLog.Redact(ex.Message) + " Готовые результаты сохранены.";
        }
        finally
        {
            chunkCancellation.Dispose(); chunkCancellation = null; kinshipRunning = false; SetChunkBusy(false);
            StopProcessingStatus();
            if (closeAfterChunk) Close();
        }
    }
}
