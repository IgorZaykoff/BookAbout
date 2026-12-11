// Управляет сочетанием способа и скорости формирования тезисов. У каждого маршрута своя схема моделей,
// а у выбранного этапа — собственные входные материалы.

using System.Text.Json;
using System.Net.Http;
using BookForm.Providers;

namespace BookForm;

public partial class BookSettingsForm
{
    private enum ThesisMethod { Fragments, Graph }

    private sealed record ThesisModelChoice(string Provider, string Model)
    {
        internal string Key => Provider switch
        {
            "GPT API" => "openai/" + Model,
            GigaChatClient.ProviderName => GigaChatClient.Prefix + Model,
            _ => (ThesisGateway.ForProvider(Provider)?.Prefix ?? "") + Model
        };

        internal static ThesisModelChoice FromKey(string key) =>
            CloudModelClient.IsCloud(key) || key.StartsWith(GigaChatClient.Prefix, StringComparison.Ordinal) || ThesisGateway.ForWriter(key) != null
                ? new("GPT API", StageModels.Luna) : new("LM Studio", LlmProviderOption.ModelId(key));
    }

    private sealed record ThesisWorkspacePreferences(int Method, ThesisModelChoice Fragments, ThesisModelChoice Graph, int GraphSize)
    {public bool FastLocal {get;init;}=true; public bool FastFragments {get;init;} public ThesisMethod[]? ConfirmedSpeeds {get;init;} }
    private bool preferFastGraph=true, preferFastFragments, syncingRoute;
    private readonly HashSet<ThesisMethod> confirmedThesisSpeed = [];
    private bool ThesisRouteSelected => thesisMethod.SelectedIndex>=0 && (!persistSession && desktop==null || confirmedThesisSpeed.Contains(CurrentThesisMethod));
    private readonly CheckBox thesisRoute=new(){Text="Ускоренный вариант",AutoSize=true,Margin=new(8,7,10,0)};
    private readonly Label digestStatus=new(){Dock=DockStyle.Top,AutoSize=true};
    private bool FastRoute => (UseWorkProfiles || CurrentThesisModel.Provider=="LM Studio") &&
        (CurrentThesisMethod==ThesisMethod.Graph ? preferFastGraph : preferFastFragments);
    private bool DigestRoute => CurrentThesisMethod==ThesisMethod.Fragments && FastRoute;

    private readonly Panel classicThesisPanel = new() { Dock = DockStyle.Fill };
    private readonly Panel graphThesisPanel = new() { Dock = DockStyle.Fill };
    private readonly ComboBox thesisMethod = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205, AccessibleName = "Способ подготовки тезисов" };
    private readonly ComboBox thesisProvider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210, AccessibleName = "Тип LLM" };
    private readonly ComboBox thesisModel = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 290, AccessibleName = "Модель для тезисов" };
    private static readonly LlmProviderOption[] ThesisProviders = LlmProviderOption.ForSettings;
    private readonly Button thesisProbe = new() { Text = "Проверить связь", AutoSize = true };
    private readonly Button thesisProcess = new() { Text = "Обработать текст", AutoSize = true };
    private readonly Button thesisKey = new() { Text = "Ключ GigaChat…", AutoSize = true };
    private GigaChatClient? gigaChatClient;
    private HttpClient? thesisGatewayHttp;
    private readonly Label thesisConnection = new() { Dock = DockStyle.Fill, AutoSize = true };
    private readonly NumericUpDown graphFragmentSize = new()
    {
        Minimum = 100, Maximum = 1000000, Increment = 100, Value = ExperimentEntities.TargetFragmentSize,
        Width = 84, ThousandsSeparator = true, AccessibleName = "Целевой размер фрагмента для графа"
    };
    private readonly ThesisModelChoice[] thesisChoices = [new("LM Studio", "@gemma4:26b"), new("LM Studio", "@gemma4:12b")];
    private bool updatingThesisSelectors;
    private CancellationTokenSource? thesisProbeRun;
    private CancellationTokenSource? thesisBatchRun;
    private Func<CancellationToken, Task<bool>>? processGraph;
    private Func<int>? graphIllustrationShare;
    private Func<string>? graphAttemptStatus;
    private Func<Func<ReaderPackage?>?>? captureGraphPackage;
    private Action? refreshGraphActions;
    private readonly Dictionary<string, string[]> thesisCatalogs = new(StringComparer.Ordinal);
    private ThesisMethod CurrentThesisMethod => (ThesisMethod)Math.Max(0, thesisMethod.SelectedIndex);
    private ThesisModelChoice CurrentThesisModel => thesisChoices[(int)CurrentThesisMethod];
    private bool ThesisWorkspaceBusy => ThesisStageBusy();
    // При пакетном запуске дочерний этап может иметь тот же токен, что и владелец операции. Собственный
    // запуск не должен блокировать сам себя.
    private bool ThesisStageBusy(CancellationToken batch = default) => savingThesisAttempt || seamRun != null || experimentRun != null || thesisProbeRun != null ||
        thesisBatchRun != null && thesisBatchRun.Token != batch;
    private event Action? ThesisSelectionChanged;

    // Обработчики селекторов меняют одновременно способ, скорость и набор разрешённых команд.
    // Восстановление настроек учитывает, был ли выбор скорости подтверждён для этого метода.
    private void InitializeThesisWorkspace()
    {
        string preferences = Path.Combine(ResultStore.DefaultRoot, "thesis-workspace.json");
        int method = persistSession?-1:0;
        if (persistSession && File.Exists(preferences))
        {
            try
            {
                var saved = ResultStore.Read<ThesisWorkspacePreferences>(preferences);
                method = Math.Clamp(saved.Method, -1, 1);
                confirmedThesisSpeed.UnionWith(saved.ConfirmedSpeeds ??
                    (method<0?[]:[(ThesisMethod)method]));
                thesisChoices[0] = RestoreChoice(saved.Fragments, thesisChoices[0]);
                thesisChoices[1] = RestoreChoice(saved.Graph, thesisChoices[1]);
                preferFastGraph=saved.FastLocal;
                preferFastFragments=saved.FastFragments;
                graphFragmentSize.Value = Math.Clamp(saved.GraphSize, 100, 1000000);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { AppLog.Write("thesis.workspace.preferences", error: ex); }
        }

        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 3 };
        shell.RowStyles.Add(new(SizeType.AutoSize));
        shell.RowStyles.Add(new(SizeType.AutoSize));
        shell.RowStyles.Add(new(SizeType.Percent, 100));
        var selectors = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        AddSelector("Способ", thesisMethod);
        selectors.Controls.Add(thesisRoute);
        AddSelector("Профиль",thesisProfile);
        AddSelector("Лимит Luna",thesisPaidLimit);
        if(!UseWorkProfiles)
        {
            AddSelector("Тип LLM",thesisProvider);
            AddSelector("Модель",thesisModel);
            selectors.Controls.AddRange([thesisProbe,thesisKey]);
        }
        selectors.Controls.Add(thesisProcess);
        selectors.Controls.Add(nonfictionArchive);
        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.AddRange([classicThesisPanel, graphThesisPanel, digestStatus]);
        shell.Controls.Add(selectors, 0, 0);
        var notes=new FlowLayoutPanel { Dock=DockStyle.Fill,AutoSize=true,FlowDirection=FlowDirection.TopDown,WrapContents=false };
        notes.Controls.AddRange([thesisModelSummary,thesisConnection]);
        // Архив использует существующие селекторы и обработчики Stop&Show. Они должны иметь видимого родителя на вкладке научпопа.
        var archiveTools = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Visible = false };
        archiveTools.Controls.AddRange([nonfictionEditor, nonfictionDollars, nonfictionLimit, nonfictionWorkStages,
            nonfictionStopShow, nonfictionContinue]);
        notes.Controls.Add(archiveTools);
        nonfictionArchive.Click += (_, _) =>
        {
            if (LoadedBook == null) return;
            bool open = !archiveTools.Visible;
            retellingMode.SelectedItem = open
                ? retellingMode.Items.OfType<RetellingOption>().First(item => item.Id == Nonfiction.Mode)
                : fictionMode.SelectedItem;
            archiveTools.Visible = open;
            nonfictionArchive.Text = open ? "Скрыть сохранённые этапы" : "Сохранённые этапы";
        };
        mainTabs.SelectedIndexChanged += (_, _) =>
        {
            if (mainTabs.SelectedTab == boundaryPage || nonfictionWorkRunning) return;
            archiveTools.Visible = false;
            nonfictionArchive.Text = "Сохранённые этапы";
            if (RetellingMode == Nonfiction.Mode) retellingMode.SelectedItem = fictionMode.SelectedItem;
        };
        shell.Controls.Add(notes, 0, 1);
        shell.Controls.Add(body, 0, 2);
        boundaryPage.Controls.Add(shell);

        thesisMethod.Items.AddRange(["Тезисы по фрагментам", "Тезисы по графу"]);
        thesisProvider.Items.AddRange(ThesisProviders);
        thesisMethod.SelectedIndex = method;
        ShowMethod();
        thesisMethod.SelectedIndexChanged += (_, _) => ShowMethod();
        thesisRoute.CheckStateChanged += (_,_) =>
        {
            if(syncingRoute || thesisMethod.SelectedIndex<0 || thesisRoute.CheckState==CheckState.Indeterminate)return;
            confirmedThesisSpeed.Add(CurrentThesisMethod);
            if(CurrentThesisMethod==ThesisMethod.Graph)preferFastGraph=thesisRoute.Checked;
            else preferFastFragments=thesisRoute.Checked;
            ShowMethod();
        };
        WireWorkModels(thesisProfile,thesisPaidLimit,()=>ThesisWorkRoute,()=>
        {
            if(ThesisWorkRoute==BookWorkRoute.FullFragments)SelectFragmentWriter(FragmentWriter);
            ShowMethod();
        });
        PaintThesisModels();
        thesisProvider.SelectedIndexChanged += (_, _) =>
        {
            if (updatingThesisSelectors || thesisProvider.SelectedItem is not LlmProviderOption selected) return;
            string model = selected.Id switch
            {
                "GPT API" => StageModels.Luna,
                GigaChatClient.ProviderName => GigaChatClient.Ultra,
                _ => ThesisGateway.ForProvider(selected.Id)?.DefaultModel ?? UsableLocalPreference() ?? "@gemma4:26b"
            };
            ShowModel(new(selected.Id, model));
            ApplyModel();
        };
        thesisModel.SelectionChangeCommitted += (_, _) => ApplyModel();
        thesisModel.Validated += (_, _) => ApplyModel();
        preparationText.TextChanged += (_,_) => digestStatus.Text="";
        preparationShare.ValueChanged += (_, _) => {digestStatus.Text="";UpdateThesisWorkspace();};
        thesisProbe.Click += async (_, _) => await ReadThesisModels();
        thesisKey.Click += (_, _) => ConfigureThesisKey(CurrentThesisModel.Provider);
        thesisProcess.Click += async (_, _) =>
        {
            if (thesisBatchRun != null) { thesisBatchRun.Cancel(); return; }
            ApplyModel();
            await ProcessThesisText();
        };
        browse.EnabledChanged += (_, _) => UpdateThesisProcessButton();
        mainTabs.Selecting += (_, e) =>
        {
            if (ThesisWorkspaceBusy && e.TabPage != boundaryPage && e.TabPage != libraryPage) e.Cancel = true;
        };
        FormClosed += (_, _) =>
        {
            if (!persistSession) return;
            try
            {
                ResultStore.Write(preferences, new ThesisWorkspacePreferences(thesisMethod.SelectedIndex, thesisChoices[0],
                    thesisChoices[1], (int)graphFragmentSize.Value){FastLocal=preferFastGraph,FastFragments=preferFastFragments,ConfirmedSpeeds=confirmedThesisSpeed.ToArray()});
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppLog.Write("thesis.workspace.preferences", error: ex); }
        };

        static ThesisModelChoice RestoreChoice(ThesisModelChoice? saved, ThesisModelChoice fallback) => saved?.Provider switch
        {
            _ when saved != null && saved.Provider != "LM Studio" => new("GPT API", StageModels.Luna),
            _ when saved != null && ThesisProviders.Any(provider => provider.Id == saved.Provider) => saved,
            _ => fallback
        };

        void AddSelector(string title, Control control)
        {
            var group = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            group.Controls.Add(new Label { Text = title, AutoSize = true, Margin = new(4, 7, 0, 0) });
            group.Controls.Add(control);
            selectors.Controls.Add(group);
        }
        void ShowMethod()
        {
            bool graph = CurrentThesisMethod == ThesisMethod.Graph;
            classicThesisPanel.Visible = !graph;
            graphThesisPanel.Visible = graph;
            ShowThesisSelection();
            AcceptButton = mainTabs.SelectedTab == boundaryPage && ThesisRouteSelected && !graph ? DigestRoute ? thesisProcess : markFragments : null;
            ThesisSelectionChanged?.Invoke();
        }
        void ApplyModel()
        {
            if (updatingThesisSelectors || ThesisWorkspaceBusy || thesisProvider.SelectedItem is not LlmProviderOption selected) return;
            string model = selected.Id == "GPT API" ? StageModels.Luna : thesisModel.Text.Trim();
            var choice = new ThesisModelChoice(selected.Id, ThesisGateway.ForProvider(selected.Id) == null ? LlmProviderOption.ModelId(model) : model);
            if (choice == CurrentThesisModel) return;
            digestStatus.Text="";
            thesisChoices[(int)CurrentThesisMethod] = choice;
            UpdateThesisWorkspace();
            if (CurrentThesisMethod == ThesisMethod.Fragments && !string.IsNullOrWhiteSpace(model))
                SelectFragmentWriter(choice.Key);
            ThesisSelectionChanged?.Invoke();
        }
    }

    private string? UsableLocalPreference() =>
        modelsByProvider.GetValueOrDefault("LM Studio") is { Length: > 0 } model && !CloudModelClient.IsCloud(model) ? model : null;

    private void ShowThesisSelection()
    {
        ShowModel(CurrentThesisModel);
        UpdateThesisWorkspace();
    }

    private void ShowModel(ThesisModelChoice choice)
    {
        updatingThesisSelectors = true;
        try
        {
            thesisProvider.SelectedItem = ThesisProviders.FirstOrDefault(p => p.Id == choice.Provider) ?? ThesisProviders[0];
            IEnumerable<string> suggestions = choice.Provider == GigaChatClient.ProviderName
                ? [GigaChatClient.Ultra, GigaChatClient.Pro]
                : ThesisGateway.ForProvider(choice.Provider) is { } gateway ? [gateway.DefaultModel]
                : StageModels.Suggestions(choice.Provider).Select(option => option.Model);
            if (choice.Provider == "LM Studio" && UsableLocalPreference() is { } local) suggestions = suggestions.Prepend(local);
            thesisModel.DropDownStyle = choice.Provider == "GPT API" ? ComboBoxStyle.DropDownList : ComboBoxStyle.DropDown;
            thesisModel.Items.Clear();
            thesisModel.Items.AddRange(thesisCatalogs.TryGetValue(choice.Provider, out var available) ? available :
                suggestions.Append(choice.Model).Where(id => id.Length != 0).Distinct().ToArray());
            thesisModel.Text = choice.Model;
        }
        finally { updatingThesisSelectors = false; }
    }

    private void UpdateThesisWorkspace()
    {
        bool graphMethod=CurrentThesisMethod==ThesisMethod.Graph;
        syncingRoute=true;
        try { thesisRoute.CheckState=ThesisRouteSelected
            ? FastRoute?CheckState.Checked:CheckState.Unchecked : CheckState.Indeterminate; }
        finally { syncingRoute=false; }
        thesisRoute.Enabled=thesisMethod.SelectedIndex>=0 && !ThesisWorkspaceBusy && (UseWorkProfiles || CurrentThesisModel.Provider=="LM Studio");
        PaintThesisModels();
        classicThesisPanel.Visible=ThesisRouteSelected && !graphMethod && !DigestRoute;
        graphThesisPanel.Visible=ThesisRouteSelected && graphMethod;
        digestStatus.Visible=ThesisRouteSelected && DigestRoute;
        if(mainTabs.SelectedTab==boundaryPage)AcceptButton=!ThesisRouteSelected || graphMethod?null:DigestRoute?thesisProcess:markFragments;
        bool idle = !ThesisWorkspaceBusy;
        thesisMethod.Enabled = thesisProvider.Enabled = thesisModel.Enabled = idle;
        thesisProbe.Enabled = idle;
        UpdateThesisProcessButton();
        string provider = CurrentThesisModel.Provider;
        thesisKey.Visible = provider == GigaChatClient.ProviderName || ThesisGateway.ForProvider(provider) != null;
        thesisKey.Text = "Ключ " + provider + "…";
        thesisKey.Enabled = idle;
        if (idle)
        {
            if(!ThesisRouteSelected)
            {
                thesisConnection.Text=thesisMethod.SelectedIndex<0?"Выберите способ формирования тезисов.":"Установите или снимите флажок «Ускоренный вариант».";
                return;
            }
            string scope = preparationShare.Value == 100 ? "Вся книга." : $"Первые {preparationShare.Value} % книги.";
            thesisConnection.Text = scope + (DigestRoute ? $" Конспект по фрагментам · до {FastGraphTheses.PacketLimit((int)fragmentSize.Value):N0} знаков в пакете. Готовые тезисы со ссылками сохраняются в библиотеке." : CurrentThesisMethod==ThesisMethod.Graph && FastRoute
                ? $" Быстрый граф · до {FastGraphTheses.PacketLimit((int)graphFragmentSize.Value):N0} знаков в пакете. Модели работают на этапах 1, 5 и 6. Источник проверяется у каждого тезиса."
                : CurrentThesisMethod == ThesisMethod.Graph && !GraphThesisWorkflow.PreparationChecksEnabled
                ? " Полный маршрут: этап 6 проверяет тезисы и выпускает текст со ссылками."
                : " Для новой разметки нужны эмбеддер и Gemma 12B в LM Studio. Выбранная модель используется для тезисов.");
        }
    }

    // Состояние запуска учитывает текущий выбор метода и занятость стадии. Переключение вкладки само по
    // себе не означает готовность материалов.
    private void UpdateThesisProcessButton()
    {
        bool running = thesisBatchRun != null;
        thesisProcess.Text = running ? "Остановить обработку" : "Обработать текст";
        thesisProcess.Enabled = running || ThesisRouteSelected && !ThesisWorkspaceBusy && !bookLoading && LoadedBook != null &&
            (UseWorkProfiles || CurrentThesisModel.Model.Length != 0) && !string.IsNullOrWhiteSpace(preparationText.Text);
    }

    private async Task ProcessThesisText()
    {
        if (!ThesisRouteSelected || ThesisWorkspaceBusy || bookLoading || LoadedBook is not { } book || !UseWorkProfiles && CurrentThesisModel.Model.Length == 0 ||
            string.IsNullOrWhiteSpace(preparationText.Text) || dirtyEdition && !SaveEdition()) return;
        using var models=BeginThesisModels();
        using var lunaSpend = TrackLunaSpend(book, UseWorkProfiles ? WorkSelection(ThesisWorkRoute).UsesLuna(ThesisWorkRoute) : ExperimentCost.IsLuna(CurrentThesisModel.Key));
        var method = CurrentThesisMethod;
        bool graph = method == ThesisMethod.Graph;
        resolvedAttemptWriter = null;
        LibraryVariant attempt;
        try { attempt = BeginAttempt(book, method, graph ? graphIllustrationShare?.Invoke() : null); }
        catch (Exception error) when (ThesisAttemptStorage.IsStorageError(error))
        {
            thesisConnection.Text = "Не удалось записать попытку в библиотеку. " + AppLog.Redact(error.Message);
            AppLog.Write("thesis.attempt.begin.failed", error: error);
            return;
        }
        manualThesisAttempts[(int)method] = null;
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        thesisBatchRun = batch;
        UpdateThesisWorkspace();
        thesisConnection.Text = UseWorkProfiles ? "Обработка · " + WorkSelection(ThesisWorkRoute).Summary(ThesisWorkRoute) :
            $"Обработка · {CurrentThesisModel.Provider} · {CurrentThesisModel.Model}";
        bool digest=DigestRoute;
        ReaderPackage? digestPackage=null;
        bool passed = false, literaryStarted = false;
        string? failure = null;
        try
        {
            if (graph) passed = await processGraph!(batch.Token);
            else if(digest)
            {
                var options=new GraphThesisWorkflow.Options(ResultStore.DefaultRoot,book,preparationText.Text,
                    preparationShare.Value,(int)fragmentSize.Value,EmbeddingModel,UseWorkProfiles?WorkModelSelection.Small:CurrentThesisModel.Key,false,100)
                    {ProfileKey=UseWorkProfiles?WorkSelection(ThesisWorkRoute).Identity(ThesisWorkRoute):""};
                var open=CaptureThesisModel(options.Model);
                var flow=FastGraphTheses.ForFragments(options,ResolveThesisWriter,(writer,output)=>open(writer,output,3));
                var updates=ReportOnUi<GraphThesisWorkflow.Update>(update=>
                {
                    if(update.Writer!=null)resolvedAttemptWriter=update.Writer;
                    melloMeter?.Report(update.Stage == GraphThesisWorkflow.Stage.Review ? "Сборка и ссылки" : "Конспект по фрагментам",
                        update.Message, update.Done, update.Total, update.Stage == GraphThesisWorkflow.Stage.Review ? "действий" : "фрагментов");
                    digestStatus.Text=update.Total.HasValue?$"{update.Message} · {update.Done} из {update.Total}":update.Message;
                });
                digestStatus.Text="Подготовка конспекта…";
                digestPackage=await Task.Run(()=>flow.Fragments(updates,batch.Token),batch.Token);
                passed=true;
                digestStatus.Text="Конспект готов. Откройте результат во вкладке «Библиотека».";
            }
            else passed = await RunFragmentBatch(batch.Token, () => literaryStarted = true);
        }
        catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
        catch (Exception error)
        {
            MelloMeter.NoteFailure(error);
            failure = "Обработка прервана · " + AppLog.Redact(error.Message);
            AppLog.Write("thesis.batch.failed", error: error);
        }
        finally
        {
            string status = failure ?? AppLog.Redact(graph ? graphAttemptStatus?.Invoke() ?? "" : digest ? digestStatus.Text : seamStatus.Text);
            try
            {
                await RecordAttempt(attempt, method, passed ? "Готов" : batch.IsCancellationRequested
                    ? "Остановлена" : "Не завершена", status,
                    graph ? passed ? captureGraphPackage?.Invoke() : null : digest && passed ? ()=>digestPackage : literaryStarted ? CaptureLiteraryPackage() : null);
            }
            catch (Exception error) when (ThesisAttemptStorage.IsStorageError(error))
            {
                MelloMeter.NoteFailure(error);
                failure = "История пересказа: " + AppLog.Redact(error.Message);
                AppLog.Write("thesis.attempt.save.failed", error: error);
            }
            melloThesisSucceeded = passed && failure == null;
            melloThesisResult = melloThesisSucceeded ? attempt.Id : null;
            thesisBatchRun = null;
            if (!IsDisposed)
            {
                UpdateThesisWorkspace();
                UpdateFragmentActions();
                refreshGraphActions?.Invoke();
                if (mainTabs.SelectedTab == libraryPage) await RefreshLibraryAsync();
                if(digest && !passed)digestStatus.Text=failure??"Обработка остановлена. Сохранённые фрагменты будут использованы при продолжении.";
                if (failure != null) thesisConnection.Text = failure;
                else if (batch.IsCancellationRequested) thesisConnection.Text = "Обработка остановлена. Попытка записана в библиотеку.";
            }
        }
    }

    private async Task ReadThesisModels()
    {
        if (ThesisWorkspaceBusy) return;
        var choice = CurrentThesisModel;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(25));
        thesisProbeRun = cancel;
        UpdateThesisWorkspace();
        ThesisSelectionChanged?.Invoke();
        string status;
        try
        {
            thesisConnection.Text = $"Загружаю список моделей · {choice.Provider}…";
            var catalog = new ModelCatalog(http);
            ModelOption[] models = choice.Provider switch
            {
                "LM Studio" => (await catalog.LmStudio(cancel.Token)).Language,
                "GPT API" => await catalog.OpenAi(apiKey.Text, cancel.Token),
                GigaChatClient.ProviderName => await GigaChat().Models(cancel.Token),
                _ when ThesisGateway.ForProvider(choice.Provider) is { } gateway =>
                    await new ModelCatalog(GatewayHttp()).Gateway(gateway, SecretStore.LoadGateway(gateway), cancel.Token),
                _ => throw new InvalidOperationException("Выберите поддерживаемый сервис.")
            };
            thesisCatalogs[choice.Provider] = models.Select(model => model.Id).ToArray();
            if (!IsDisposed) ShowModel(choice);
            status = models.Length == 0 ? $"{choice.Provider} · список моделей пуст." :
                $"{choice.Provider} · моделей в списке: {models.Length}.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        { status = lifetime.IsCancellationRequested ? "Загрузка остановлена." : $"{choice.Provider} не вернул список моделей вовремя."; }
        catch (Exception error) { status = "Не удалось получить список моделей · " + AppLog.Redact(error.Message); }
        finally
        {
            thesisProbeRun = null;
            if (!IsDisposed)
            {
                UpdateThesisWorkspace();
                ThesisSelectionChanged?.Invoke();
            }
        }
        if (!IsDisposed) thesisConnection.Text = status;
    }

    // Разрешает назначение модели в идентичность конкретного исполнителя. Это происходит в контексте
    // выбранного метода тезисов.
    private static async Task<string> ResolveThesisWriter(string writer, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(writer)) throw new InvalidOperationException("Выберите модель для тезисов.");
        if (!writer.StartsWith('@')) return writer;
        if(writer.StartsWith(WorkModelSelection.CachePrefix,StringComparison.Ordinal))return writer;
        if (writer == "@gemma4:26b") return await NonfictionLocalModel.ResolveWriter(token);
        using var local = NonfictionLocalModel.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return StageModels.Resolve(writer, (await new ModelCatalog(local).LmStudio(deadline.Token)).Language); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("LM Studio не ответил на запрос каталога."); }
    }

    private FragmentThesisWorkflow CreateFragmentWorkflow() =>
        new(ResolveThesisWriter, CaptureThesisModel(FragmentWriter));

    private Func<string, int, int?, IThesisModel> CaptureThesisModel(string selectedWriter, HttpClient? generationClient = null)
    {
        if(activeThesisModels.Value is {} run)return (_,output,_)=>run.OpenTheses(output);
        var profile = stageProfile.Snapshot();
        var gateway = ThesisGateway.ForWriter(selectedWriter);
        if (gateway != null)
        {
            var connection = GatewayHttp();
            return (writer, output, parallelism) => new ThesisModelClient(connection, "", writer, profile, output, parallelism,
                gatewayKey: SecretStore.LoadGateway(gateway));
        }
        string key = apiKey.Text;
        var giga = selectedWriter.StartsWith(GigaChatClient.Prefix, StringComparison.Ordinal)
            ? new Lazy<GigaChatClient>(GigaChat) : null;
        return (writer, output, parallelism) => new ThesisModelClient(generationClient ?? http, key, writer, profile, output, parallelism, giga?.Value);
    }

    private HttpClient GatewayHttp() => thesisGatewayHttp ??=
        new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private GigaChatClient GigaChat() => gigaChatClient ??= new(http, SecretStore.LoadGigaChat());

    private void ConfigureThesisKey(string provider, Label? status = null)
    {
        using var dialog = new Form { Text = "Ключ " + provider, StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(510, 130), FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false };
        var key = new TextBox { UseSystemPasswordChar = true, Dock = DockStyle.Fill, AccessibleName = "Ключ авторизации " + provider };
        var save = new Button { Text = "Сохранить", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
        key.TextChanged += (_, _) => save.Enabled = !string.IsNullOrWhiteSpace(key.Text);
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel, save]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount=3 };
        layout.RowStyles.Add(new(SizeType.Absolute, 30));
        layout.RowStyles.Add(new(SizeType.Absolute, 34));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = $"Введите ключ API сервиса {provider}.", AutoSize = true }, 0, 0);
        layout.Controls.Add(key, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (provider == "GPT API")
            {
                SecretStore.Save(key.Text);
                apiKey.Text = key.Text;
            }
            else if (ThesisGateway.ForProvider(provider) is { } gateway) SecretStore.SaveGateway(gateway, key.Text);
            else
            {
                SecretStore.SaveGigaChat(key.Text);
                gigaChatClient = null;
            }
            thesisCatalogs.Remove(provider);
            ShowModel(CurrentThesisModel);
            (status ?? thesisConnection).Text = $"Ключ {provider} сохранён для текущего пользователя Windows.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { (status ?? thesisConnection).Text = "Не удалось сохранить ключ в защищённом хранилище Windows."; }
        finally { key.Clear(); }
    }

    // Открывает оригинал на месте, связанном с тезисом. Адрес берётся из того же документа, из которого
    // были подготовлены рабочие фрагменты.
    private void OpenThesisSource(int start, int end)
    {
        if (ThesisWorkspaceBusy) return;
        mainTabs.SelectedTab = preparationPage;
        preparationText.Select(start, end - start);
        preparationText.Focus();
        preparationText.ScrollToCaret();
    }
}
