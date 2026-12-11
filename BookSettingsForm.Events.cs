// Открывает граф событий для выбранной книги, подготовки и модели. Смена выбора сбрасывает предыдущее
// представление до публикации нового графа.

using System.Net.Http;
using System.Text.Json;
namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TabPage eventsTab=new("События");
    private readonly EventResultsView eventView=new(){Dock=DockStyle.Fill};
    private bool eventRunning;private string? eventFolder;private EventGraph? eventGraph;
    private int eventViewRead;
    private string eventModelSource="";
    private void InitializeEvents()
    {
        eventsTab.Controls.Add(eventView);indexTabs.TabPages.Add(eventsTab);
        eventView.CitationSelected+=c=>{
            if(LoadedBook==null||indexTabs.SelectedTab!=eventsTab)return;
            var p=TextIndex.For(LoadedBook).Paragraphs[c.ParagraphNumber-1];
            readingLocation.Text=$"События · Чанк №{c.ChunkNumber} · Абзац №{c.ParagraphNumber} · Предложение №{c.SentenceNumber}";
            ShowTextRange(p.Start,p.End);
            string quote=c.Quote.Replace("\r\n","\n");int at=chunkPreview.Text.IndexOf(quote,StringComparison.Ordinal);
            if(at>=0){chunkPreview.Select(at,quote.Length);chunkPreview.SelectionBackColor=Color.FromArgb(255,232,151);chunkPreview.ScrollToCaret();}
        };
    }
    private void ResetEvents(){eventViewRead++;ResetRetellingView();selectedEventId=null;eventGraph=null;eventFolder=null;eventModelSource="";eventView.SetData(null,null,null);graphNavigation.SetData(null,kinshipGraph);eventsTab.Text="События";RefreshGraphNavigation();RefreshGraphSources();}
    private void ShowEvents(EventGraph graph){eventGraph=graph;graphNavigation.SetData(graph,kinshipGraph);eventView.SetData(graph,kinshipGraph,LoadedBook);eventsTab.Text=$"События ({graph.Events.Length})";RefreshGraphNavigation();RefreshGraphSources();}
    private async Task RestoreEvents()
    {
        ResetEvents();RestoreWorkflow();if(resultsFolder==null||LoadedBook==null||kinshipGraph==null)return;
        string chunksFolder=resultsFolder,source=OperationProvider("events"),model=OperationModel("events");var book=LoadedBook;var people=kinshipGraph;
        int read=eventViewRead,run=processingRun;
        bool Current()=>!IsDisposed&&!Disposing&&read==eventViewRead&&run==processingRun&&ReferenceEquals(book,LoadedBook)&&
            ReferenceEquals(people,kinshipGraph)&&resultsFolder==chunksFolder&&OperationProvider("events")==source&&OperationModel("events")==model;
        try{
            var restored=await Task.Run(()=>{
            string expected=EventAnalysis.Folder(chunksFolder,people,source,model);
            string? folder=SavedResultFolder(expected,"events.json",Path.Combine(chunksFolder,"latest-events.json"),Path.Combine(chunksFolder,"events"));
            if(folder==null)return (Folder:(string?)null,Graph:(EventGraph?)null,Source:"");
            using var metadata=JsonDocument.Parse(ResultStore.ReadText(Path.Combine(folder,"run-info.json")));
            var graph=LibraryCatalog.ReadEvents(Path.Combine(folder,"events.json"));
            if(!MatchesModel(metadata.RootElement,source,model)&&!graph.Complete)return (Folder:(string?)null,Graph:(EventGraph?)null,Source:"");
            if(graph.BookId!=TextIndex.For(book).BookId||graph.ChunkHash!=people.ChunkHash||graph.CharacterFingerprint!=EventAnalysis.Fingerprint(people))return (Folder:(string?)null,Graph:(EventGraph?)null,Source:"");
            return (Folder:folder,Graph:graph,Source:$"{metadata.RootElement.GetProperty("provider").GetString()} / {metadata.RootElement.GetProperty("model").GetString()}");
            },lifetime.Token);
            if(!Current()||restored.Graph==null)return;
            eventModelSource=restored.Source;eventFolder=restored.Folder;ShowEvents(restored.Graph);
            if(restored.Graph.Complete)await RestoreRetellingAsync();
        }catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or KeyNotFoundException){if(!Current())return;AppLog.Write("events.restore.failed",error:ex);chunkStatus.Text="События не восстановлены: "+ex.Message;}
    }
    private async Task FindEvents()
    {
        if(chunkRunning||kinshipRunning||eventRunning||retellingRunning||refreshing)return;
        if(LoadedBook==null||resultsFolder==null||kinshipGraph?.Complete!=true||!kinshipGraph.ImportanceFinal){chunkStatus.Text="Сначала завершите определение героев и разбор неоднозначностей.";return;}
        if(!stageProfile.Enabled && string.IsNullOrWhiteSpace(LlmModel)){chunkStatus.Text="Выберите LLM для анализа событий.";return;}
        var book=LoadedBook;var people=kinshipGraph;string folder=resultsFolder,source=OperationProvider("events"),model=OperationModel("events");
        SaveSettings();eventRunning=true;SetChunkBusy(true);StartProcessingStatus("Подготовка анализа событий",WorkflowPhase.Events);
        chunkCancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);indexTabs.SelectedTab=eventsTab;
        chunkStatus.ForeColor=Color.FromArgb(75,95,120);
        try{
            using var guard=new FileStream(Path.Combine(ResultStore.DefaultRoot,"processing.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            using var client=new HttpClient{Timeout=Timeout.InfiniteTimeSpan};await using var operation=CreateOperationModel(client);var llm=operation.Model;
            eventFolder=EventAnalysis.Folder(folder,people,source,model);SaveOperationProfile(eventFolder);
            eventModelSource=source+" / "+model;
            var progress=new Progress<string>(s=>{if(!IsDisposed&&eventRunning)chunkStatus.Text=s;});
            var publish = PublishOnUi<EventGraph>(ShowEvents,latestOnly:true);
            string embedding=EmbeddingModel;
            var graph=await Task.Run(() => EventAnalysis.Run(book,Chunking.LoadChunks(folder,book),folder,people,source,model,llm,progress,publish,chunkCancellation.Token,measuredProgress,buildUnderstandingForCompleted:true,embedding:embedding),chunkCancellation.Token);
            ShowEvents(graph);
            if(graph.Complete)await RestoreRetellingAsync();
            if(graph.Understanding is {Complete:true})eventView.OpenUnderstanding();
            chunkStatus.ForeColor=graph.Complete?Color.FromArgb(35,105,65):Color.DarkOrange;
            chunkStatus.Text=$"{(graph.Complete?"События определены":"Частичный результат сохранён")}: {graph.Events.Length} событий, {graph.Links.Length} связей. Цитаты — выбор вершины или ребра. Замечаний: {graph.Warnings.Length}.";
            if(graph.Understanding is {Complete:true} map)chunkStatus.Text+=$" Общая картина готова. Существенных вопросов: {map.Questions.Length}; неоднозначных: {map.Checks.Count(c=>c.Status=="uncertain")}.";
        }catch(OperationCanceledException){chunkStatus.Text="Анализ событий остановлен или истекло время ответа. Готовые результаты сохранены.";}
        catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException){AppLog.Write("events.failed",error:ex);chunkStatus.ForeColor=Color.Firebrick;chunkStatus.Text="События: "+AppLog.Redact(ex.Message)+" Готовые результаты сохранены.";}
        finally{chunkCancellation.Dispose();chunkCancellation=null;eventRunning=false;SetChunkBusy(false);StopProcessingStatus();if(closeAfterChunk)Close();}
    }
}
