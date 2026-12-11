// Хранит текущий выбор книги и провайдера для рабочих вкладок. Асинхронная загрузка восстанавливает
// сохранённые данные до того, как форма разрешит запуск следующего этапа.

using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm : Form
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string BookPath { get => bookPath.Text; set => bookPath.Text = value; }
    public string LlmProvider => (provider.SelectedItem as LlmProviderOption)?.Id ?? "";
    public string LlmModel => SelectedModelId(llmModel);
    public string EmbeddingModel => SelectedModelId(embeddingModel);
    public BookDocument? LoadedBook { get; private set; }
    private readonly TextBox apiKey = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill };
    private readonly Label providerNote = new() { AutoSize = false, ForeColor = Color.FromArgb(75, 95, 120) };
    private readonly TableLayoutPanel keyPanel = new();
    private readonly Dictionary<string, string> modelsByProvider = new();
    private readonly Dictionary<string, ModelOption[]> modelLists = new();
    private readonly Label bookStatus = new() { Text = "Книга не выбрана.", AutoEllipsis = true };
    private readonly HttpClient http, workProfileHttp;
    private readonly CancellationTokenSource lifetime = new();
    private bool refreshing;
    private bool bookLoading;
    private bool switchingProvider;
    private bool resourcesDisposed;
    private readonly bool persistSession;
    private string previousProvider = "LM Studio";
    private bool initializing = true;
    internal Task ViewRestoration { get; private set; } = Task.CompletedTask;
    private static readonly string SettingsPath = Path.Combine(ResultStore.SettingsFolder, "settings.json");

    public BookSettingsForm() : this(true) { }

    // A session-free instance supports offline UI previews without reading credentials or loading a book.
    public BookSettingsForm(bool restoreSession) : this(restoreSession,
        new HttpClient { Timeout=TimeSpan.FromSeconds(25) },
        new HttpClient { Timeout=Timeout.InfiniteTimeSpan }) { }
    internal BookSettingsForm(bool restoreSession,HttpClient http,HttpClient? workProfileHttp=null)
    {
        this.http=http;
        // Work profiles use the generation client's own startup and stream deadlines.
        this.workProfileHttp=workProfileHttp??http;
        persistSession=restoreSession;
        LoadWorkModels();
        InitializeComponent();
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(1564, 356);
        MinimumSize = new Size(820, 395);
        bookPath.Text = "";
        bookPath.ReadOnly = true;
        bookPath.BackColor = Color.White;
        llmModel.DropDownStyle = ComboBoxStyle.DropDownList;
        embeddingModel.DropDownStyle = ComboBoxStyle.DropDownList;
        llmModel.Items.Clear();
        embeddingModel.Items.Clear();
        providerNote.SetBounds(16, 224, 1532, 30);
        providerNote.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        keyPanel.SetBounds(16, 260, 1532, 32);
        keyPanel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        keyPanel.ColumnCount = 4;
        keyPanel.RowCount = 1;
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        keyPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        keyPanel.Controls.Add(new Label { Text = "Ключ GPT API", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        keyPanel.Controls.Add(apiKey, 1, 0);
        var save = new Button { Text = "Сохранить ключ", Dock = DockStyle.Fill };
        save.Click += (_, _) => SaveKey();
        var remove = new Button { Text = "Удалить ключ", Dock = DockStyle.Fill };
        remove.Click += (_, _) => { apiKey.Clear(); SaveKey(); };
        keyPanel.Controls.Add(save, 2, 0);
        keyPanel.Controls.Add(remove, 3, 0);
        Controls.AddRange([providerNote, keyPanel]);
        bookStatus.SetBounds(16, 304, 1532, 40);
        bookStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(bookStatus);
        InitializeChunkControls();
        InitializeLibrary();
        InitializeStageModels(restoreSession);
        if (restoreSession) try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<SavedSettings>(ResultStore.ReadText(SettingsPath));
                if (settings != null)
                {
                    BookPath = settings.BookPath;
                    if (!string.IsNullOrWhiteSpace(settings.ExportFolder)) exportFolder.Text = settings.ExportFolder;
                    SetModels(embeddingModel, SavedOption(settings.EmbeddingModel), settings.EmbeddingModel);
                    foreach (var pair in settings.Models)
                    {
                        string savedProvider = LlmProviderOption.Normalize(pair.Key);
                        if (LlmProviderOption.ForSettings.Any(option => option.Id == savedProvider))
                            modelsByProvider[savedProvider] = savedProvider == "GPT API" ? StageModels.Luna : LlmProviderOption.ModelId(pair.Value);
                    }
                    chunkSize.Text = settings.Target.ToString();
                    leftWindow.Text = settings.LeftWindow.ToString();
                    rightWindow.Text = settings.RightWindow.ToString();
                    cosineThreshold.Text = settings.CosineThreshold.ToString(System.Globalization.CultureInfo.CurrentCulture);
                    releaseMemory.Checked = settings.ReleaseMemory;
                    modeB.Checked = settings.AnalysisMode == "B";
                    modeA.Checked = !modeB.Checked;
                    SelectPreviewProvider(settings.Provider);
                    retellingMethod.SelectedIndex=settings.RetellingMethod==1?1:0;
                    RestoreNonfictionEditor(settings.NonfictionEditorModel, settings.NonfictionApiLimit);
                    savedQuickAboutWriter = settings.QuickAboutWriter;
                    retellingMode.SelectedItem=retellingMode.Items.Cast<RetellingOption>().FirstOrDefault(o=>o.Id==settings.RetellingMode)??retellingMode.Items[0];
                }
            }
            apiKey.Text = SecretStore.Load();
        }
        catch (Exception ex) when (ex is IOException or JsonException or Win32Exception or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Не удалось восстановить настройки или ключ. Их можно задать заново.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        InitializeBoundaryWorkspace();
        InitializeQuickAbout();
        Controls.Add(bookLunaStatus);
        bookLunaStatus.BringToFront();
        initializing = false;
        previousProvider = LlmProvider;
        ConfigureProvider();
        provider.SelectedIndexChanged += async (_, _) =>
        {
            if(initializing||switchingProvider)return;
            modelsByProvider[previousProvider] = LlmModel;
            previousProvider = LlmProvider;
            ConfigureProvider();
            if(restoreSession){SaveSettings();await RefreshModelsAsync();}
        };
        llmModel.SelectedIndexChanged+=async (_,_)=>{
            if(initializing||refreshing||switchingProvider)return;
            modelsByProvider[LlmProvider]=LlmModel;
            if(restoreSession)SaveSettings();
            await RestoreSelectedModel();
        };
        refreshModels.Click += async (_, _) => await RefreshModelsAsync();
        if (restoreSession) Shown += async (_, _) =>
        {
            if (desktop != null) return; // The shelf opens the selected managed copy on demand.
            if (!string.IsNullOrWhiteSpace(BookPath)) await LoadBookAsync(BookPath);
            if (ResumeFictionOnStartup && !IsDisposed && LoadedBook != null)
            {
                mainTabs.SelectedTab = workPage;
                await RunBookPipeline();
            }
            if (resumeThesesOnStartup && !IsDisposed && LoadedBook != null)
            {
                mainTabs.SelectedTab = boundaryPage;
                await ProcessThesisText();
            }
        };
        if (restoreSession) FormClosing += (_, _) => SaveSettings();
        FormClosed += (_, _) => { processingPower.Dispose();if(resourcesDisposed)return;resourcesDisposed=true;lifetime.Cancel();thesisGatewayHttp?.Dispose();if(this.workProfileHttp!=http)this.workProfileHttp.Dispose();http.Dispose();lifetime.Dispose(); };
    }

    internal bool ResumeFictionOnStartup;
    private bool resumeThesesOnStartup;
    internal void EnableThesisResumeOnStartup() => resumeThesesOnStartup = true;

    private void ConfigureProvider()
    {
        if (initializing) return;
        keyPanel.Visible = true;
        var saved = modelsByProvider.GetValueOrDefault(LlmProvider, "");
        switchingProvider=true;
        try{SetModels(llmModel, modelLists.GetValueOrDefault(LlmProvider) ?? SavedOption(saved), saved);}
        finally{switchingProvider=false;}
        providerNote.ForeColor = Color.FromArgb(75, 95, 120);
        providerNote.Text = LlmProvider switch
        {
            "LM Studio" => "Нажмите «Обновить модели», чтобы получить модели из LM Studio. Эмбеддинги — LM Studio.",
            _ => "Введите ключ GPT API и нажмите «Обновить модели». «Сохранить ключ» запоминает его для следующего запуска."
        };
        if(UseWorkProfiles)providerNote.Text="Ключ OpenAI используется профилем «Качество». Профиль и лимит выбираются на рабочей вкладке.";
        provider.Enabled=llmModel.Enabled=!stageProfile.Enabled;
        _ = RestoreSelectedModel();
    }

    // При заполнении каталога заново сопоставляет сохранённый выбор со списком доступных моделей. Видимое
    // имя и идентификатор исполнения могут различаться.
    private Task RestoreSelectedModel()
    {
        if(LoadedBook!=null&&!chunkRunning&&!kinshipRunning&&!eventRunning&&!retellingRunning)
            return ViewRestoration=RestoreKinshipView(LoadedBook);
        return ViewRestoration=Task.CompletedTask;
    }

    // Prefer this model's folder. A legacy latest pointer is accepted only after the caller validates its model and inputs.
    private static string? SavedResultFolder(string expected,string file,string pointer,string parent)
    {
        if(File.Exists(Path.Combine(expected,file)))return expected;
        if(!File.Exists(pointer))return null;
        using var json=JsonDocument.Parse(ResultStore.ReadText(pointer));string? folder=json.RootElement.GetProperty("Folder").GetString();
        if(folder==null||!Path.GetFullPath(folder).StartsWith(Path.GetFullPath(parent)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неверный путь сохранённого результата.");
        return File.Exists(Path.Combine(folder,file))?folder:null;
    }

    private static bool MatchesModel(JsonElement metadata,string provider,string model)=>
        metadata.TryGetProperty("provider",out var source)&&source.GetString()==provider&&
        metadata.TryGetProperty("model",out var saved)&&saved.GetString()==model;

    private static string SelectedModelId(ComboBox combo) => (combo.SelectedItem as ModelOption)?.Id ?? combo.Text;
    private static ModelOption[] SavedOption(string id) => string.IsNullOrWhiteSpace(id) ? [] : [new(id, id)];

    private static void SetModels(ComboBox combo, ModelOption[] items, string selected)
    {
        combo.BeginUpdate();
        try
        {
            combo.Items.Clear();
            combo.Items.AddRange(items);
            var match = items.FirstOrDefault(m => m.Id == selected || m.Name == selected ||
                selected.StartsWith(m.Name + " —", StringComparison.Ordinal));
            combo.SelectedItem = match ?? items.FirstOrDefault();
        }
        finally { combo.EndUpdate(); }
    }

    private static async Task<(T? Value, string? Error)> Fetch<T>(Task<T> task) where T : class
    {
        try { return (await task, null); }
        catch (OperationCanceledException) { return (null, "Сервис не ответил за 25 секунд."); }
        catch (HttpRequestException ex) { return (null, AppLog.Redact(ex.Message)); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        { return (null, ex is JsonException ? "Сервис вернул некорректный JSON." : ex.Message); }
    }

    // Обновление списка может выполняться, пока восстанавливается сохранённая работа. После завершения
    // доступность запуска пересчитывается для актуального выбора.
    internal async Task RefreshModelsAsync()
    {
        if (refreshing) return;
        refreshing = true;
        refreshModels.Enabled = provider.Enabled = false;
        refreshModels.Text = "Обновление…";
        providerNote.ForeColor = Color.FromArgb(75, 95, 120);
        providerNote.Text = "Получаю списки моделей…";
        var source = LlmProvider;
        AppLog.Write("models.refresh.start", new { Provider = source });
        var selectedLlm = LlmModel;
        var selectedEmbedding = EmbeddingModel;
        try
        {
            var catalog = new ModelCatalog(http);
            var localTask = Fetch(catalog.LmStudio(lifetime.Token));
            var cloudTask = source == "GPT API" ? Fetch(catalog.OpenAi(apiKey.Text, lifetime.Token)) : null;
            var local = await localTask;
            var cloud = cloudTask == null ? default : await cloudTask;
            if (IsDisposed || Disposing) return;
            var messages = new List<string>();
            bool failed = false;
            var language = source == "LM Studio" ? local.Value?.Language : cloud.Value;
            var error = source == "LM Studio" ? local.Error : cloud.Error;
            if (language != null)
            {
                modelLists[source] = language;
                string preferred = source == "GPT API" ? StageModels.Luna : selectedLlm;
                SetModels(llmModel, language, language.Any(m=>m.Id==selectedLlm)?selectedLlm:preferred);
                modelsByProvider[source] = LlmModel;
                messages.Add(language.Length == 0 ? $"{source}: языковые модели не найдены." : $"{source}: {language.Length} моделей.");
            }
            else { messages.Add($"{source}: {error} Прежний список сохранён."); failed = true; }
            if (local.Value != null)
            {
                modelLists["LM Studio"]=local.Value.Language;
                SetModels(embeddingModel, local.Value.Embedding, selectedEmbedding);
                messages.Add(local.Value.Embedding.Length == 0 ? "В LM Studio нет моделей эмбеддингов." : $"Эмбеддинги: {local.Value.Embedding.Length}.");
            }
            else
            {
                if (source != "LM Studio") messages.Add($"Эмбеддинги LM Studio: {local.Error} Прежний список сохранён.");
                failed = true;
            }
            providerNote.ForeColor = failed ? Color.Firebrick : Color.FromArgb(35, 105, 65);
            providerNote.Text = string.Join(" ", messages);
            PaintStageModels();
            await RestoreSelectedModel();
            if(persistSession)SaveSettings();
            AppLog.Write("models.refresh.complete", new { Provider = source, Failed = failed, Summary = providerNote.Text });
        }
        finally
        {
            refreshing = false;
            if (!IsDisposed && !Disposing)
            {
                refreshModels.Text = "Обновить модели";
                refreshModels.Enabled = true;provider.Enabled = !stageProfile.Enabled;
                createRetelling.Enabled=LoadedBook!=null&&!pipelineRunning&&!bookLoading&&!chunkRunning&&!kinshipRunning&&!eventRunning&&!retellingRunning&&ViewRestoration.IsCompleted;
            }
        }
    }

    internal void SelectPreviewProvider(string name) => provider.SelectedItem = LlmProviderOption.ForSettings
        .FirstOrDefault(option => option.Id == LlmProviderOption.Normalize(name)) ?? LlmProviderOption.ForSettings[0];

    private void SaveKey()
    {
        try
        {
            SecretStore.Save(apiKey.Text);
            providerNote.Text = string.IsNullOrWhiteSpace(apiKey.Text) ? "Ключ удалён." : "Ключ GPT API сохранён и зашифрован для текущего пользователя Windows.";
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Не удалось сохранить ключ. Проверьте права доступа к профилю Windows.", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SaveSettings()
    {
        if(!persistSession)return;
        try
        {
            modelsByProvider[LlmProvider] = LlmModel;
            ResultStore.Write(StageSettingsPath,stageProfile);
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            ResultStore.Write(SettingsPath, new SavedSettings(BookPath, LlmProvider, EmbeddingModel, modelsByProvider,
                int.TryParse(chunkSize.Text, out var target) ? target : 5000,
                int.TryParse(leftWindow.Text, out var left) ? left : 500,
                int.TryParse(rightWindow.Text, out var right) ? right : 500, releaseMemory.Checked,
                double.TryParse(cosineThreshold.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var threshold) && double.IsFinite(threshold) ? threshold : 0.5, SelectedAnalysisMode, RetellingMode, retellingMethod.SelectedIndex, exportFolder.Text, NonfictionEditorId, nonfictionLimit.Value, QuickAboutSelection.Writer));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, "Не удалось сохранить настройки формы.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private async void ChooseBook(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Выберите книгу",
            Filter = BookConverters.OpenFilter,
            CheckFileExists = true
        };
        if (File.Exists(BookPath)) dialog.FileName = BookPath;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if(ConfirmEdition())await LoadBookAsync(dialog.FileName);
    }

    // Публикует документ и последовательно восстанавливает относящиеся к нему представления. Перед
    // асинхронной публикацией учитывает закрытие формы.
    internal async Task LoadBookAsync(string path,bool savedLibraryBook=false)
    {
        if(!CanStartBookPipeline)return;
        bookLoading=true;
        AppLog.Write("book.import.start", new { path });
        SetChunkBusy(true);cancelChunks.Enabled=false;
        bookStatus.ForeColor = Color.FromArgb(75, 95, 120);
        bookStatus.Text = "Читаю книгу…";
        try
        {
            string root = ResultStore.DefaultRoot;
            var imported = await Task.Run(() => BookImport.Load(root, path, savedLibraryBook, lifetime.Token), lifetime.Token);
            var book = imported.Book;
            if (IsDisposed || Disposing) return;
            var coverTask = persistSession && !savedLibraryBook ? FindLibraryCover(ResultStore.Read<LibraryBook>(
                Path.Combine(imported.Folder,"library-book.json"))) : Task.FromResult(false);
            LoadedBook = book;
            PipelineSucceeded = false;
            BookPath = book.Path;
            bookStatus.ForeColor = Color.FromArgb(35, 105, 65);
            var author = string.IsNullOrWhiteSpace(book.Author) ? "" : book.Author + " — ";
            var notes = book.Notes.Length > 0 ? $" Примечания: {book.Notes.Length:N0} символов отдельно." : "";
            var cleanup = book.ImportCleanup is { ParagraphCount: > 0 } separated
                ? $" Отделено при загрузке: {separated.ParagraphCount} служебных абзацев (сохранены отдельно)." : "";
            bookStatus.Text = $"Прочитано: {author}«{book.Title}». Текст: {book.Text.Length:N0} символов.{notes}{cleanup}";
            if(book.ImportNote is {Length:>0} importNote)bookStatus.Text+=" "+importNote;
            await LoadEdition(book, imported.Folder);
            if(IsDisposed||Disposing)return;
            await (ViewRestoration = RestoreChunkView(book, imported.Folder));
            if(ReferenceEquals(book,LoadedBook) && retellingResult?.Version!=SceneRetelling.Version)await RestoreSceneResult();
            if(IsDisposed||Disposing)return;
            await RestoreLunaSpend(book, imported.Folder);
            if(IsDisposed||Disposing)return;
            RestoreWorkflow();
            if (await coverTask && !IsDisposed && !Disposing)
            {
                shelfCovers.Remove(TextIndex.For(book).BookId);
                bookStatus.Text += " Найдена обложка.";
            }
            AppLog.Write("book.import.complete", new { book.Title, Characters = book.Text.Length, Paragraphs = book.Paragraphs?.Length, Boundaries = book.Boundaries?.Length,
                ExcludedParagraphs = book.ImportCleanup?.ParagraphCount ?? 0, CleanupVersion = book.ImportCleanup?.Version, imported.Folder });
            if(persistSession)SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (IsDisposed || Disposing) return;
            AppLog.Write("book.import.failed", new { path }, ex);
            bookStatus.ForeColor = Color.Firebrick;
            bookStatus.Text = "Не удалось прочитать книгу: " + ex.Message +
                (LoadedBook != null ? " Ранее загруженная книга сохранена." : "");
        }
        finally
        {
            bookLoading = false;
            if (!IsDisposed && !Disposing)
            {
                SetChunkBusy(false);
                UpdateFragmentActions();
                ShowLibraryDetails();
                if (mainTabs.SelectedTab == quickAboutPage) await RestoreQuickAboutPage();
            }
        }
    }

    private Task<bool> FindLibraryCover(LibraryBook book) => Task.Run(() =>
        new BookCoverSearch(http).FillMissing(ResultStore.DefaultRoot,book,lifetime.Token),lifetime.Token);

    private record SavedSettings(string BookPath, string Provider, string EmbeddingModel, Dictionary<string, string> Models,
        int Target = 5000, int LeftWindow = 500, int RightWindow = 500, bool ReleaseMemory = false, double CosineThreshold = 0.5, string AnalysisMode = "A", string RetellingMode = "25", int RetellingMethod = 1, string? ExportFolder = null, string? NonfictionEditorModel = null, decimal NonfictionApiLimit = NonfictionGraphPipeline.DefaultLimit, string? QuickAboutWriter = null);
}
