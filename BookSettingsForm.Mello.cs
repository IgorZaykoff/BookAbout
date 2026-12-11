// Соединяет рабочий стол WPF с обработчиками приложения. Здесь команды библиотеки, настройки моделей и
// переходы между экранами получают контекст выбранной книги.

using System.Windows.Forms.Integration;
using System.Net.Http;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    internal static readonly string[] GraphStageNames = ["Сущности", "Граф зависимостей", "Формирование тезисов", "Отбор и план", "Написание", "Проверка и правка"];
    private static string GraphStageName(int n) => n >= 1 && n <= GraphStageNames.Length ? GraphStageNames[n - 1] : "Тезисы по графу";
    private MelloWorkspace? desktop;
    private ElementHost? desktopHost;
    private Panel? desktopReturn;
    private string desktopBack = "library";
    private MelloMeter? melloMeter;
    private MelloRun? desktopRun;
    private bool melloThesisSucceeded, desktopCommand, desktopLaunching, desktopStopping;
    private string? melloThesisResult;
    private readonly Dictionary<string, ShelfBook> shelfCovers = new();
    private LocalModels? localModelCatalog;
    private Task<LocalModels?>? readingLocalModelCatalog;
    private LibraryIndex shelfIndex = new([], [], []);
    private int shelfRevision, desktopTicks;
    private readonly System.Windows.Forms.Timer desktopTimer = new() { Interval = 1000 };
    private string? shelfPreference;
    private string ShelfPreferenceFile => Path.Combine(ResultStore.DefaultRoot, "desktop-selection.json");
    private bool DesktopBusy => desktopLaunching || bookLoading || ThesisWorkspaceBusy || pipelineRunning || retellingRunning || chunkRunning || kinshipRunning || eventRunning;
    internal MelloWorkspace? DesktopView => desktop;
    internal Task DesktopReady { get; private set; } = Task.CompletedTask;
    internal Task DesktopInteraction { get; private set; } = Task.CompletedTask;

    internal void EnableMelloWorkspace()
    {
        if (desktop != null) return;
        desktop = new MelloWorkspace();
        if (!persistSession) thesisMethod.SelectedIndex = -1;
        desktopHost = new ElementHost { Dock = DockStyle.Fill, Child = desktop };
        var back = new Button { Text = "←  В BookAbout", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(255, 249, 242) };
        desktopReturn = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 47, Padding = new(12, 4, 4, 4), BackColor = Color.FromArgb(243, 233, 222), Visible = false };
        desktopReturn.Controls.Add(back);
        back.Click += async (_, _) => await DesktopAction("back");
        Controls.Add(desktopReturn); Controls.Add(desktopHost); desktopHost.BringToFront();
        desktop.Navigate("library");
        desktop.Command += action => DesktopInteraction = DesktopAction(action);
        desktop.StageModelChanged += (stage, model) => DesktopInteraction = ChangeDesktopStageModel(stage, model);
        AcceptButton = null; mainTabs.SelectedIndexChanged += (_, _) => { if (desktopHost.Visible) AcceptButton = null; };
        var area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(820, area.Width), Math.Min(570, area.Height));
        Size = new Size(Math.Min(1360, area.Width), Math.Min(870, area.Height)); CenterToScreen();
        Shown += (_, _) => DesktopReady = StartDesktop();
        desktopTimer.Tick += (_, _) => { if (melloMeter != null) { var snapshot = melloMeter.Snapshot(); if (++desktopTicks % 4 == 0) SaveDesktopRun(snapshot); if (desktop.Page == "run") PaintRun(snapshot); } };
        desktopTimer.Start();
        quickAboutStatus.TextChanged += (_, _) => { if (desktop.Page == "work" && desktop.Kind == "about") { desktop.AboutStatus.Text = quickAboutStatus.Text; desktop.Overview(quickAboutText.Text); } };
        quickAboutStart.EnabledChanged += (_, _) => { if (desktop.Page == "work" && desktop.Kind == "about") desktop.Launch.IsEnabled = quickAboutStart.Enabled && !DesktopBusy; };
        FormClosed += (_, _) => desktopTimer.Dispose();
        FormClosing += (_, e) => { if (desktop.Page == "prepare" && !SaveDesktopEdition()) e.Cancel = true; };
        FormClosing += (_, e) => { if (desktopLaunching) { StopDesktop(); e.Cancel = true; desktop.Inform("Останавливаю обработку и сохраняю этапы. После остановки окно можно закрыть."); } };
    }

    private string? resumeSavedBook;
    // Отложенный старт опирается на сохранённый выбор книги. На момент применения должны быть доступны
    // библиотека и соответствующие элементы интерфейса.
    internal void ResumeSavedBookOnStartup(string id) => resumeSavedBook = id;

    private async Task StartDesktop()
    {
        try
        {
            if (File.Exists(ShelfPreferenceFile)) shelfPreference = ResultStore.Read<string>(ShelfPreferenceFile);
            await Task.WhenAll(RefreshShelf(resumeSavedBook ?? shelfPreference), RefreshLocalModelCatalog());
            if (IsDisposed) return;
            if (resumeSavedBook is { } bookId)
            {
                if (desktop?.Book?.Id == bookId && desktop.Stored is { State: not "Готов" })
                    await DesktopAction("resume");
                else desktop?.Inform("Для этой книги нет незавершённого запуска.");
                return;
            }
            if (ResumeFictionOnStartup || resumeThesesOnStartup)
            {
                if (string.IsNullOrEmpty(BookPath)) return;
                await LoadBookAsync(BookPath);
                if (LoadedBook == null) return;
                await RefreshShelf(TextIndex.For(LoadedBook).BookId);
                await DesktopAction(ResumeFictionOnStartup ? "fiction" : "theses");
                await DesktopAction("launch");
            }
        }
        catch (Exception e) { DesktopError(e); }
    }

    private Task<LocalModels?> RefreshLocalModelCatalog() =>
        readingLocalModelCatalog is { IsCompleted: false } pending ? pending :
            readingLocalModelCatalog = ReadLocalModelCatalog();

    // Локальный список может измениться между открытиями программы. Каталог читается заново прежде, чем
    // пользователь свяжет этап с экземпляром.
    private async Task<LocalModels?> ReadLocalModelCatalog()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        LocalModels models;
        try
        {
            models = await new ModelCatalog(http).LmStudio(deadline.Token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) AppLog.Write("local.catalog.unavailable", error: error);
            return null;
        }
        if (IsDisposed || Disposing) return null;

        localModelCatalog = models;
        AppLog.Write("local.catalog.loaded", new { Language = models.Language.Length, Embedding = models.Embedding.Length });
        if (quickAboutRun == null && models.Language.Length > 0)
        {
            SetQuickAboutModels(models.Language.Select(model => new QuickAboutModel(model.Id, "LM Studio · " + model.Name)),
                QuickAboutSelection.Writer);
            if (mainTabs.SelectedTab == quickAboutPage) await RestoreQuickAboutPage();
        }
        if (IsDisposed || Disposing) return null;

        if (desktop is { } view)
        {
            PaintDesktopLocalModels(view);
            if (view.Page == "work")
            {
                if (view.Kind == "about") PaintWork();
                else
                {
                    view.Painting = true;
                    try { SetDesktopStageChoices(view, view.Assignments.Items.Cast<MelloWorkspace.Assignment>()); }
                    finally { view.Painting = false; }
                }
            }
        }
        return models;
    }

    private void PaintDesktopLocalModels(MelloWorkspace view) =>
        view.ShowLocalModels(localModelCatalog is { } models ? models.Language.Concat(models.Embedding) : []);

    private async Task RefreshShelf(string? preferred = null, string? variant = null)
    {
        var view = desktop!;
        int revision = ++shelfRevision;
        string root = ResultStore.DefaultRoot;
        var cached = new Dictionary<string, ShelfBook>(shelfCovers);
        var result = await Task.Run(() =>
        {
            var index = LibraryCatalog.LoadIndex(root, lifetime.Token);
            var books = index.Books.Select(b => cached.TryGetValue(b.Id, out var card) ? card with { Book = b } : ShelfBook.Load(root, b)).ToArray();
            return (index, books);
        }, lifetime.Token);
        if (IsDisposed || revision != shelfRevision) return;
        shelfIndex = result.index;
        foreach (var b in result.books) shelfCovers[b.Book.Id] = b;
        string? selected = preferred ?? view.Book?.Id ?? shelfPreference ?? result.books.FirstOrDefault(b => b.Book.SourcePath == BookPath)?.Book.Id;
        view.Library(shelfIndex, result.books, selected, variant);
        await view.LoadHistory(root);
        if (result.index.Warnings.Length > 0) view.Inform(result.index.Warnings[0]);
    }

    private void DesktopError(Exception error)
    {
        AppLog.Write("desktop.command.failed", error: error);
        if (!IsDisposed) desktop?.Inform(AppLog.Redact(error.GetBaseException().Message));
    }

    private async Task<bool> LoadShelfBook()
    {
        if (desktop?.Book is not { } book) return false;
        if (LoadedBook != null && TextIndex.For(LoadedBook).BookId == book.Id && !bookLoading) return true;
        if (DesktopBusy || !ConfirmEdition()) return false;
        desktop.Inform("Открываю «" + book.Title + "»…");
        await LoadBookAsync(LibraryCatalog.Resolve(ResultStore.DefaultRoot, Path.Combine(book.Folder, "book.json")), true);
        if (IsDisposed) return false;
        bool ok = desktop.Book?.Id == book.Id && LoadedBook != null && TextIndex.For(LoadedBook).BookId == book.Id;
        desktop.Inform(ok ? null : bookStatus.Text);
        return ok;
    }
    // Связывает действие чтения с конкретной библиотечной редакцией. У одной книги может быть несколько
    // вариантов художественного или научного текста.
    private void OpenDesktopEdition()
    {
        var v = desktop!;
        if (LoadedBook == null) return;
        v.OpeningEpigraph.Visibility = MelloWorkspace.Show(LoadedBook.ImportCleanup?.Parts.Any(p => p.Kind == Fb2FrontMatter.OpeningEpigraph) == true);
        v.LoadEditor(preparationText.Rtf ?? "", LoadedBook.Title, preparationShare.Value); v.Navigate("prepare");
    }
    private bool SaveDesktopEdition()
    {
        var v = desktop!;
        if (v.EditorDirty)
        {
            preparationText.Rtf = v.EditorRtf();
            if (!SaveEdition()) return false;
            v.EditorDirty = false;
        }
        if (preparationShare.Value != (int)v.Share.Value) preparationShare.Value = (int)v.Share.Value;
        return true;
    }
    private void Advanced(TabPage page)
    {
        var v = desktop!;
        mainTabs.SelectedTab = page;
        if (mainTabs.SelectedTab != page) { v.Inform("Этот раздел станет доступен после завершения текущей работы."); return; }
        desktopBack = v.Page;
        desktopHost!.Visible = false;
        desktopReturn!.Visible = true; desktopReturn.BringToFront();
        if (page == stageModelsPage) settingsTabs.SelectedTab = parametersPage;
    }
    private void HomeSurface()
    {
        desktopReturn!.Visible = false; desktopHost!.Visible = true; desktopHost.BringToFront(); AcceptButton = null;
    }

    internal async Task DesktopAction(string action)
    {
        var v = desktop!;
        try
        {
            if (IsDisposed || Disposing) return;
            if (v.Page == "prepare" && action is not ("selection" or "version") && !SaveDesktopEdition()) return;
            if (action == "selection")
            {
                if (v.Book is { } selected && selected.Id != shelfPreference) { shelfPreference = selected.Id; if (persistSession) ResultStore.Write(ShelfPreferenceFile, selected.Id); }
                await v.LoadHistory(ResultStore.DefaultRoot);
                return;
            }
            if (action == "version") { await v.CardTime(ResultStore.DefaultRoot); return; }
            if (action == "stop") { StopDesktop(); return; }
            if (action == "library") { HomeSurface(); v.Navigate("library"); v.Inform(null); await RefreshShelf(); return; }
            if (action == "run") { v.Navigate("run"); v.Inform(null); await ShowDesktopRun(); return; }
            if (action == "read" || action == "runRead")
            {
                var book = v.Book; var variant = v.Version;
                if (action == "runRead" && desktopRun is { } r)
                {
                    book = shelfIndex.Books.FirstOrDefault(b => b.Id == r.Recipe.BookId);
                    variant = shelfIndex.Variants.FirstOrDefault(x => x.Id == r.Variant);
                    if (variant == null) { v.Inform("У этого запуска пока нет готового текста."); return; }
                }
                if (book == null) { v.Inform("Выберите книгу в библиотеке."); return; }
                await OpenReaderAsync(book, variant is { ResultFile.Length: > 0 } ? variant : null);
                v.Inform(libraryStatus.Text);
                return;
            }
            if (action == "Limit") { CommitDesktopLimit(); return; }
            if (desktopCommand) return;
            if (DesktopBusy && action is not ("details" or "back"))
            { v.Navigate("run"); await ShowDesktopRun(); v.Inform("Сейчас выполняется работа. Её можно остановить или открыть готовую книгу в библиотеке."); return; }
            desktopCommand = true;
            try
            {
                v.Inform(null);
                switch (action)
                {
                    case "back":
                        if (!ConfirmEdition()) break;
                        HomeSurface(); v.Navigate(desktopBack);
                        if (desktopBack == "library") await RefreshShelf();
                        else if (desktopBack == "run") await ShowDesktopRun();
                        else if (desktopBack == "work") PaintWork();
                        break;
                    case "settings":
                        v.Navigate("settings"); v.CloudKey.Clear();
                        v.KeyStatus.Text = apiKey.Text.Length > 0 ? "Ключ сохранён для текущего пользователя Windows." : "Ключ Luna ещё не сохранён.";
                        v.FolderStatus.Text = exportFolder.Text;
                        PaintDesktopLocalModels(v);
                        goto case "localCatalog";
                    case "saveLocalRuntime":
                        v.SaveLocalRuntime(); break;
                    case "saveKey":
                    case "forgetKey":
                        if (action == "saveKey" && string.IsNullOrWhiteSpace(v.CloudKey.Password)) { v.Inform("Введите новый ключ."); break; }
                        apiKey.Text = action == "saveKey" ? v.CloudKey.Password.Trim() : ""; SaveKey(); v.CloudKey.Clear(); v.KeyStatus.Text = providerNote.Text; break;
                    case "localCatalog":
                    case "refreshStageModels":
                        if (await RefreshLocalModelCatalog() == null && !IsDisposed && !Disposing)
                            v.Inform("Каталог LM Studio недоступен. Проверьте локальный сервер и обновите список.");
                        break;
                    case "exportFolder":
                        using (var folder = new FolderBrowserDialog { SelectedPath = exportFolder.Text })
                            if (folder.ShowDialog(this) == DialogResult.OK) { exportFolder.Text = folder.SelectedPath; SaveSettings(); v.FolderStatus.Text = exportFolder.Text; }
                        break;
                    case "prompts":
                        var prompts = new PromptEditor();
                        new System.Windows.Interop.WindowInteropHelper(prompts) { Owner = Handle };
                        prompts.ShowDialog();
                        break;
                    case "advancedSettings": Advanced(stageModelsPage); break;
                    case "openingEpigraph":
                        if (v.Book is { } epigraphBook && LoadedBook?.ImportCleanup?.Parts
                            .Where(p=>p.Kind == Fb2FrontMatter.OpeningEpigraph).ToArray() is { Length: > 0 } epigraphs)
                        {
                            string preview = string.Join("\n\n",epigraphs.Select(p=>p.Text));
                            if (MessageBox.Show(this, preview + "\n\nСоздать отдельную подготовку книги с этим текстом?",
                                "Вступительный эпиграф",MessageBoxButtons.YesNo) == DialogResult.Yes)
                            {
                                string root = ResultStore.DefaultRoot;
                                string source = LibraryCatalog.Resolve(root, Path.Combine(epigraphBook.Folder,"source.fb2"));
                                string folder = await Task.Run(() => BookImport.WithOpeningEpigraph(root,source,epigraphBook.SourcePath),lifetime.Token);
                                await LoadBookAsync(Path.Combine(folder,"book.json"),true);
                                await RefreshShelf(Path.GetFileName(folder));
                                OpenDesktopEdition();
                            }
                        }
                        break;
                    case "savePrep": v.Inform("Рабочая копия сохранена."); break;
                    case "import":
                        string sourceFilter = BookConverters.OpenFilter;
                        using (var dlg = new OpenFileDialog
                        {
                            Title = "Открыть книгу или тезисы",
                            Filter = "Книги, документы и тезисы|*.thesis;*.bookabout;" + sourceFilter.Split('|')[1] +
                                "|Тезис-файлы (*.thesis, *.bookabout)|*.thesis;*.bookabout|" + sourceFilter,
                            CheckFileExists = true
                        })
                        {
                            if (dlg.ShowDialog(this) != DialogResult.OK) break;
                            if (ThesisPackage.Matches(dlg.FileName)) { await OpenThesisFileAsync(dlg.FileName); break; }
                            if (!ConfirmEdition()) break;
                            await LoadBookAsync(dlg.FileName);
                            if (LoadedBook == null || bookStatus.ForeColor == Color.Firebrick) { v.Inform(bookStatus.Text); break; }
                            await RefreshShelf(TextIndex.For(LoadedBook).BookId);
                            OpenDesktopEdition();
                        }
                        break;
                    case "findCover":
                        if (v.Book is not {} coverBook) break;
                        v.Inform("Ищу обложку в книжных каталогах…");
                        if (await FindLibraryCover(coverBook))
                        {
                            shelfCovers.Remove(coverBook.Id);
                            await RefreshShelf(coverBook.Id, v.Version?.Id);
                            v.Inform("Обложка добавлена.");
                        }
                        else v.Inform("В книжных каталогах не нашлось обложки для этой книги.");
                        break;
                    case "catalog": Advanced(libraryPage); await AlignCatalog(); break;
                    case "compareEditions":
                    case "editEdition":
                        if (v.Book is { } selectedBook && v.Version is { ResultFile.Length: > 0, Status: "Готов" } selectedVersion)
                            await OpenEditionTools(selectedBook, selectedVersion, action == "compareEditions");
                        else v.Inform("Выберите готовый вариант книги.");
                        break;
                    case "export":
                        await ExportDesktop(); break;
                    case "prepare": if (await LoadShelfBook()) OpenDesktopEdition(); break;
                    case "literary":
                    case "work":
                    case "fiction":
                    case "theses":
                    case "about":
                        if (v.Book == null) { v.Inform("Добавьте или выберите книгу в библиотеке."); break; }
                        if (!await LoadShelfBook()) break;
                        string kind = action == "literary" ? "fiction" : action == "work" ? (shelfCovers.GetValueOrDefault(v.Book.Id)?.Category == "Научпоп" ? "theses" : "fiction") : action;
                        mainTabs.SelectedTab = kind == "about" ? quickAboutPage : kind == "theses" ? boundaryPage : workPage;
                        if (mainTabs.SelectedTab != (kind == "about" ? quickAboutPage : kind == "theses" ? boundaryPage : workPage)) { v.Inform("Раздел пока недоступен."); break; }
                        if (action == "literary") fictionMode.SelectedItem = fictionMode.Items.Cast<RetellingOption>().First(o => o.Id == "about");
                        v.Navigate("work", kind);
                        if (kind == "about") await RestoreQuickAboutPage();
                        else if (kind == "fiction") { await ViewRestoration; if (!DesktopFictionReady()) await RestoreSceneResult(); }
                        PaintWork(); break;
                    case "details":
                        string detailKind = v.Kind;
                        if (v.Page == "run")
                        {
                            var recipe = melloMeter?.Snapshot().Recipe ?? desktopRun?.Recipe;
                            detailKind = recipe?.Kind ?? (v.Version?.Mode == QuickAbout.Mode ? "about" : v.Version != null && LibraryCatalog.IsThesisAttempt(v.Version) ? "theses" : "fiction");
                            if (!DesktopBusy)
                            {
                                if (recipe != null && v.Book?.Id != recipe.BookId) v.RevealBook(recipe.BookId);
                                if (!await LoadShelfBook()) break;
                            }
                        }
                        Advanced(detailKind == "about" ? quickAboutPage : detailKind == "theses" ? boundaryPage : workPage); break;
                    case "copy": if (quickAboutText.TextLength > 0) Clipboard.SetText(quickAboutText.Text); break;
                    case "refreshModels": await RefreshQuickAboutModels(); break;
                    case "resume":
                        var resume = v.Page == "library" ? v.Stored : desktopRun;
                        if (resume == null || resume.State == "Готов") break;
                        v.RevealBook(resume.Recipe.BookId);
                        await RefreshShelf(resume.Recipe.BookId);
                        if (v.Book?.Id != resume.Recipe.BookId) { v.Inform("Книга этого запуска отсутствует в библиотеке."); break; }
                        if (!await LoadShelfBook()) break;
                        if (!await ApplyRecipe(resume.Recipe)) break;
                        goto case "launch";
                    case "launch":
                        if (!CommitDesktopLimit() || !await LoadShelfBook()) break;
                        desktopCommand = false;
                        await StartDesktopRun(); return;
                    default:
                        if (action.StartsWith("stage") && int.TryParse(action[5..], out int stage))
                        {
                            Advanced(boundaryPage); desktopGraphTabs?.SelectTab(stage); break;
                        }
                        SetDesktopOption(action);
                        if (v.Kind == "fiction") { await ViewRestoration; if (!DesktopFictionReady()) await RestoreSceneResult(); }
                        if (v.Kind == "about") await RestoreQuickAboutPage();
                        PaintWork(); break;
                }
            }
            finally { desktopCommand = false; }
        }
        catch (Exception e) { DesktopError(e); }
    }

    private TabControl? desktopGraphTabs;
    private NumericUpDown? desktopIllustrations;
    internal async Task ExportDesktop(string? destination = null)
    {
        var v = desktop!;
        if (v.Book == null) return;
        await AlignCatalog();
        foreach (DataGridViewRow row in libraryVariants.Rows)
            if (!row.Cells[ExportColumn].ReadOnly) row.Cells[ExportColumn].Value = (row.Tag as LibraryVariant)?.Id == v.Version?.Id;
        await ExportLibraryBookAsync(destination);
        v.Inform(libraryStatus.Text);
    }
    private async Task AlignCatalog()
    {
        string? book = desktop!.Book?.Id, variant = desktop.Version?.Id;
        librarySearch.Clear();
        // Avoid converting every original just to populate the selection for a single export.
        libraryIndex = shelfIndex; ShowLibraryBooks();
        foreach (DataGridViewRow row in libraryBooks.Rows)
            if ((row.Tag as LibraryBook)?.Id == book) { libraryBooks.CurrentCell = row.Cells[0]; break; }
        foreach (DataGridViewRow row in libraryVariants.Rows)
            if ((row.Tag as LibraryVariant)?.Id == variant) { libraryVariants.CurrentCell = row.Cells[0]; break; }
        await libraryAboutLoading;
    }
    // Фиксирует лимит, введённый перед запуском. Последующая работа должна использовать то же значение,
    // которое видел пользователь.
    private bool CommitDesktopLimit()
    {
        var v = desktop!;
        if (v.Page != "work" || v.Kind == "about" || !v.Limit.IsEnabled || DesktopBusy) return true;
        if (!int.TryParse(v.Limit.Text, out int value) || value is < 1 or > 50000) { v.Inform("Введите лимит Luna от 1 до 50 000 запросов."); return false; }
        var target = v.Kind == "fiction" ? fictionPaidLimit : thesisPaidLimit;
        if (target.Value != value) { target.Value = value; PaintWork(); }
        return true;
    }
    private void SetDesktopOption(string option)
    {
        var v = desktop!;
        switch (option)
        {
            case "Method": thesisMethod.SelectedIndex = v.Method.SelectedIndex == 0 ? (int)ThesisMethod.Graph : (int)ThesisMethod.Fragments; break;
            case "Fast": case "full": thesisRoute.CheckState = option == "full" || v.Fast.IsChecked != true ? CheckState.Unchecked : CheckState.Checked; break;
            case "Fiction": retellingMethod.SelectedIndex = v.Fiction.SelectedIndex; break;
            case "Volume": fictionMode.SelectedItem = fictionMode.Items.Cast<RetellingOption>().First(o => o.Id + "%" == (v.Volume.SelectedItem as string)); break;
            case "Profile": (v.Kind == "fiction" ? fictionProfile : thesisProfile).SelectedIndex = v.Profile.SelectedIndex; break;
            case "QuickModel": quickAboutProvider.SelectedIndex = v.QuickModel.SelectedIndex; break;
        }
    }

    // Закрепляет переопределение модели за выбранной стадией маршрута. Так изменение одного селектора не
    // заменяет схему всей книги.
    private async Task ChangeDesktopStageModel(string stage, string model)
    {
        var v = desktop!;
        if (v.Page != "work" || v.Kind == "about" || DesktopBusy || desktopCommand || !v.Profile.IsEnabled) return;
        bool fiction = v.Kind == "fiction";
        var route = fiction ? FictionWorkRoute : ThesisWorkRoute;
        if (!CommitDesktopLimit()) { PaintWork(); return; }
        var current = WorkSelection(route);
        var updated = current.WithModel(route, stage, model);
        SetWorkSelection(route, updated);
        PaintWork();
        if (!fiction || DesktopFictionReady()) return;
        try
        {
            await ViewRestoration;
            if (v.Page == "work" && v.Kind == "fiction" && FictionWorkRoute == route &&
                ReferenceEquals(WorkSelection(route), updated))
                await RestoreSceneResult();
            if (v.Page == "work") PaintWork();
        }
        catch (Exception error) { DesktopError(error); }
    }

    private void SetDesktopStageChoices(MelloWorkspace view, IEnumerable<MelloWorkspace.Assignment> rows)
    {
        var choices = StageModels.Presets.Select(preset =>
        {
            string model = preset.Choice.Provider == "GPT API" ? WorkModelSelection.Luna : preset.Choice.Model;
            return new MelloWorkspace.ModelChoice(model, WorkModelSelection.Label(model));
        }).Concat((localModelCatalog?.Language ?? []).Select(model => new MelloWorkspace.ModelChoice(model.Id, model.Name)))
            .DistinctBy(choice => choice.Id).ToArray();
        view.Assignments.ItemsSource = rows.Select(row =>
        {
            if (row.Model is not { } model) return row;
            var choice = choices.FirstOrDefault(item => item.Id == model);
            return choice != null
                ? row with { Value = choice.Label, Choices = choices }
                : row with { Choices = [..choices, new(model, row.Value)] };
        }).ToArray();
    }

    private void PaintWork()
    {
        var v = desktop!; bool fiction = v.Kind == "fiction", about = v.Kind == "about";
        var profile = fiction ? fictionProfile : thesisProfile;
        bool ready = fiction || about || ThesisRouteSelected;
        bool allowed = !DesktopBusy;
        v.Painting = true;
        try
        {
            v.WorkBook.Text = LoadedBook == null ? "" : LoadedBook.Title + "   /   " + LoadedBook.Author;
            if (v.Fiction.ItemsSource == null)
                v.Fiction.ItemsSource = new[] { new MelloWorkspace.Choice(retellingMethod.Items[0]!.ToString()!, "Сцены в авторском порядке"), new MelloWorkspace.Choice(retellingMethod.Items[1]!.ToString()!, "Главные события и герои") };
            v.Fiction.SelectedIndex = retellingMethod.SelectedIndex;
            var volumes = fictionMode.Items.Cast<RetellingOption>().Where(o => SceneRetelling.Supports(o.Id)).Select(o => o.Id + "%").ToArray();
            MelloWorkspace.Options(v.Volume, volumes, Array.IndexOf(volumes, RetellingMode + "%"));
            v.TargetChars.Text = int.TryParse(RetellingMode, out int percent) && LoadedBook != null ?
                "≈ " + MelloWorkspace.Quantity((long)Math.Round(LoadedBook.Text.Length * percent / 100d)) + " знаков" : "Полный литературный обзор";
            if (v.Method.ItemsSource == null)
                v.Method.ItemsSource = new[] { new MelloWorkspace.Choice("Тезисы по графу", "Связи между идеями и аргументами"), new MelloWorkspace.Choice("Тезисы по фрагментам", "Последовательно по тексту") };
            v.Method.SelectedIndex = thesisMethod.SelectedIndex < 0 ? -1 : CurrentThesisMethod == ThesisMethod.Graph ? 0 : 1;
            v.WorkCover.Source = (v.Shelf.SelectedItem as ShelfBook)?.Cover;
            v.Fast.IsChecked = ThesisRouteSelected ? FastRoute : null; v.Fast.IsEnabled = thesisMethod.SelectedIndex >= 0 && allowed;
            v.Full.Visibility = MelloWorkspace.Show(thesisMethod.SelectedIndex >= 0 && !ThesisRouteSelected);
            v.GraphSteps.Visibility = MelloWorkspace.Show(thesisMethod.SelectedIndex == (int)ThesisMethod.Graph && ThesisRouteSelected);
            v.ThesisName.Text = ThesisRouteSelected ? (FastRoute ? (DigestRoute ? "Конспект по фрагментам" : "Быстрый граф") : "Полный маршрут") : "Выберите способ и подтвердите скорость обработки.";
            v.Profile.IsEnabled = allowed && ready && (fiction ? SceneRetelling.Supports(RetellingMode) : true);
            MelloWorkspace.Options(v.Profile, WorkProfileLabels, ready ? profile.SelectedIndex : -1);
            var route = fiction ? FictionWorkRoute : ThesisWorkRoute;
            var selection = WorkSelection(route);
            int requestLimit = selection.RequestLimit(route);
            v.Limit.IsEnabled = v.Profile.IsEnabled && requestLimit > 0;
            v.Limit.Text = ready && v.Profile.IsEnabled ? requestLimit.ToString() : "";
            MelloWorkspace.Options(v.QuickModel, quickAboutProvider.Items.Cast<QuickAboutModel>().Select(model => model.Label),
                quickAboutProvider.SelectedIndex);
            v.Overview(quickAboutText.Text); v.AboutStatus.Text = quickAboutStatus.Text;
            v.RouteTitle.Text = about ? "Один запуск" : fiction ? (SceneRetelling.Supports(RetellingMode) ? retellingMethod.Text : "Полный литературный обзор") : ready ? v.ThesisName.Text : "Маршрут не выбран";
            v.PreflightLabel.Text = about ? "БЫСТРЫЙ ОБЗОР" : "ПЕРЕД ЗАПУСКОМ";
            var rows = new List<MelloWorkspace.Assignment>();
            void Row(string title, string value) => rows.Add(new(title, value));
            if (about)
            {
                Row("Ориентир", "5–6 тыс. знаков");
                Row("При выполнении", QuickAboutSelection.Cloud ? "Расход в долларах" : "Локальный прогресс");
            }
            else if (ready && (!fiction || SceneRetelling.Supports(RetellingMode)))
            {
                Row("Профиль", WorkProfileLabels[(int)selection.Profile]);
                foreach (var stage in WorkModelSelection.Stages(route))
                {
                    string model = selection.Model(route, stage.Operation);
                    rows.Add(new(stage.Title, WorkModelSelection.Label(model))
                    {
                        Stage = stage.Key, Model = model, Editable = allowed
                    });
                }
                Row("Платных запросов", requestLimit == 0 ? "0" : "до " + MelloWorkspace.Quantity(requestLimit));
                if(fiction && selection.Profile==WorkModelProfile.Quality)
                {
                    var catalogue=modelLists.GetValueOrDefault("LM Studio")??[];
                    var writing=WorkModelSelection.Family(selection.Model(route,"scene-write"),catalogue);
                    var checking=WorkModelSelection.Family(selection.Model(route,"scene-actors"),catalogue);
                    if(writing!=null && checking!=null)
                        Row("Написание и сверка реплик",writing==checking?$"Одна семья · {writing}":$"{writing} → {checking}");
                }
            }
            SetDesktopStageChoices(v, rows);
            v.RefreshStageModels.Visibility = MelloWorkspace.Show(rows.Any(row => row.HasModel));
            v.RefreshStageModels.IsEnabled = allowed;
            v.Summary.Text = !ready ? "Выберите способ формирования тезисов и подтвердите скорость обработки." : rows.Count == 0 ? "Модели по настройкам литературного обзора." : "";
            v.Summary.Visibility = MelloWorkspace.Show(v.Summary.Text.Length > 0);
            bool reusable = fiction && DesktopFictionReady();
            v.Saved.Text = fiction ? DesktopMapNote() : about ? quickAboutMeter.Text : "";
            v.Saved.Visibility = MelloWorkspace.Show(v.Saved.Text.Length > 0);
            v.SaveNote.Text = about ? "Обзор сохранится в библиотеке выбранной книги." : fiction ? "Отдельная версия пересказа и ссылки на оригинал. После остановки можно продолжить с сохранённого места." : "Тезисы с переходами к оригиналу и состояние этапов.";
            v.Launch.Content = about ? quickAboutStart.Text : fiction ? reusable ? "Открыть готовый пересказ" : "Запустить пересказ" : "Начать обработку";
            WorkspaceChrome.SetIcon(v.Launch, reusable ? "\uE82D" : "\uE768");
            v.Launch.IsEnabled = allowed && LoadedBook != null && ready && (about ? quickAboutStart.Enabled : fiction ? CanStartBookPipeline : thesisProcess.Enabled);
        }
        finally { v.Painting = false; }
    }
    private string? DesktopSceneFolder()
    {
        if (LoadedBook is not { } b || !SceneRetelling.Supports(RetellingMode)) return null;
        return SceneSelection(b).SavedFolder();
    }
    private bool DesktopFictionReady() => retellingResult != null && LoadedBook != null && retellingResult.BookId == TextIndex.For(LoadedBook).BookId &&
        retellingResult.Mode == RetellingMode && retellingFolder != null && retellingFolder == DesktopSceneFolder() && RetellingReady(retellingResult) &&
        (WorkSelection(FictionWorkRoute).Profile != WorkModelProfile.Quality || SceneRetelling.ActorAuditCompleted(retellingResult));
    private (string Path, DateTime Updated, int Count) desktopMapInfo;
    private string DesktopMapNote()
    {
        var folder = DesktopSceneFolder();
        if (folder != null && SceneRetelling.MapPath(folder, CompactPlanMethod) is { } map && File.Exists(map))
        {
            var stamp = File.GetLastWriteTimeUtc(map);
            if (desktopMapInfo.Path != map || desktopMapInfo.Updated != stamp)
                desktopMapInfo = (map, stamp, ResultStore.Read<SceneMap>(map).Scenes.Length);
            return "✓   Сохранённая карта · " + MelloWorkspace.Quantity(desktopMapInfo.Count) + " сцен и заголовков";
        }
        if (LoadedBook != null && SceneRetelling.Supports(RetellingMode))
        {
            var maps = Path.Combine(ResultStore.DefaultRoot, "books", TextIndex.For(LoadedBook).BookId, "chunks", SceneRetelling.Version, "maps");
            if (Directory.Exists(maps) && Directory.EnumerateDirectories(maps).Any(d => File.Exists(Path.Combine(d, "graph.json"))))
                return "В книге есть сохранённая карта. Совместимость определяется при запуске.";
        }
        return "";
    }
}
