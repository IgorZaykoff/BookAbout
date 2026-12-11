// Связывает представления графа персонажей и графа событий. При смене выбранного объекта обновляет
// таблицу связанных объектов.

namespace BookForm;

// Read-only navigation between saved graph layers. Matching always uses stable IDs.
public sealed class CrossGraphView : UserControl
{
    private readonly Label heading = new() { Dock = DockStyle.Top, Height = 44, AutoEllipsis = true };
    private readonly Button open = new() { Text = "Перейти", Width = 175, Height = 26, Enabled = false };
    private readonly Label hint = new() { AutoSize = true, Margin = new Padding(7, 6, 0, 0) };
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage eventPage = new("События героя"), peoplePage = new("Участники"), graphPage = new("Связи участников"), relationsPage = new("Таблица связей");
    private readonly DataGridView eventRows = Grid(), participantRows = Grid(), relationRows = Grid();
    private readonly RelationsGraphView relationGraph = new() { Dock = DockStyle.Fill, AccessibleName = "Связи участников выбранного события" };
    private EventGraph? events;
    private KinshipGraph? people;
    private KinshipGraph? participantGraph;
    private string? mode, selectedId, targetPerson;
    private bool updating, mismatchedEvents;
    private sealed record ParticipantRow(string? Id, KinshipCitation[] Evidence);

    public event Action<string>? EventRequested;
    public event Action<string>? CharacterRequested;
    public event Action<KinshipCitation>? CitationSelected;

    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = Color.White, BorderStyle = BorderStyle.FixedSingle
    };
    private static void Columns(DataGridView grid, params string[] names)
    {
        foreach (string name in names)
        {
            int i = grid.Columns.Add("c" + grid.Columns.Count, name);
            grid.Columns[i].SortMode = DataGridViewColumnSortMode.NotSortable;
        }
    }

    public CrossGraphView()
    {
        Columns(eventRows, "Событие", "Роль героя", "Время / статус");
        Columns(participantRows, "Участник", "Роль в событии", "Обозначения в тексте");
        Columns(relationRows, "Персонаж А", "Отношение", "Персонаж Б", "Оценка / время");
        eventRows.Columns[0].FillWeight = 180;
        eventPage.Controls.Add(eventRows); peoplePage.Controls.Add(participantRows); relationsPage.Controls.Add(relationRows);
        var graphActions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, WrapContents = false };
        void GraphButton(string text, Action action, int width)
        {
            var button = new Button { Text = text, Width = width, Height = 26 };
            button.Click += (_, _) => action(); graphActions.Controls.Add(button);
        }
        GraphButton("Вписать", relationGraph.Fit, 75);
        GraphButton("+", () => relationGraph.ZoomBy(1.25f), 30);
        GraphButton("−", () => relationGraph.ZoomBy(.8f), 30);
        graphPage.Controls.Add(relationGraph); graphPage.Controls.Add(graphActions);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 32, WrapContents = false, AutoScroll = true };
        actions.Controls.AddRange([open, hint]);
        Controls.Add(tabs); Controls.Add(actions); Controls.Add(heading);
        open.Click += (_, _) => OpenSelection();
        eventRows.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenSelection(); };
        participantRows.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenSelection(); };
        eventRows.CurrentCellChanged += (_, _) =>
        {
            if (updating || mode != "character") return;
            UpdateButton();
            if (eventRows.CurrentRow?.Tag is BookEvent item)
                Emit(item.Participants.Where(p => Canonical(p.PersonId) == selectedId).SelectMany(p => p.Evidence));
        };
        participantRows.CurrentCellChanged += (_, _) =>
        {
            if (updating || mode != "event") return;
            targetPerson = (participantRows.CurrentRow?.Tag as ParticipantRow)?.Id;
            UpdateButton();
            if (participantRows.CurrentRow?.Tag is ParticipantRow item) Emit(item.Evidence);
        };
        relationRows.CurrentCellChanged += (_, _) =>
        {
            if (!updating && tabs.SelectedTab == relationsPage && relationRows.CurrentRow?.Tag is KinshipRelation relation)
                SelectRelation(relation.Id);
        };
        relationGraph.NodeSelected += id => { targetPerson = id; UpdateButton(); };
        relationGraph.RelationSelected += SelectRelation;
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (updating) return;
            if (tabs.SelectedTab == graphPage) relationGraph.Fit();
            if (tabs.SelectedTab == peoplePage) targetPerson = (participantRows.CurrentRow?.Tag as ParticipantRow)?.Id;
            if (tabs.SelectedTab == relationsPage && relationRows.CurrentRow?.Tag is KinshipRelation relation) SelectRelation(relation.Id);
            UpdateButton();
        };
        ClearSelection();
    }

    public void SetData(EventGraph? events, KinshipGraph? people)
    {
        bool sameBook = this.people != null && people != null && this.people.BookId == people.BookId && this.people.ChunkHash == people.ChunkHash;
        this.people = people;
        mismatchedEvents = events != null && people != null && (events.BookId != people.BookId || events.ChunkHash != people.ChunkHash || events.CharacterFingerprint != EventAnalysis.Fingerprint(people));
        this.events = mismatchedEvents ? null : events;
        if (!sameBook || people == null) { ClearSelection(); return; }
        if (mode == "character" && selectedId != null) ShowCharacter(selectedId);
        else if (mode == "event" && selectedId != null && this.events != null) ShowEvent(selectedId);
        else ClearSelection();
    }

    public void ShowCharacter(string id)
    {
        id = Canonical(id);
        var person = people?.Characters.FirstOrDefault(p => p.Id == id);
        if (person == null) { ClearSelection(); return; }
        string? previous = mode == "character" && selectedId == id ? (eventRows.CurrentRow?.Tag as BookEvent)?.Id : null;
        updating = true;
        try
        {
            mode = "character"; selectedId = id; targetPerson = null;
            tabs.TabPages.Clear(); tabs.TabPages.Add(eventPage); eventRows.Rows.Clear();
            var matches = events?.Events.Where(e => e.Participants.Any(p => p.PersonId.Length > 0 && Canonical(p.PersonId) == id))
                .OrderBy(e => e.NarrativePosition).ThenBy(e => e.Id).ToArray() ?? [];
            foreach (var item in matches)
            {
                string roles = string.Join(", ", item.Participants.Where(p => Canonical(p.PersonId) == id).Select(p => Role(p.Role)).Distinct());
                int row = eventRows.Rows.Add(item.Title, roles, (item.Time.Length > 0 ? item.Time + " · " : "") + EventProtocol.StatusLabel(item.Status));
                eventRows.Rows[row].Tag = item;
                eventRows.Rows[row].Cells[0].ToolTipText = item.Id + ": " + item.Summary;
            }
            if (previous != null && eventRows.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as BookEvent)?.Id == previous) is { } found)
                eventRows.CurrentCell = found.Cells[0];
            heading.Text = $"События героя: {person.Name} · {matches.Length}\n" +
                (events == null ? mismatchedEvents ? "События относятся к другому анализу. Откройте совместимые результаты." : "Анализ событий ещё не выполнен. Нажмите «Определить события»." :
                matches.Length == 0 ? events.Complete ? "В сохранённых результатах события с этим участником не найдены." : "В обработанной части события с этим участником пока не найдены." :
                events.Complete ? "Порядок первого упоминания в книге. Выберите событие для перехода." : "Частичный результат: список пополняется по мере обработки.");
            hint.Text = "Двойной щелчок — открыть событие";
        }
        finally { updating = false; UpdateButton(); }
    }

    public void ShowEvent(string id)
    {
        if (events == null || people == null) { ClearSelection(); return; }
        id = EventReducer.Canon(events, id);
        var item = events.Events.FirstOrDefault(e => e.Id == id);
        if (item == null) { ClearSelection(); return; }
        TabPage? previousTab = mode == "event" && selectedId == id ? tabs.SelectedTab : null;
        string? previousPerson = mode == "event" && selectedId == id ? targetPerson : null;
        updating = true;
        try
        {
            mode = "event"; selectedId = id; targetPerson = null;
            tabs.TabPages.Clear(); tabs.TabPages.AddRange([peoplePage, graphPage, relationsPage]);
            participantRows.Rows.Clear(); relationRows.Rows.Clear();
            var byId = people.Characters.ToDictionary(p => p.Id);
            var known = new HashSet<string>();
            var grouped = item.Participants.GroupBy(p =>
            {
                string canonical = Canonical(p.PersonId);
                return p.PersonId.Length > 0 && byId.ContainsKey(canonical) ? (Id: canonical, Unknown: "") : (Id: "", Unknown: p.Designation);
            });
            foreach (var group in grouped)
            {
                string? personId = group.Key.Id.Length > 0 ? group.Key.Id : null;
                if (personId != null) known.Add(personId);
                string name = personId != null ? byId[personId].Name : (group.Key.Unknown.Length > 0 ? group.Key.Unknown : "Участник не определён") + " (не отождествлён)";
                string roles = string.Join(", ", group.Select(p => Role(p.Role)).Distinct());
                int row = participantRows.Rows.Add(name, roles, string.Join(", ", group.Select(p => p.Designation).Where(s => s.Length > 0).Distinct()));
                participantRows.Rows[row].Tag = new ParticipantRow(personId, group.SelectMany(p => p.Evidence).DistinctBy(c => (c.Start, c.End)).ToArray());
                if (personId != null) participantRows.Rows[row].Cells[0].ToolTipText = personId;
            }
            var relations = people.Relations.Select(r => r with { SubjectId = Canonical(r.SubjectId), ObjectId = Canonical(r.ObjectId) })
                .Where(r => r.SubjectId != r.ObjectId && known.Contains(r.SubjectId) && known.Contains(r.ObjectId)).ToArray();
            participantGraph = people with { Characters = people.Characters.Where(p => known.Contains(p.Id)).ToArray(), Relations = relations };
            relationGraph.SetGraph(participantGraph);
            foreach (var relation in relations)
            {
                int row = relationRows.Rows.Add(byId[relation.SubjectId].Name, (relation.Symmetric ? "↔ " : "→ ") + relation.Term, byId[relation.ObjectId].Name,
                    (relation.Status == "ambiguous" ? "Неоднозначно" : "Прямое сообщение") + (relation.NarrativeTime.Length > 0 ? " · " + relation.NarrativeTime : ""));
                relationRows.Rows[row].Tag = relation;
                foreach (DataGridViewCell cell in relationRows.Rows[row].Cells) cell.ToolTipText = relation.Explanation;
            }
            if (previousPerson != null && participantRows.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as ParticipantRow)?.Id == previousPerson) is { } found)
                participantRows.CurrentCell = found.Cells[0];
            targetPerson = (participantRows.CurrentRow?.Tag as ParticipantRow)?.Id;
            if (previousTab != null && tabs.TabPages.Contains(previousTab)) tabs.SelectedTab = previousTab;
            graphPage.Text = $"Связи участников ({relations.Length})";
            heading.Text = $"Участники события: {item.Title} · {participantRows.Rows.Count}\n" +
                (participantRows.Rows.Count == 0 ? "Участники в сохранённом описании не указаны." :
                relations.Length == 0 ? "Отношения между этими участниками в анализе книги не найдены." :
                "Отношения взяты из всей книги; они не обязательно действуют в момент события.");
            hint.Text = "Двойной щелчок по участнику — открыть героя";
        }
        finally { updating = false; UpdateButton(); }
    }

    public void ClearSelection()
    {
        updating = true;
        try
        {
            mode = selectedId = targetPerson = null; participantGraph = null;
            eventRows.Rows.Clear(); participantRows.Rows.Clear(); relationRows.Rows.Clear(); relationGraph.SetGraph(null);
            tabs.TabPages.Clear(); tabs.TabPages.Add(eventPage);
            heading.Text = "Выберите героя — здесь появятся его события.\nВыберите событие — здесь появятся участники и их отношения.";
            hint.Text = "";
        }
        finally { updating = false; UpdateButton(); }
    }

    private string Canonical(string id)
    {
        var visited = new HashSet<string>();
        while (people != null && visited.Add(id) && people.Redirects.FirstOrDefault(r => r.SourceId == id) is { } redirect) id = redirect.CanonicalId;
        return id;
    }
    private void UpdateButton()
    {
        open.Text = mode == "event" ? "Перейти к герою" : "Перейти к событию";
        open.Enabled = mode == "character" ? eventRows.CurrentRow?.Tag is BookEvent : mode == "event" && targetPerson != null;
    }
    private void OpenSelection()
    {
        if (mode == "character" && eventRows.CurrentRow?.Tag is BookEvent item) EventRequested?.Invoke(item.Id);
        else if (mode == "event" && targetPerson != null) CharacterRequested?.Invoke(targetPerson);
    }
    private void SelectRelation(string id)
    {
        var relation = participantGraph?.Relations.FirstOrDefault(r => r.Id == id);
        if (relation == null) return;
        relationGraph.SelectRelation(id); Emit(relation.Evidence);
    }
    private void Emit(IEnumerable<KinshipCitation> citations)
    {
        if (citations.FirstOrDefault() is { } first) CitationSelected?.Invoke(first);
    }
    private static string Role(string role) => role switch
    {
        "initiator" => "инициатор", "recipient" => "адресат", "witness" => "свидетель", "affected" => "затронут событием",
        "helper" => "помощник", "opponent" => "противник", _ => "участник"
    };
}
