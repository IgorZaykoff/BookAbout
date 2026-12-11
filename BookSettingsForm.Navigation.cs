// Переводит выбор между таблицами персонажей и событий. Для псевдонима переход сначала разрешает
// каноническую карточку.

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly CrossGraphView graphNavigation = new() { Dock = DockStyle.Fill };
    private SplitContainer? navigationSplit;
    private string? selectedCharacterId, selectedEventId;

    private void InitializeGraphNavigation(SplitContainer mainSplit)
    {
        navigationSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            Size = new Size(850, 460), SplitterDistance = 240, Panel1MinSize = 40, Panel2MinSize = 40, Panel1Collapsed = true };
        navigationSplit.Panel1.Controls.Add(graphNavigation);
        navigationSplit.Panel2.Controls.Add(chunkPreview);
        navigationSplit.Panel2.Controls.Add(readingLocation);
        mainSplit.Panel2.Controls.Add(navigationSplit);
        graphNavigation.EventRequested += NavigateToEvent;
        graphNavigation.CharacterRequested += NavigateToCharacter;
        graphNavigation.CitationSelected += ShowNavigationCitation;
        relationsGraphView.NodeSelected += ShowKinshipCharacter;
        eventView.SelectedEventChanged += id => { selectedEventId = id; RefreshGraphNavigation(); };
        eventView.CharacterRequested += NavigateToCharacter;
        indexTabs.SelectedIndexChanged += (_, _) => RefreshGraphNavigation();
    }

    private void RefreshGraphNavigation()
    {
        if (navigationSplit == null) return;
        bool character = indexTabs.SelectedTab == kinshipTab && selectedCharacterId != null;
        bool occurrence = indexTabs.SelectedTab == eventsTab && selectedEventId != null;
        navigationSplit.Panel1Collapsed = !character && !occurrence;
        if (character) graphNavigation.ShowCharacter(selectedCharacterId!);
        else if (occurrence) graphNavigation.ShowEvent(selectedEventId!);
        else graphNavigation.ClearSelection();
    }

    private string CanonicalCharacter(string id)
    {
        var seen = new HashSet<string>();
        while (seen.Add(id) && kinshipGraph?.Redirects.FirstOrDefault(r => r.SourceId == id) is { } r) id = r.CanonicalId;
        return id;
    }

    private void ShowKinshipCharacter(string id)
    {
        if (updatingKinship || kinshipGraph == null) return;
        id = CanonicalCharacter(id);
        var person = kinshipGraph.Characters.FirstOrDefault(c => c.Id == id);
        if (person == null) return;
        selectedCharacterId = id;
        relationsGraphView.SelectNode(id);
        var evaluation = kinshipGraph.Importance.LastOrDefault(i => i.CharacterId == id);
        string assessment = HasImportance(kinshipGraph)
            ? $"\nРоль: {ImportanceLabel(evaluation?.Status)}. {evaluation?.Reason}\nРазных предложений: {MentionSentences(person)}. Эпизодов: {evaluation?.SceneCount}."
            : "\nАрхив v4: основность персонажа не оценивалась.";
        ShowKinshipCitations(person.Mentions, $"{person.Name}. Обозначения: {string.Join(", ", person.Aliases)}" + assessment);
        RefreshGraphNavigation();
    }

    private void NavigateToEvent(string id)
    {
        if (eventGraph == null) return;
        id = EventReducer.Canon(eventGraph, id);
        if (!eventGraph.Events.Any(e => e.Id == id)) return;
        indexTabs.SelectedTab = eventsTab;
        eventView.OpenEvent(id);
    }

    private void NavigateToCharacter(string id)
    {
        if (kinshipGraph == null) return;
        id = CanonicalCharacter(id);
        if (!kinshipGraph.Characters.Any(c => c.Id == id)) return;
        // A participant can be secondary even when the principal-character filter is active.
        if (displayedKinshipGraph?.Characters.Any(c => c.Id == id) != true) allCharacters.Checked = true;
        indexTabs.SelectedTab = kinshipTab;
        selectedCharacterId = id;
        relationshipViews.SelectedTab = graphPage;
        ShowKinshipCharacter(id);
        relationsGraphView.Fit();
    }

    private void ShowNavigationCitation(KinshipCitation citation)
    {
        if (LoadedBook == null) return;
        var paragraphs = TextIndex.For(LoadedBook).Paragraphs;
        if (citation.BookId != ResultStore.BookId(LoadedBook) || citation.ParagraphNumber < 1 || citation.ParagraphNumber > paragraphs.Length) return;
        var p = paragraphs[citation.ParagraphNumber - 1];
        readingLocation.Text = $"Связанные графы · Чанк №{citation.ChunkNumber} · Абзац №{citation.ParagraphNumber} · Предложение №{citation.SentenceNumber}";
        ShowTextRange(p.Start, p.End);
        string quote = citation.Quote.Replace("\r\n", "\n");
        int at = quote.Length == 0 ? -1 : chunkPreview.Text.IndexOf(quote, StringComparison.Ordinal);
        if (at >= 0) { chunkPreview.Select(at, quote.Length); chunkPreview.SelectionBackColor = Color.FromArgb(255, 232, 151); chunkPreview.ScrollToCaret(); }
    }
}
