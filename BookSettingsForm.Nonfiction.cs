// Открывает сохранённый этап научпопа рядом с оригиналом и показывает причину приостановки.
// Продолжение после исчерпания бюджета учитывает уже потраченную сумму.

namespace BookForm;

public partial class BookSettingsForm
{
    private sealed record WorkStageOption(NonfictionWorkStage Stage)
    {
        public override string ToString() => NonfictionWork.Label(Stage);
    }

    readonly ComboBox nonfictionWorkStages = new()
        { DropDownStyle = ComboBoxStyle.DropDownList, Width = 215, AccessibleName = "Этап создания тезисов" };
    readonly Button nonfictionStopShow = new()
        { Text = "Stop&Show", UseMnemonic = false, AutoSize = true, AccessibleName = "Stop&Show" };
    bool nonfictionWorkRunning, nonfictionShowAfterStop;
    readonly Button nonfictionArchive = new() { Text = "Сохранённые этапы", AutoSize = true };
    bool nonfictionSelectingStage;
    NonfictionWorkStage activeNonfictionStage;
    NonfictionRunStatus? nonfictionRunStatus;
    readonly Button nonfictionDeferred = new() { Text = "Незавершённые", Width = 175, Height = 28, Visible = false };
    readonly Button nonfictionContinue = new()
        { Text = "Продолжить", AutoSize = true, Visible = false, Enabled = false };

    // При бюджетной остановке новый лимит должен покрывать продолжение. При отказе сервиса по балансу
    // пользователь устраняет причину отдельно от изменения лимита книги.
    void UpdateNonfictionResume()
    {
        bool paused = RetellingMode == Nonfiction.Mode && HybridNonfiction &&
            nonfictionRunStatus?.StopCode is "budget" or "saved-partial" or NonfictionGraphModels.OpenAiBalanceStop;
        nonfictionContinue.Visible = paused;
        nonfictionContinue.Enabled = paused && !nonfictionWorkRunning &&
            nonfictionLimit.Value >= nonfictionRunStatus!.MinimumLimitUsd &&
            (nonfictionRunStatus.StopCode != "budget" || nonfictionLimit.Value > nonfictionRunStatus.LimitUsd);
        analysisTips.SetToolTip(nonfictionContinue, nonfictionRunStatus?.StopCode switch
        {
            NonfictionGraphModels.OpenAiBalanceStop => "Пополните баланс OpenAI API и продолжите с сохранённого места.",
            "budget" => "Укажите больший лимит книги и продолжите с сохранённого места.",
            "saved-partial" => "Продолжите с сохранённого места.",
            _ => ""
        });
    }

    void ShowNonfictionStatus(NonfictionRunStatus? status)
    {
        nonfictionRunStatus = status;
        UpdateNonfictionResume();
        if (status == null || nonfictionWorkRunning) return;
        ShowNonfictionDetails(status.Summary);
        processingLabel.Text = StatusLine(status.CompactSummary);
        processingLabel.ToolTipText = status.CompactSummary;
    }

    void ShowNonfictionDetails(string? text)
    {
        chunkStatus.Text = text;
        chunkStatus.SelectionStart = 0;
        chunkStatus.ScrollToCaret();
    }
    NonfictionWorkStage SelectedNonfictionStage =>
        (nonfictionWorkStages.SelectedItem as WorkStageOption)?.Stage ?? NonfictionWorkStage.Parts;

    readonly ComboBox nonfictionEditor = new()
        { DropDownStyle = ComboBoxStyle.DropDownList, Width = 255, AccessibleName = "Обработка научпопа" };
    readonly NumericUpDown nonfictionLimit = new()
        { DecimalPlaces = 2, Increment = .01m, Minimum = 0, Maximum = 10000, Value = NonfictionGraphPipeline.DefaultLimit,
            Width = 68, AccessibleName = "Максимальный расход GPT API на книгу в долларах" };
    readonly Label nonfictionDollars = new() { Text = "Лимит API, $", AutoSize = true, Padding = new(0, 6, 0, 0) };
    static readonly ModelOption GraphHybrid = new(NonfictionGraphPipeline.Hybrid, "Литературные тезисы · Luna");
    static readonly ModelOption GraphOriginal = new(NonfictionGraphPipeline.Original, "Литературные тезисы · Gemma 4 26B");
    string NonfictionIdentity => (nonfictionEditor.SelectedItem as ModelOption)?.Id ?? NonfictionGraphPipeline.Hybrid;
    string NonfictionEditorId => NonfictionIdentity;
    bool HybridNonfiction => NonfictionIdentity == NonfictionGraphPipeline.Hybrid;

    void InitializeNonfictionOptions(FlowLayoutPanel bar)
    {
        nonfictionEditor.Items.AddRange([GraphHybrid, GraphOriginal]);
        nonfictionEditor.SelectedItem = GraphOriginal;
        nonfictionWorkStages.Items.AddRange(Enum.GetValues<NonfictionWorkStage>().Select(s => new WorkStageOption(s)).ToArray());
        nonfictionWorkStages.SelectedIndex = (int)NonfictionWorkStage.Parts;
        bar.Controls.AddRange([nonfictionEditor, nonfictionDollars, nonfictionLimit, nonfictionWorkStages, nonfictionStopShow, nonfictionContinue]);
        nonfictionContinue.Click += (_, _) =>
        {
            if (nonfictionContinue.Enabled) StartBookPipeline();
        };
        nonfictionStopShow.Click += async (_, _) =>
        {
            if (nonfictionWorkRunning)
            {
                nonfictionShowAfterStop = true;
                nonfictionStopShow.Enabled = false;
                chunkCancellation?.Cancel();
                return;
            }
            if (LoadedBook is { } book)
                await ShowNonfictionWork(book, NonfictionIdentity, SelectedNonfictionStage);
        };
        nonfictionWorkStages.SelectedIndexChanged += (_, _) =>
        {
            if (!nonfictionSelectingStage && !initializing && !retellingRunning && RetellingMode == Nonfiction.Mode && LoadedBook != null) RestoreRetelling();
        };
        analysisTips.SetToolTip(nonfictionStopShow, "Остановить текущий этап и открыть оригинал рядом с сохранённым материалом.");
        analysisTips.SetToolTip(nonfictionWorkStages, "Этап для просмотра сохранённого материала. «Запустить» выполняет все этапы автоматически.");
        void Toggle()
        {
            bool nonfictionMode = RetellingMode == Nonfiction.Mode;
            createRetelling.Text = nonfictionMode ? "Запустить всё" : "Запустить";
            nonfictionEditor.Visible = nonfictionWorkStages.Visible = nonfictionStopShow.Visible = nonfictionMode;
            nonfictionDollars.Visible = nonfictionLimit.Visible = nonfictionMode && HybridNonfiction;
            UpdateNonfictionResume();
        }
        Toggle();
        Shown += (_, _) => Toggle();
        retellingMode.SelectedIndexChanged += (_, _) => Toggle();
        nonfictionEditor.SelectedIndexChanged += (_, _) =>
        {
            Toggle();
            if (initializing || retellingRunning) return;
            if (persistSession) SaveSettings();
            if (RetellingMode == Nonfiction.Mode) RestoreRetelling();
        };
        nonfictionLimit.ValueChanged += (_, _) =>
        {
            if (!initializing && !retellingRunning && persistSession) SaveSettings();
            UpdateNonfictionResume();
        };
        analysisTips.SetToolTip(nonfictionLimit, "Общий лимит API на книгу. Перед платным запуском приложение покажет оценку оставшейся работы с тройным запасом и запросит решение.");
        analysisTips.SetToolTip(nonfictionEditor, "Luna пишет тезисы через GPT API. Gemma 4 26B пишет тезисы локально в LM Studio. Сомнения модели видны в тексте.");
    }

    void RestoreNonfictionEditor(string? id, decimal limit)
    {
        nonfictionEditor.SelectedItem = id == NonfictionGraphPipeline.Hybrid ? GraphHybrid : GraphOriginal;
        nonfictionLimit.Value = Math.Clamp(limit, nonfictionLimit.Minimum, nonfictionLimit.Maximum);
    }

    // Восстанавливает снимок и причину остановки. У ранних версий причина и суммы могли быть представлены
    // только в журнале расходов.
    async Task RestoreNonfiction()
    {
        if (LoadedBook == null) return;
        var book = LoadedBook;
        string identity = NonfictionIdentity;
        int read = retellingViewRead;
        var stage = SelectedNonfictionStage;
        retellingMethod.Enabled = false;
        string folder = Nonfiction.Folder(ResultStore.DefaultRoot, book, identity);
        nonfictionRunStatus = null;
        UpdateNonfictionResume();
        try
        {
            NonfictionRunStatus? restoredStatus = null;
            var result = await Task.Run(() =>
            {
                RetellingResult? saved;
                string working = NonfictionWork.Snapshot(Path.Combine(folder, Nonfiction.Mode), stage);
                string path = Path.Combine(folder, Nonfiction.Mode, "result.json");
                string offline = Path.Combine(Nonfiction.Folder(ResultStore.DefaultRoot, book, NonfictionGraphPipeline.Original),
                    Nonfiction.Mode, "result.json");
                saved = File.Exists(working) ? LibraryCatalog.ReadResult(working) :
                    File.Exists(path) ? LibraryCatalog.ReadResult(path) :
                    File.Exists(offline) ? LibraryCatalog.ReadResult(offline) : null;
                string statusPath = Path.Combine(folder, Nonfiction.Mode, "run-status.json");
                if (File.Exists(statusPath)) restoredStatus = ResultStore.Read<NonfictionRunStatus>(statusPath);
                else if (identity == NonfictionGraphPipeline.Hybrid && saved?.Nonfiction?.GraphRun is { } previous)
                {
                    // Older versions stored the ledger, but no structured stop reason.
                    var ledger = new NonfictionGraphModels(Path.Combine(folder, Nonfiction.Mode), previous.LimitUsd,
                        (_, _, _, _, _, _, _) => throw new InvalidOperationException("Read-only ledger inspection."));
                    ledger.Restore();
                    restoredStatus = ledger.Status(NonfictionWork.Label(stage)) with
                    {
                        StopCode = Nonfiction.Ready(saved) ? null : "saved-partial",
                        Reason = Nonfiction.Ready(saved) ? null : "Сохранённая обработка не завершена; причина остановки старой версией не записана."
                    };
                }
                return saved;
            }, lifetime.Token);
            if (IsDisposed || read != retellingViewRead || !ReferenceEquals(book, LoadedBook) ||
                RetellingMode != Nonfiction.Mode || identity != NonfictionIdentity || stage != SelectedNonfictionStage) return;
            retellingFolder = folder;
            if (result != null) ShowRetelling(result);
            else retellingSummary.Text = HybridNonfiction
                ? "Литературные тезисы Luna по оригиналу. Сомнения модели отмечаются в скобках."
                : "Литературные тезисы Gemma 4 26B по оригиналу. Сомнения модели отмечаются в скобках.";
            RestoreWorkflow();
            var status = restoredStatus ?? result?.Nonfiction?.GraphRun?.RunStatus;
            if (status != null && result?.Nonfiction is { } document)
                status = status with { Outcome = NonfictionRunStatus.Describe(document) };
            ShowNonfictionStatus(status);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException)
        {
            if (!IsDisposed) retellingSummary.Text = "Научпоп: " + AppLog.Redact(e.Message);
        }
    }

    // Открывает снимок указанной стадии вместе с исходным документом. Завершившаяся загрузка не должна
    // показать предыдущую книгу после смены выбора.
    async Task ShowNonfictionWork(BookDocument book, string identity, NonfictionWorkStage stage)
    {
        try
        {
            string folder = NonfictionWork.Workspace(ResultStore.DefaultRoot, book, identity);
            string snapshot = NonfictionWork.Snapshot(folder, stage);
            var (document, hasSnapshot) = await Task.Run(() =>
            {
                if (File.Exists(snapshot) && LibraryCatalog.ReadResult(snapshot).Nonfiction is { } saved)
                    return (saved, true);
                return (new NonfictionDocument(Nonfiction.PartsPolicy, ResultStore.BookId(book),
                    NonfictionSourceIndex.Fingerprint(book), [], [], [], [], [], [], [], [],
                    ["Для выбранного этапа пока нет сохранённого материала."], "") { SemanticParts = [] }, false);
            }, lifetime.Token);
            if (!IsDisposed && !Disposing && ReferenceEquals(book, LoadedBook))
                new NonfictionReaderForm(book, document, stage, hasSnapshot).Show(this);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            chunkStatus.Text = "Stop&Show · " + AppLog.Redact(e.Message);
        }
    }

    string NonfictionLocalReaderId()
    {
        if (stageProfile.Enabled)
        {
            var choice = stageProfile.For("nf-write");
            if (choice.Provider == "LM Studio" && !string.IsNullOrWhiteSpace(choice.Model))
            {
                if (!choice.Model.StartsWith('@')) return choice.Model;
                try { return StageModels.Resolve(choice.Model, modelLists.GetValueOrDefault("LM Studio") ?? []); }
                catch (InvalidDataException) { }
            }
        }
        return LlmProvider == "LM Studio" ? LlmModel : "";
    }

    // В рамках одного запуска отслеживает текущую стадию, бюджет и отмену. При остановке пользователю
    // остаётся доступен материал завершённых стадий.
    async Task CreateNonfiction()
    {
        if (LoadedBook == null || retellingRunning) return;
        var book = LoadedBook;
        string identity = NonfictionIdentity;
        decimal limit = nonfictionLimit.Value;
        var stage = NonfictionWorkStage.Review;
        activeNonfictionStage = NonfictionWorkStage.Index;
        string embedding = EmbeddingModel;
        string localId = NonfictionLocalReaderId();
        bool release = releaseMemory.Checked;
        ChunkSettings windows;
        try { windows = ReadChunkSettings(); }
        catch (InvalidDataException e) { chunkStatus.Text = e.Message; return; }
        var profile = stageProfile.Snapshot();
        bool cloudEnabled = HybridNonfiction && !string.IsNullOrWhiteSpace(apiKey.Text);
        bool writing = stage is NonfictionWorkStage.Draft or NonfictionWorkStage.Review;
        if (writing && HybridNonfiction && !cloudEnabled)
        {
            chunkStatus.Text = "Для Luna нужен ключ GPT API. Бюджет рассчитывается перед запуском. Локальный вариант — Gemma 4 26B.";
            return;
        }
        if (cloudEnabled)
        {
            // No client, local model or paid request exists until the user accepts the concrete quote.
            NonfictionBudgetQuote quote;
            string folder = NonfictionWork.Workspace(ResultStore.DefaultRoot, book, identity);
            try { quote = NonfictionBudgetQuote.Read(folder, book, includeLiterary: true); }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
            { chunkStatus.Text = "Не удалось оценить бюджет: " + AppLog.Redact(e.Message); return; }
            decimal proposed = Math.Max(limit, quote.RecommendedLimitUsd);
            if (proposed > nonfictionLimit.Maximum)
            { chunkStatus.Text = "Расчётный лимит превышает допустимый: " + NonfictionRunStatus.Money(proposed); return; }
            if (MessageBox.Show(this, quote.Description + "\r\n\r\nВыделить общий лимит " +
                NonfictionRunStatus.Money(proposed) + " и запустить оставшуюся обработку?",
                "Бюджет до запуска", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { chunkStatus.Text = "Запуск отменён пользователем. Платные запросы не выполнялись."; return; }
            limit = proposed;
            nonfictionLimit.Value = proposed;
            try
            {
                ResultStore.Write(Path.Combine(folder, "budget-approval.json"), new
                    { ApprovedAt = DateTimeOffset.UtcNow, BookId = ResultStore.BookId(book),
                        SourceHash = NonfictionSourceIndex.Fingerprint(book), LimitUsd = limit, Quote = quote });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { chunkStatus.Text = "Не удалось сохранить решение о бюджете: " + AppLog.Redact(e.Message); return; }
        }
        using var lunaSpend = TrackLunaSpend(book, cloudEnabled);
        using var client = cloudEnabled ? new Providers.CloudModelClient(http) { OpenAiKey = apiKey.Text } : null;
        retellingRunning = nonfictionWorkRunning = true;
        UpdateNonfictionResume();
        nonfictionShowAfterStop = false;
        PipelineSucceeded = false;
        nonfictionEditor.Enabled = nonfictionLimit.Enabled = nonfictionWorkStages.Enabled = false;
        SetChunkBusy(true);
        chunkCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        StartProcessingStatus("Научпоп · все этапы", WorkflowPhase.Preparation);
        indexTabs.SelectedTab = retellingTab;
        try
        {
            var progress = new Progress<string>(s =>
            {
                if (!IsDisposed) measuredProgress?.Report(new(s, 0, 0));
            });
            retellingFolder = Nonfiction.Folder(ResultStore.DefaultRoot, book, identity);
            var publish = PublishOnUi<RetellingResult>(ShowRetelling, true);
            IProgress<NonfictionWorkStage> stageUpdates = new Progress<NonfictionWorkStage>(current =>
            {
                if (!IsDisposed && nonfictionWorkRunning)
                {
                    activeNonfictionStage = current;
                    PaintWorkflow();
                }
            });
            var token = chunkCancellation.Token;
            string root = ResultStore.DefaultRoot;
            var result = await Task.Run(async () =>
            {
                Directory.CreateDirectory(root);
                using var guard = new FileStream(Path.Combine(root, "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                string writerId = identity == NonfictionGraphPipeline.Original && writing
                    ? await NonfictionLocalModel.ResolveWriter(token) : "";
                await using var local = localId.Length == 0 ? null : new NonfictionLocalModel(localId);
                await using var writer = !writing || writerId.Length == 0 ? null : new NonfictionLocalModel(writerId);
                var preparation = new NonfictionGraphPipeline.Preparation(embedding, windows, Score, local, local?.Identity ?? "")
                {
                    Literary = true, Writer = writer, RepairResponses = cloudEnabled, FinalLiterary = true,
                    WriterIdentity = identity == NonfictionGraphPipeline.Hybrid ? StageModels.Luna : NonfictionLocalModel.EditorIdentity(writerId)
                };
                return await NonfictionGraphPipeline.RunAll(root, book, identity, limit, client == null ? null : Generate,
                    token, preparation, publish, measuredProgress, stageUpdates.Report);

                async Task<Dictionary<int, double>> Score(NonfictionParts.Section[] sections, CancellationToken ct)
                {
                    if (embedding.Length == 0) return [];
                    using var embeddingClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                    await using var session = new EmbeddingSession(embeddingClient, root, embedding, localId, release, progress);
                    if (File.Exists(Path.Combine(root, "lmstudio-memory.json"))) await session.RecoverAsync();
                    return await NonfictionParts.Scores(root, book, embedding, windows, sections, session, ct);
                }
            }, token);
            ShowRetelling(result);
            PipelineSucceeded = Nonfiction.Ready(result);
            nonfictionRunStatus = result.Nonfiction?.GraphRun?.RunStatus;
            processingCompletionSummary = NonfictionUnchecked.IsResult(result) ? NonfictionUnchecked.Status(result) : PipelineSucceeded
                ? "Смысловые части проверены. В тезисах доступны ссылки на оригинал. " + nonfictionRunStatus?.BudgetText
                : nonfictionRunStatus?.StopCode != null ? nonfictionRunStatus.Summary
                : nonfictionRunStatus != null ? nonfictionRunStatus.Summary
                : "Обработка не завершена: " + NonfictionWork.Label(activeNonfictionStage) + ". " +
                    (result.Nonfiction?.Limitations.FirstOrDefault() ?? "Проверьте замечания, доступность модели и остаток лимита API.") +
                    " Сохранённый материал доступен через Stop&Show. " + nonfictionRunStatus?.BudgetText;
            ShowNonfictionDetails(processingCompletionSummary);
        }
        catch (OperationCanceledException) when (chunkCancellation.IsCancellationRequested)
        {
            processingCompletionSummary = "Обработка остановлена. Уже записанные главы и ответы сохранены.";
        }
        catch (Exception e)
        {
            chunkStatus.Text = "Научпоп: " + AppLog.Redact(e.Message);
            chunkStatus.ForeColor = Color.Firebrick;
            processingCompletionSummary = chunkStatus.Text;
            try
            {
                string folder = NonfictionWork.Workspace(ResultStore.DefaultRoot, book, identity);
                var ledger = new NonfictionGraphModels(folder, limit,
                    (_, _, _, _, _, _, _) => throw new InvalidOperationException("Status inspection cannot send requests."));
                ledger.Restore(reconcile: false);
                nonfictionRunStatus = ledger.Status(NonfictionWork.Label(activeNonfictionStage)) with
                    { StopCode = "failed", Reason = AppLog.Redact(e.Message) };
                ResultStore.Write(Path.Combine(folder, "run-status.json"), nonfictionRunStatus);
                processingCompletionSummary = nonfictionRunStatus.Summary;
            }
            catch (Exception statusError) when (statusError is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { AppLog.Write("nonfiction.status.save.failed", error: statusError); }
            AppLog.Write("nonfiction.graph.failed", new { Book = book.Title, Folder = retellingFolder }, e);
        }
        finally
        {
            chunkCancellation.Dispose();
            chunkCancellation = null;
            retellingRunning = nonfictionWorkRunning = false;
            UpdateNonfictionResume();
            nonfictionEditor.Enabled = nonfictionLimit.Enabled = nonfictionWorkStages.Enabled = true;
            SetChunkBusy(false);
            StopProcessingStatus();
            retellingMethod.Enabled = RetellingMode is not (QuickAbout.Mode or Nonfiction.Mode);
            RestoreWorkflow();
            bool show = nonfictionShowAfterStop;
            nonfictionShowAfterStop = false;
            if (closeAfterChunk) Close();
            else if (show) await ShowNonfictionWork(book, identity, activeNonfictionStage);
            else
            {
                // Keep the result and stop reason of this run; do not launch a second restore here.
                nonfictionSelectingStage = true;
                try { nonfictionWorkStages.SelectedIndex = (int)activeNonfictionStage; }
                finally { nonfictionSelectingStage = false; }
                ShowNonfictionDetails(processingCompletionSummary);
            }
        }

        async Task<string> Generate(string model, string system, string input, int maxOutput, int sendAttempts, string traceFolder, CancellationToken token)
        {
            var info = new Providers.ModelInfo("openai/" + model, model, model, null, Provider: "openai");
            var reply = await client!.Complete(info, system, input, maxOutput, "nonfiction-graph", traceFolder,
                null, token, reasoning: model == StageModels.Terra, canStart: null, allowPartialOutput: false, sendAttempts: sendAttempts);
            return ModelJsonResponse.Unwrap(reply.Text);
        }
    }
}

