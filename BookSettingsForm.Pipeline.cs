// Координирует длительный запуск через рабочую форму. Между операциями обновляет этап, оценку времени
// и доступность команд.

using System.Diagnostics;

namespace BookForm;

public partial class BookSettingsForm
{
    bool pipelineRunning,pipelineStopRequested;
    readonly HashSet<string> pipelinePending=[];
    string? pipelineStage;
    string pipelineProfile="";
    ProcessingTiming[] timingHistory=[];
    readonly Stopwatch pipelineStageClock=new();
    internal Task PipelineExecution {get;private set;}=Task.CompletedTask;
    internal bool PipelineSucceeded {get;private set;}
    internal int PipelineRunNumber {get;private set;}
    internal void StartBookPipeline()=>PipelineExecution=RunBookPipeline();
    private bool CanStartBookPipeline => !ThesisWorkspaceBusy && !pipelineRunning && !bookLoading &&
        !chunkRunning && !kinshipRunning && !eventRunning && !retellingRunning && !refreshing;
    internal async Task RunBookPipeline()
    {
        if(!CanStartBookPipeline||LoadedBook is not { } book)return;
        await ViewRestoration;
        if(IsDisposed||!CanStartBookPipeline||!ReferenceEquals(book,LoadedBook))return;
        if(RetellingMode==QuickAbout.Mode){await CreateQuickAbout();return;}
        if(RetellingMode==Nonfiction.Mode){await CreateNonfiction();return;}
        bool luna = UseWorkProfiles && SceneRetelling.Supports(RetellingMode) ? WorkSelection(FictionWorkRoute).UsesLuna(FictionWorkRoute)
            : stageProfile.Enabled ? stageProfile.Stages.Values.Any(choice => choice.Provider == "GPT API" && choice.Model == StageModels.Luna)
            : LlmProvider == "GPT API" && LlmModel == StageModels.Luna;
        using var lunaSpend = TrackLunaSpend(book, luna);
        int costView = bookLunaView;
        string bookFolder = Path.Combine(ResultStore.DefaultRoot, "books", TextIndex.For(book).BookId);
        using var fictionSpend = new BookLunaAccounting(bookFolder, new Progress<BookLunaSpend>(value =>
        {
            if (!IsDisposed && !Disposing && costView == bookLunaView && ReferenceEquals(book, LoadedBook))
            {
                desktopFictionTotal=value.Book;
                fictionCost.Text = FormatSpend("Пересказ", value);
            }
        }), showImmediately: true, fiction: true);
        pipelineRunning=true;pipelineStopRequested=false;PipelineSucceeded=false;
        PipelineRunNumber++;
        string mode = RetellingMode;
        pipelineProfile = stageProfile.Enabled ? SignificanceSession.Hash(stageProfile) : OperationProvider("retelling") + "/" + OperationModel("retelling");
        timingHistory = ProcessingHistory.Load();
        pipelinePending.Clear();
        var stages = new BookProcessing.Stage[]
        {
            new("preparation", () => resultsFolder != null && chunkGrid.Rows.Cast<DataGridViewRow>()
                .Select(row => row.Tag).OfType<TextChunk>().Any(chunk => chunk.End == book.Text.Length),
                () => resultsFolder != null && chunkGrid.Rows.Count > 0, BuildChunksAsync),
            new("characters", () => kinshipGraph is { Complete: true, ImportanceFinal: true },
                () => kinshipGraph?.CompletedUnits > 0, FindKinshipAsync),
            new("events", () => eventGraph is { Complete: true, Understanding.Complete: true },
                () => eventGraph?.Completed > 0, FindEvents),
            new("retelling", () => RetellingReady(retellingResult),
                () => retellingFolder != null && Directory.Exists(retellingFolder) &&
                    Directory.EnumerateFiles(retellingFolder, "*.json", SearchOption.AllDirectories).Any(), CreateRetelling)
        };
        foreach (var stage in stages.Where(stage => !stage.Ready())) pipelinePending.Add(stage.Id);
        SetChunkBusy(true);
        PaintFictionModels();
        try
        {
            if (SceneRetelling.Supports(mode)) { PipelineSucceeded=await CreateSceneRetelling(book,mode); return; }
            PipelineSucceeded = await BookProcessing.Run(book, mode, pipelineProfile, stages,
                () => pipelineStopRequested || lifetime.IsCancellationRequested || IsDisposed,
                () => chunkStatus.Text, stage => { pipelineStage = stage; pipelineStageClock.Restart(); },
                stage => { pipelineStageClock.Stop(); pipelinePending.Remove(stage); });
        }catch(Exception e)when(e is IOException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException or InvalidDataException or System.Net.Http.HttpRequestException){MelloMeter.NoteFailure(e);AppLog.Write("pipeline.failed",error:e);chunkStatus.Text="Обработка остановлена: "+AppLog.Redact(e.Message);chunkStatus.ForeColor=Color.Firebrick;}
        finally{pipelineRunning=false;pipelineStage=null;pipelinePending.Clear();SetChunkBusy(false);if(!IsDisposed){PaintFictionModels();RestoreWorkflow();processingLabel.Text=StatusLine(chunkStatus.Text);}}
    }
    string PipelineTimeHint(double? currentStepRemaining=null)
    {
        if(!pipelineRunning||LoadedBook==null||pipelineStage==null)return "";
        var forecasts=pipelinePending.Select(s=>(Stage:s,Value:ProcessingHistory.Estimate(timingHistory,pipelineProfile,RetellingMode,s,LoadedBook.Text.Length))).ToArray();
        var stage=forecasts.FirstOrDefault(f=>f.Stage==pipelineStage).Value;
        double? stageRemaining=ProcessingHistory.Remaining(stage,pipelineStageClock.Elapsed.TotalSeconds,currentStepRemaining);
        string current=stage==null?"Этап: накапливаем статистику":stageRemaining is {} estimate?$"Этап ≈ {DurationText(estimate)}":"Этап идёт дольше среднего";
        if(forecasts.Any(f=>f.Value==null))return current+" · Вся книга: недостаточно истории";
        // A slow current stage must not consume the forecast of stages not started yet.
        double remaining=forecasts.Where(f=>f.Stage!=pipelineStage).Sum(f=>f.Value!.Seconds)+(stageRemaining??0);
        if(stageRemaining==null)
            return current+(forecasts.Length>1?$" · Следующие этапы ≈ {DurationText(remaining)} (предварительно)":" · Завершение текущего этапа пока без точного прогноза");
        return current+$" · До готовой книги ≈ {DurationText(remaining)} (предварительно; книг: {forecasts.Min(f=>f.Value!.Samples)})";
    }
}
