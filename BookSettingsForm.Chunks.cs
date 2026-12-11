// Восстанавливает сохранённую разбивку и связывает выбор части с просмотром её текста. Выполнение
// разбивки и обновление таблицы разделены, чтобы форма оставалась доступной.

using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TextBox chunkSize = new() { Text = "5000", Width = 80 };
    private readonly TextBox leftWindow = new() { Text = "500", Width = 70 };
    private readonly TextBox rightWindow = new() { Text = "500", Width = 70 };
    private readonly TextBox cosineThreshold = new() { Text = "0,5", Width = 65 };
    private readonly CheckBox releaseMemory = new() { Text = "Восстанавливать LLM после эмбеддингов", AutoSize = true };
    private readonly Button cancelChunks = new() { Text = "Остановить", Width = 100, Height = 30, Enabled = false };
    private readonly Button openResults = new() { Text = "Результаты", Width = 126, Height = 30, Enabled = false };
    private readonly TextBox chunkStatus = new() { Text = "Путь 1: разбиение ещё не запускалось.",
        ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
        BackColor = Color.FromArgb(246, 245, 241) };
    private readonly DataGridView chunkGrid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = Color.White, BorderStyle = BorderStyle.FixedSingle
    };
    private readonly RichTextBox chunkPreview = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Vertical,
        BackColor = Color.FromArgb(255, 253, 247), Font = new Font("Georgia", 12), WordWrap = true,
        BorderStyle = BorderStyle.None, DetectUrls = false
    };
    private CancellationTokenSource? chunkCancellation;
    private bool chunkRunning, closeAfterChunk;
    private string? resultsFolder;
    private const string ChunkIdle = "Путь 1: разбиение ещё не запускалось.";

    private void InitializeChunkControls()
    {
        ClientSize = new Size(1564, 748);
        MinimumSize = new Size(820, 730);
        var group = new GroupBox
        {
            Text = "Путь 1 — разбиение текста", Location = new Point(16, 350), Size = new Size(1532, 112),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        var sizes = new FlowLayoutPanel { Location = new Point(10, 24), Size = new Size(1508, 32),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, WrapContents = false };
        void AddSize(string label, TextBox box)
        {
            sizes.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 6, 5, 0) });
            box.Margin = new Padding(0, 3, 14, 0); sizes.Controls.Add(box);
        }
        AddSize("Чанк, символов", chunkSize);
        AddSize("Окно слева", leftWindow);
        AddSize("Окно справа", rightWindow);
        AddSize("Порог cos", cosineThreshold);
        var actions = new FlowLayoutPanel { Location = new Point(10, 66), Size = new Size(1508, 36),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, WrapContents = false };
        releaseMemory.Margin = new Padding(0, 8, 14, 0);
        actions.Controls.AddRange([releaseMemory, cancelChunks, openResults]);
        group.Controls.AddRange([sizes, actions]);
        chunkStatus.SetBounds(16, 540, 1428, 40);
        chunkStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        var viewLog = new Button { Text = "Лог", Location = new Point(1458, 540), Size = new Size(90, 30),
            Anchor = AnchorStyles.Top | AnchorStyles.Right };
        viewLog.Click += (_, _) =>
        {
            AppLog.Write("log.open");
            var start = new ProcessStartInfo("notepad.exe") { UseShellExecute = true };
            start.ArgumentList.Add(AppLog.FilePath);
            Process.Start(start);
        };
        var split = new SplitContainer { Location = new Point(16, 586), Size = new Size(1532, 146),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            SplitterDistance = 620, Panel1MinSize = 300, Panel2MinSize = 300 };
        chunkGrid.Columns.Add("number", "№");
        chunkGrid.Columns.Add("characters", "Символов");
        chunkGrid.Columns.Add("boundary", "Граница");
        chunkGrid.Columns.Add("cosine", "cos");
        chunkGrid.Columns.Add("moved", "Перенос");
        chunkGrid.Columns[0].FillWeight = 35;
        chunkGrid.Columns[1].FillWeight = 65;
        chunkGrid.Columns[2].FillWeight = 180;
        chunkGrid.Columns[3].FillWeight = 55;
        chunkGrid.Columns[4].FillWeight = 55;
        split.Panel2.Controls.Add(chunkPreview);
        InitializeTextIndexViews(split);
        InitializeKinshipControls();
        InitializeEvents();
        InitializeGraphNavigation(split);
        InitializeRetelling();
        actions.AutoScroll = true;
        split.Panel2.Padding = new Padding(18, 12, 12, 12);
        split.Panel2.BackColor = chunkPreview.BackColor;
        Controls.AddRange([group, chunkStatus, viewLog, split]);
        split.Height -= 26;
        InitializeProcessingStatus();
        InitializeWorkflow(split);
        cancelChunks.Click += (_, _) => { pipelineStopRequested=true; chunkCancellation?.Cancel(); cancelChunks.Enabled = false; chunkStatus.Text = "Останавливаю; готовые результаты сохранены…"; };
        openResults.Click += (_, _) =>
        {
            var folder = indexTabs.SelectedTab == retellingTab && retellingFolder != null ? Path.Combine(retellingFolder, RetellingMode) : indexTabs.SelectedTab == eventsTab && eventFolder != null ? eventFolder : indexTabs.SelectedTab == kinshipTab && kinshipFolder != null ? kinshipFolder : resultsFolder;
            if (folder != null && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        };
        chunkGrid.SelectionChanged += (_, _) =>
        {
            if (indexTabs.SelectedTab == chunksTab)
                ShowChunk(chunkGrid.SelectedRows.Count > 0 ? chunkGrid.SelectedRows[0].Tag as TextChunk : null);
        };
        FormClosing += (_, e) =>
        {
            if (!chunkRunning && !kinshipRunning && !eventRunning && !retellingRunning) return;
            e.Cancel = true; closeAfterChunk = true; chunkCancellation?.Cancel();
            chunkStatus.Text = "Завершаю операцию и восстанавливаю LLM перед закрытием…";
        };
        // Increase the original client height by 50%, then fit and center on the current display.
        ClientSize = new Size(1564, 1122);
        StartPosition = FormStartPosition.Manual;
        Load += (_, _) =>
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        };
    }

    private void ShowChunk(TextChunk? chunk)
    {
        if (chunk == null || LoadedBook == null) { chunkPreview.Clear(); readingLocation.Text = ""; return; }
        var link = TextIndex.Link(TextIndex.For(LoadedBook), chunk);
        readingLocation.Text = $"Чанк №{chunk.Number} · Абзацы №{NumberRange(link.ParagraphNumbers)} · Предложения №{NumberRange(link.SentenceNumbers)}";
        ShowTextRange(chunk.Start, chunk.End);
    }

    private ChunkSettings ReadChunkSettings()
    {
        if (!int.TryParse(chunkSize.Text.Trim(), out int target) || !int.TryParse(leftWindow.Text.Trim(), out int left) ||
            !int.TryParse(rightWindow.Text.Trim(), out int right))
            throw new InvalidDataException("Введите целые положительные числа для размера чанка и обоих окон.");
        if (!double.TryParse(cosineThreshold.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
            throw new InvalidDataException("Введите числовой порог cos, например 0,5.");
        var settings = new ChunkSettings(target, left, right, threshold); settings.Validate(); return settings;
    }

    private void AddChunkRow(TextChunk chunk)
    {
        int index = chunkGrid.Rows.Add(chunk.Number, chunk.Characters, chunk.BoundaryKind, chunk.Cosine?.ToString("F3") ?? "—", chunk.Moved ? "да" : "нет");
        chunkGrid.Rows[index].Tag = chunk;
        LinkChunkInView(chunk);
        if (index == 0) { chunkGrid.Rows[0].Selected = true; ShowChunk(chunk); }
    }

    private async Task RestoreChunkView(BookDocument book, string bookFolder)
    {
        ResetKinshipView();
        chunkGrid.Rows.Clear(); chunkPreview.Clear(); resultsFolder = null; openResults.Enabled = false;
        chunkStatus.ForeColor = Color.FromArgb(75, 95, 120); chunkStatus.Text = ChunkIdle;
        var latest = Path.Combine(bookFolder, "latest-chunks.json");
        try
        {
            if(!await RestoreTextIndexViews(book,bookFolder))return;
            var restored=await Task.Run(()=>{
            if(!File.Exists(latest))return (folder:(string?)null,chunks:(IReadOnlyList<TextChunk>)Array.Empty<TextChunk>(),legacy:false);
            using var json = JsonDocument.Parse(ResultStore.ReadText(latest));
            var folder = json.RootElement.GetProperty("Folder").GetString();
            if (folder == null || !Path.GetFullPath(folder).StartsWith(Path.GetFullPath(bookFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Неверный путь сохранённых чанков.");
            var chunks = Chunking.LoadChunks(folder, book);
            string manifestPath=Path.Combine(folder,"manifest.json");
            bool legacy=File.Exists(manifestPath)&&ResultStore.Read<ChunkManifest>(manifestPath).Version!=Chunking.Version;
            return (folder,chunks:(IReadOnlyList<TextChunk>)chunks,legacy);
            },lifetime.Token);
            if(IsDisposed||Disposing||!ReferenceEquals(book,LoadedBook))return;
            var (folder,chunks,legacy)=restored;
            if(folder==null)return;
            foreach (var chunk in chunks) AddChunkRow(chunk);
            resultsFolder = folder; openResults.Enabled = true;
            await RestoreKinshipView(book);
            if(IsDisposed||Disposing||!ReferenceEquals(book,LoadedBook))return;
            chunkStatus.Text = $"Восстановлено {chunks.Count} сохранённых чанков. «Запустить» продолжит расчёт для выбранных настроек.";
            if (legacy)
                chunkStatus.Text = $"Восстановлено {chunks.Count} прежних чанков. «Запустить» создаст новую версию с блоками диалога; прежние чанки и анализ сохранятся.";
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        { if(IsDisposed||Disposing||!ReferenceEquals(book,LoadedBook))return;chunkStatus.ForeColor = Color.Firebrick; chunkStatus.Text = "Не удалось восстановить чанки: " + ex.Message; }
    }

    private async Task BuildChunksAsync()
    {
        if (chunkRunning || kinshipRunning || eventRunning || retellingRunning || refreshing) return;
        ChunkSettings settings;
        try
        {
            settings = ReadChunkSettings();
            if (LoadedBook == null) throw new InvalidDataException("Сначала выберите книгу.");
            if (string.IsNullOrWhiteSpace(EmbeddingModel)) throw new InvalidDataException("Обновите модели и выберите модель эмбеддингов LM Studio.");
            if (!stageProfile.Enabled && string.IsNullOrWhiteSpace(LlmModel)) throw new InvalidDataException("Выберите LLM для определения смысловых границ диалога.");
        }
        catch (InvalidDataException ex) { chunkStatus.ForeColor = Color.Firebrick; chunkStatus.Text = ex.Message; return; }
        var book = LoadedBook;
        ResetKinshipView();
        var embedding = EmbeddingModel;
        var selectedLlm = stageProfile.Enabled ? "" : LlmProvider == "LM Studio" ? LlmModel : "";
        var allowRelease = releaseMemory.Checked;
        var root = ResultStore.DefaultRoot;
        AppLog.Write("chunking.start", new { Book = ResultStore.BookId(book), book.Title, Characters = book.Text.Length, settings, embedding, selectedLlm, allowRelease });
        SaveSettings();
        chunkRunning = true;
        StartProcessingStatus("Подготовка разбиения",WorkflowPhase.Preparation);
        SetChunkBusy(true);
        chunkCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        chunkGrid.Rows.Clear(); chunkPreview.Clear();
        chunkStatus.ForeColor = Color.FromArgb(75, 95, 120);
        var progress = new Progress<string>(message => { if (!IsDisposed && chunkRunning) chunkStatus.Text = message; });
        try
        {
            if(!await RestoreTextIndexViews(book,LogicalBlocks.BookFolder(root,book)))return;
            Directory.CreateDirectory(root);
            // Protect the shared LM Studio recovery journal from another BookAbout process.
            using var guard = new FileStream(Path.Combine(root, "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            ChunkResult result;
            await using (var session = new EmbeddingSession(client, root, embedding, selectedLlm, allowRelease, progress))
            {
                await session.RecoverAsync();
                // Dialogue inference and embeddings are sequential GPU workloads.
                // Release the router's owned language model before loading/resizing embeddings.
                await using (var operation = CreateOperationModel(client))
                {
                    string source = OperationProvider("preparation"), model = OperationModel("preparation");
                    var blocks = PublishOnUi<LogicalBlockIndex>(ShowLogicalBlocks,latestOnly:true);
                    var logical = await Task.Run(() => LogicalBlocks.Resolve(book, root, source, model, operation.Model, progress, blocks, chunkCancellation.Token, measuredProgress),chunkCancellation.Token);
                    ShowLogicalBlocks(logical);
                }
                resultsFolder = Chunking.Folder(root, book, settings, embedding);
                Directory.CreateDirectory(resultsFolder); openResults.Enabled = true;
                var publish = PublishOnUi<TextChunk>(AddChunkRow);
                result = await Task.Run(() => Chunking.Run(book, settings, embedding, root, session, progress, publish, chunkCancellation.Token, measuredProgress),chunkCancellation.Token);
            }
            chunkStatus.ForeColor = Color.FromArgb(35, 105, 65);
            chunkStatus.Text = $"Готово: {result.Chunks.Length} чанков. Весь текст сохранён без пропусков и повторений. Результаты — в папке data.";
            int provisionalBlocks = logicalIndex?.Blocks.Count(b => b.Status == "provisional") ?? 0;
            if (provisionalBlocks > 0) chunkStatus.Text += $" Предварительных блоков диалога: {provisionalBlocks}; основания — на вкладке «Блоки».";
            AppLog.Write("chunking.complete", new { result.Folder, Count = result.Chunks.Length });
            await RestoreKinshipView(book);
        }
        catch (OperationCanceledException)
        {
            bool pending = File.Exists(Path.Combine(root, "lmstudio-memory.json"));
            AppLog.Write("chunking.cancelled-or-timeout", new { Cancelled = chunkCancellation.IsCancellationRequested, RecoveryPending = pending });
            chunkStatus.ForeColor = pending ? Color.Firebrick : Color.FromArgb(75, 95, 120);
            chunkStatus.Text = (chunkCancellation.IsCancellationRequested ? "Остановлено." : "LM Studio не ответил за отведённое время.") +
                " Готовые чанки и эмбеддинги сохранены." + (pending ? " Восстановление LLM не завершено; журнал сохранён для следующего запуска." : " Следующий запуск продолжит работу.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException or JsonException or InvalidOperationException)
        {
            chunkStatus.ForeColor = Color.Firebrick;
            AppLog.Write("chunking.failed", new { resultsFolder }, ex);
            chunkStatus.Text = "Ошибка: " + ex.Message + " Готовые результаты сохранены.";
            if (resultsFolder != null)
            {
                try { ResultStore.Write(Path.Combine(resultsFolder, "last-error.json"), new { Time = DateTimeOffset.Now, Message = AppLog.Redact(ex.ToString()), Log = AppLog.FilePath }); }
                catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
                { AppLog.Write("chunking.error-report.failed", error: saveError); }
            }
        }
        finally
        {
            chunkCancellation.Dispose(); chunkCancellation = null; chunkRunning = false;
            SetChunkBusy(false);
            StopProcessingStatus();
            if (closeAfterChunk) Close();
        }
    }

    private void SetChunkBusy(bool busy)
    {
        busy |= pipelineRunning;
        processingPower.SetBusy(busy);
        fictionMode.Enabled = !busy;
        createRetelling.Enabled = retellingMethod.Enabled = retellingMode.Enabled = browse.Enabled = refreshModels.Enabled = provider.Enabled = llmModel.Enabled = embeddingModel.Enabled =
            chunkSize.Enabled = leftWindow.Enabled = rightWindow.Enabled = cosineThreshold.Enabled = releaseMemory.Enabled = !busy;
        analysisModeGroup.Enabled = !busy || nonfictionWorkRunning;
        nonfictionStopShow.Enabled = (!busy && LoadedBook != null) || (nonfictionWorkRunning && !nonfictionShowAfterStop);
        stageModelsPage.Enabled = !busy;
        provider.Enabled=llmModel.Enabled=!busy&&!stageProfile.Enabled;
        cancelChunks.Enabled = busy;ShowLibraryDetails();
        createRetelling.Enabled=!busy&&LoadedBook!=null&&!bookLoading;
        SetQuickAboutControls(busy);
    }
}
