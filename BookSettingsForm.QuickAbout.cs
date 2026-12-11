// Управляет моделью, запуском и восстановлением короткого обзора. Полученный текст и сведения о работе
// модели относятся к выбранной книге.

using System.Net.Http;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TabPage quickAboutPage = new("О чём книга");
    private readonly Button quickAboutStart = new() { Text = "Получить обзор", AutoSize = true, Enabled = false };
    private readonly Button quickAboutStop = new() { Text = "Остановить", AutoSize = true, Enabled = false };
    private readonly Button quickAboutCopy = new() { Text = "Скопировать", AutoSize = true, Enabled = false };
    private readonly Button quickAboutKey = new() { Text = "Ключ GPT API", AutoSize = true, Visible = false };
    private readonly Button quickAboutRefresh = new() { Text = "Обновить модели", AutoSize = true };
    private readonly ComboBox quickAboutProvider = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, DropDownWidth = 430, AccessibleName = "Модель быстрого обзора"
    };
    private readonly ProgressBar quickAboutProgress = new() { Width = 250, Height = 19, Visible = false, AccessibleName = "Ход локальной генерации" };
    private readonly Label quickAboutMeter = new() { AutoSize = true, Margin = new Padding(4, 5, 0, 0) };
    private readonly Label quickAboutStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly RichTextBox quickAboutText = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false,
        Font = new Font("Georgia", 12), BackColor = Color.FromArgb(255, 253, 247), AccessibleName = "Быстрый обзор книги"
    };
    private CancellationTokenSource? quickAboutRun;
    private int quickAboutRead;
    private bool updatingQuickAboutModels, readingQuickAboutModels;
    private string? savedQuickAboutWriter;

    private sealed record QuickAboutModel(string Writer, string Label, bool Cloud = false)
    {
        public string Identity => Cloud ? QuickAbout.CloudIdentity : QuickAbout.LocalModelIdentity(Writer);
        public override string ToString() => Label;
    }
    private static readonly QuickAboutModel QuickLuna = new("openai/" + StageModels.Luna, "GPT API · Luna", true);
    private static readonly QuickAboutModel[] QuickLocalPresets =
    [
        new(QuickAbout.DefaultLocalModel, "LM Studio · Gemma 4 12B"),
        new("gemma-4-26b-a4b-it-qat", "LM Studio · Gemma 4 26B"),
        new("gemma-4-e4b-it-qat", "LM Studio · Gemma 4 E4B")
    ];
    private QuickAboutModel QuickAboutSelection => (quickAboutProvider.SelectedItem as QuickAboutModel) ?? QuickLocalPresets[0];

    private void InitializeQuickAbout()
    {
        mainTabs.TabPages.Insert(1, quickAboutPage);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
        layout.RowStyles.Add(new(SizeType.Absolute, 43));
        layout.RowStyles.Add(new(SizeType.Absolute, 32));
        layout.RowStyles.Add(new(SizeType.Absolute, 28));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        var startupModels = QuickLocalPresets.AsEnumerable();
        if (savedQuickAboutWriter is { Length: > 0 } writer && writer != QuickLuna.Writer && QuickLocalPresets.All(model => model.Writer != writer))
            startupModels = startupModels.Append(new(writer, "LM Studio · " + writer));
        SetQuickAboutModels(startupModels, savedQuickAboutWriter ?? QuickAbout.DefaultLocalModel);
        actions.Controls.AddRange([quickAboutStart, quickAboutStop, quickAboutProvider, quickAboutRefresh, quickAboutKey, quickAboutCopy]);
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(quickAboutStatus, 0, 1);
        var telemetry = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        telemetry.Controls.AddRange([quickAboutProgress, quickAboutMeter]);
        layout.Controls.Add(telemetry, 0, 2);
        layout.Controls.Add(quickAboutText, 0, 3);
        quickAboutPage.Controls.Add(layout);

        quickAboutStart.Click += async (_, _) => await CreateQuickAbout();
        quickAboutStop.Click += (_, _) => quickAboutRun?.Cancel();
        quickAboutCopy.Click += (_, _) => { if (quickAboutText.TextLength > 0) Clipboard.SetText(quickAboutText.Text); };
        quickAboutKey.Click += (_, _) => ConfigureThesisKey("GPT API", quickAboutStatus);
        quickAboutRefresh.Click += async (_, _) => await RefreshQuickAboutModels();
        quickAboutProvider.SelectedIndexChanged += async (_, _) =>
        {
            if (!updatingQuickAboutModels) await RestoreQuickAboutPage();
        };
        mainTabs.SelectedIndexChanged += async (_, _) =>
        {
            if (mainTabs.SelectedTab != quickAboutPage) return;
            AcceptButton = quickAboutStart;
            await RestoreQuickAboutPage();
            if (persistSession && localModelCatalog == null) await RefreshQuickAboutModels();
        };
        mainTabs.Selecting += (_, e) =>
        {
            if (quickAboutRun != null && (e.TabPage == boundaryPage || e.TabPage == workPage) ||
                pipelineRunning && e.TabPage == quickAboutPage) e.Cancel = true;
        };
    }

    private void SetQuickAboutModels(IEnumerable<QuickAboutModel> local, string selectedWriter)
    {
        var choices = local.DistinctBy(model => model.Writer).Append(QuickLuna).ToArray();
        var selected = choices.FirstOrDefault(model => model.Writer == selectedWriter) ??
            choices.FirstOrDefault(model => model.Writer == QuickAbout.DefaultLocalModel) ?? choices[0];
        updatingQuickAboutModels = true;
        try
        {
            quickAboutProvider.Items.Clear();
            quickAboutProvider.Items.AddRange(choices);
            quickAboutProvider.SelectedItem = selected;
            quickAboutKey.Visible = selected.Cloud;
        }
        finally { updatingQuickAboutModels = false; }
    }

    private async Task RefreshQuickAboutModels()
    {
        if (readingQuickAboutModels || quickAboutRun != null || IsDisposed || Disposing) return;
        readingQuickAboutModels = true;
        quickAboutRefresh.Enabled = false;
        try
        {
            var catalog = await RefreshLocalModelCatalog();
            if (IsDisposed || Disposing || quickAboutRun != null) return;
            if (catalog == null)
                quickAboutStatus.Text = "Каталог LM Studio недоступен. Проверьте локальный сервер и обновите список.";
            else if (catalog.Language.Length == 0)
                quickAboutStatus.Text = "В каталоге LM Studio пока нет текстовых моделей.";
        }
        finally
        {
            readingQuickAboutModels = false;
            if (!IsDisposed && !Disposing) quickAboutRefresh.Enabled = !retellingRunning && !bookLoading;
        }
    }

    private void SetQuickAboutControls(bool busy)
    {
        quickAboutStart.Enabled = !busy && !bookLoading && LoadedBook != null;
        quickAboutStop.Enabled = quickAboutRun != null;
        quickAboutProvider.Enabled = quickAboutKey.Enabled = !busy;
        quickAboutRefresh.Enabled = !busy && !readingQuickAboutModels;
    }

    private async Task RestoreQuickAboutPage()
    {
        if (quickAboutRun != null || IsDisposed || Disposing) return;
        int read = ++quickAboutRead;
        quickAboutText.Clear();
        quickAboutStart.Text = "Получить обзор";
        quickAboutCopy.Enabled = false;
        var selected = QuickAboutSelection;
        quickAboutKey.Visible = selected.Cloud;
        quickAboutProgress.Visible = false;
        quickAboutMeter.Text = selected.Cloud ? "Расход за запуск $0.000000" : "";
        var book = LoadedBook;
        quickAboutStatus.Text = book == null ? "Откройте книгу на вкладке «Подготовка книги»." :
            $"«{book.Title}» · фабула, оригинальность сюжета, качество письма, жанр и аналоги · {QuickAbout.MinimumCharacters}–{QuickAbout.MaximumCharacters} знаков";
        SetQuickAboutControls(bookLoading || retellingRunning || ThesisWorkspaceBusy);
        if (book == null) return;
        try
        {
            var saved = await Task.Run(() => QuickAbout.Restore(ResultStore.DefaultRoot, book, selected.Identity), lifetime.Token);
            if (!IsDisposed && !Disposing && read == quickAboutRead && saved != null)
            {
                ShowQuickAbout(book, saved.Result);
                if (selected.Cloud && saved.Cost is {} cost)
                    quickAboutMeter.Text = "Создание сохранённого обзора " + QuickAboutCost(cost.KnownUsd, false, !cost.Complete);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            if (!IsDisposed && !Disposing && read == quickAboutRead)
                quickAboutStatus.Text = "Не удалось открыть сохранённый обзор. " + AppLog.Redact(error.Message);
        }
    }

    private static string QuickAboutCost(decimal usd, bool estimated, bool incomplete) =>
        (estimated ? "≈ " : incomplete ? "от " : "") + "$" + usd.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);

    private void ShowQuickAboutMeter(QuickAbout.Meter meter)
    {
        if (meter.Usd is decimal usd)
            quickAboutMeter.Text = (meter.Estimated ? "Оценка расхода " : "Расход за запуск ") +
                QuickAboutCost(usd, meter.Estimated, meter.Incomplete) + (meter.Incomplete ? " · есть запросы без данных о расходе" : "");
        if (meter.Percent is not int percent) return;
        melloMeter?.Detail(quickAboutStatus.Text,percent,100);
        quickAboutProgress.Style = percent == 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        quickAboutProgress.Value = percent;
        quickAboutMeter.Text = percent switch
        {
            0 => "Ожидаю ответ модели…",
            100 => "Обзор готов",
            _ => $"Генерация ответа · ≈ {percent}%"
        };
    }

    private void ShowQuickAbout(BookDocument book, RetellingResult result)
    {
        quickAboutText.Text = result.Text;
        melloMeter?.Volume(output: result.Actual);
        using var bold = new Font(quickAboutText.Font, FontStyle.Bold);
        int offset = 0;
        foreach (var paragraph in result.Parts.SelectMany(part => part.Paragraphs))
        {
            if (paragraph.Heading)
            {
                quickAboutText.Select(offset, paragraph.Text.Length);
                quickAboutText.SelectionFont = bold;
            }
            offset += paragraph.Text.Length + 2;
        }
        quickAboutText.Select(0, 0);
        quickAboutText.ScrollToCaret();
        quickAboutStatus.Text = $"«{book.Title}» · {QuickAbout.Volume(result)} · {QuickAbout.ResultScope(result)}";
        if (result.Version != QuickAbout.Version)
        {
            quickAboutStart.Text = "Обновить обзор";
            quickAboutStatus.Text = $"«{book.Title}» · Сохранённый обзор. Обновите его, чтобы увидеть оценку оригинальности сюжета.";
        }
        else quickAboutStart.Text = "Получить обзор";
        quickAboutCopy.Enabled = true;
    }

    private void RestoreQuickAbout()
    {
        retellingMethod.Enabled = false;
        retellingSummary.Text = "Быстрый обзор находится на вкладке «О чём книга».";
    }

    private async Task CreateQuickAbout()
    {
        if (LoadedBook is not {} book || retellingRunning || bookLoading || ThesisWorkspaceBusy ||
            pipelineRunning || chunkRunning || kinshipRunning || eventRunning) return;
        mainTabs.SelectedTab = quickAboutPage;
        int read = ++quickAboutRead;
        var selected = QuickAboutSelection;
        using var lunaSpend = TrackLunaSpend(book, selected.Cloud);
        using var cloudHttp = selected.Cloud ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan } : null;
        var open = CaptureThesisModel(selected.Writer, cloudHttp);
        bool hasCloudKey = !string.IsNullOrWhiteSpace(apiKey.Text);
        retellingRunning = true;
        PipelineSucceeded = false;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        chunkCancellation = quickAboutRun = run;
        SetChunkBusy(true);
        quickAboutStatus.Text = $"«{book.Title}» · готовлю обзор…";
        quickAboutProgress.Visible = !selected.Cloud;
        ShowQuickAboutMeter(selected.Cloud ? new(Usd: 0) : new(Percent: 0));
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!IsDisposed && !Disposing && quickAboutRun == run && read == quickAboutRead)
                    quickAboutStatus.Text = $"«{book.Title}» · {message}";
            });
            var meter = new Progress<QuickAbout.Meter>(update =>
            {
                if (!IsDisposed && !Disposing && quickAboutRun == run && read == quickAboutRead) ShowQuickAboutMeter(update);
            });
            var result = await Task.Run(() => QuickAbout.Run(ResultStore.DefaultRoot, book, selected.Identity, token =>
            {
                token.ThrowIfCancellationRequested();
                if (selected.Cloud && !hasCloudKey) throw new InvalidOperationException("Сохраните ключ GPT API или выберите LM Studio.");
                return Task.FromResult(open(selected.Writer, QuickAbout.AnswerTokens, null));
            }, run.Token, progress, meter), run.Token);
            if (IsDisposed || Disposing) return;
            ShowQuickAbout(book, result);
            if (!selected.Cloud) ShowQuickAboutMeter(new(Percent: 100));
            PipelineSucceeded = true;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            if (!IsDisposed && !Disposing) quickAboutStatus.Text = "Создание обзора остановлено.";
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) quickAboutStatus.Text = "Истекло время ожидания ответа от модели.";
            AppLog.Write("quick-about.failed", error: error);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            UnauthorizedAccessException or HttpRequestException or JsonException)
        {
            MelloMeter.NoteFailure(error);
            if (!IsDisposed && !Disposing) quickAboutStatus.Text = "Не удалось получить обзор. " + AppLog.Redact(error.Message);
            AppLog.Write("quick-about.failed", error: error);
        }
        finally
        {
            chunkCancellation = quickAboutRun = null;
            retellingRunning = false;
            if (!IsDisposed && !Disposing)
            {
                if (!PipelineSucceeded && !selected.Cloud)
                {
                    quickAboutProgress.Visible = false;
                    quickAboutMeter.Text = "";
                }
                SetChunkBusy(false);
                if (closeAfterChunk) Close();
                else if (mainTabs.SelectedTab == libraryPage) await RefreshLibraryAsync();
            }
        }
    }
}
