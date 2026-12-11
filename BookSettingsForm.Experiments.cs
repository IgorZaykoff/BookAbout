// Связывает шесть этапов графовых тезисов с рабочей вкладкой. Доступность кнопок зависит от
// сохранённых исходных данных и текущего состояния операции.

namespace BookForm;

public partial class BookSettingsForm
{
    private CancellationTokenSource? experimentRun;
    // Кнопки этапов используют общую папку текущего графа. Изменение выбора и фоновое завершение должны
    // обновлять доступность дальнейших действий для одной книги.
    private void InitializeGraphTheses(Control host)
    {
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(4), ColumnCount = 1, RowCount = 6 };
        right.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int i = 0; i < 5; i++) right.RowStyles.Add(new(SizeType.AutoSize));
        right.RowStyles.Add(new(SizeType.Percent, 100));
        var stop = new Button { Text = "Остановить", AutoSize = true, Enabled = false };
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        options.Controls.AddRange([new Label { Text = "Целевой размер фрагмента, символов", AutoSize = true, Margin = new(0,7,3,0) },
            graphFragmentSize, stop]);
        var progress = new ProgressBar { Dock = DockStyle.Top, Height = 20 };
        var run = new Button { Text = "1. Сущности", AutoSize = true, Enabled = false };
        var graphRun = new Button { Text = "2. Граф зависимостей", AutoSize = true, Enabled = false };
        var structureRun = new Button { Text = "3. Формирование тезисов", AutoSize = true, Enabled = false };
        var planRun = new Button { Text = "4. Отбор и план", AutoSize = true, Enabled = false };
        var writeRun = new Button { Text = "5. Написание", AutoSize = true, Enabled = false };
        var reviewRun = new Button { Text = "6. Проверка и правка", AutoSize = true, Enabled = false };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var readExperiment = new Button { Text = "Читать результат", AutoSize = true, Enabled = false };
        var illustrations = new NumericUpDown { Minimum = 0, Maximum = 100, Value = 50, Width = 58, AccessibleName = "Доля дополнительных иллюстраций, %" };
        var illustrationLabel = new Label { Text = "Дополнительные иллюстрации, %", AutoSize = true, Margin = new(6, 8, 0, 0) };
        actions.Controls.AddRange([run, graphRun, structureRun, planRun, writeRun, reviewRun, readExperiment]);
        options.Controls.AddRange([illustrationLabel, illustrations]);
        var cost = new Label { Dock = DockStyle.Top, AutoSize = true };
        var status = new Label { Dock = DockStyle.Top, AutoSize = true };
        var grid = IndexGrid();
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.Columns.Add("name", "Сущность");
        grid.Columns.Add("kind", "Тип");
        grid.Columns.Add("importance", "Значимость");
        grid.Columns.Add("meaning", "Роль в тексте");
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        var graphGrid = IndexGrid();
        graphGrid.Dock = DockStyle.Fill;
        graphGrid.ReadOnly = true;
        graphGrid.AllowUserToAddRows = false;
        graphGrid.Columns.Add("step", "Шаг объяснения");
        graphGrid.Columns.Add("needs", "Связанный шаг");
        graphGrid.Columns.Add("relationship", "Связь");
        graphGrid.Columns.Add("reason", "Основание");
        graphGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        var results = new TabControl { Dock = DockStyle.Fill };
        desktopGraphTabs=results;desktopIllustrations=illustrations;
        results.TabPages.Add("Сущности");
        results.TabPages.Add("Граф зависимостей");
        results.TabPages[0].Controls.Add(grid);
        results.TabPages[1].Controls.Add(graphGrid);
        var selectionView = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false };
        var planView = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false };
        results.TabPages.Add("Структура тезисов");
        results.TabPages.Add("Отбор и план");
        var structureSources = AddReadingView(results.TabPages[2], selectionView);
        var planSources = AddReadingView(results.TabPages[3], planView);
        var draftView = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false };
        var reviewedView = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false };
        results.TabPages.Add("Черновик");
        results.TabPages.Add("Проверка и правка");
        var draftSources = AddReadingView(results.TabPages[4], draftView);
        var reviewedSources = AddReadingView(results.TabPages[5], reviewedView);
        Control[] controls = [options, actions, progress, status, cost, results];
        for (int i = 0; i < controls.Length; i++) right.Controls.Add(controls[i], 0, i);
        host.Controls.Add(right);

        ComboBox AddReadingView(TabPage page, RichTextBox prose)
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.RowStyles.Add(new(SizeType.Percent, 100));
            var source = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
                AccessibleName = "Перейти к источнику в оригинале" };
            source.Items.Add("Перейти к источнику в оригинале");
            source.SelectedIndex = 0;
            source.SelectionChangeCommitted += (_, _) =>
            {
                if (source.SelectedItem is not ExperimentSourceLink link) return;
                OpenThesisSource(link.Start, link.End);
            };
            layout.Controls.Add(source, 0, 0);
            layout.Controls.Add(prose, 0, 1);
            page.Controls.Add(layout);
            return source;
        }

        void PopulateSources(ComboBox control, ExperimentRetellingPlan.Section[] sections, ExperimentLeadIns.LeadIn[]? leadIns = null)
        {
            control.BeginUpdate();
            try
            {
                control.Items.Clear();
                control.Items.Add("Перейти к источнику в оригинале");
                var leads = (leadIns ?? []).ToDictionary(lead => lead.Thesis);
                foreach (var section in sections)
                {
                    control.Items.Add(new ExperimentSourceLink($"Часть {section.Number}. {section.Title} · оригинал", section.Start, section.End));
                    foreach (var group in section.Groups)
                        if (leads.TryGetValue(group.Thesis, out var lead))
                            control.Items.Add(new ExperimentSourceLink($"Часть {section.Number} · Подводка · {lead.Text}",
                                lead.Evidence.Start, lead.Evidence.End));
                    foreach (var item in section.Groups.SelectMany(g => g.Items))
                        for (int i = 0; i < item.Evidence.Length; i++)
                        {
                            var source = item.Evidence[i];
                            string label = ExperimentRetellingPlan.Label(item.Role);
                            control.Items.Add(new ExperimentSourceLink($"Часть {section.Number} · {label} · Источник {i + 1} · {item.Meaning}",
                                source.Start, source.End));
                        }
                }
                control.SelectedIndex = 0;
            }
            finally { control.EndUpdate(); }
        }

        static string Describe(ExperimentRetellingPlan.Section[] sections) =>
            string.Join("\n\n", sections.Select(section => $"{section.Number}. {section.Title}\n\n" +
                string.Join("\n\n", section.Groups.Select(group => string.Join("\n", group.Items.Select(item =>
                    ExperimentRetellingPlan.Label(item.Role) + ". " + item.Meaning
                    + (item.Additional ? " [Дополнительная иллюстрация]" : "")
                    + (string.IsNullOrWhiteSpace(item.Uncertainty) ? "" : " [На проверку. " + item.Uncertainty + "]")))))));

        string ModelKey() => UseWorkProfiles ? WorkModelSelection.Small : thesisChoices[(int)ThesisMethod.Graph].Key;
        BookWorkRoute GraphRoute() => preferFastGraph?BookWorkRoute.FastGraph:BookWorkRoute.FullGraph;
        bool GraphLuna() => UseWorkProfiles ? WorkSelection(GraphRoute()).UsesLuna(GraphRoute()) : ExperimentCost.IsLuna(ModelKey());
        string GraphBookDirectory(BookDocument book) => LibraryCatalog.BookExperimentsFolder(ResultStore.DefaultRoot, ResultStore.BookId(book));

        GraphThesisWorkflow.Options Options(BookDocument book, string text) => new(ResultStore.DefaultRoot, book, text,
            preparationShare.Value, (int)graphFragmentSize.Value, EmbeddingModel, ModelKey(),
            !UseWorkProfiles && thesisChoices[(int)ThesisMethod.Graph].Provider != "LM Studio", (int)illustrations.Value)
            {FastLocal=(UseWorkProfiles || thesisChoices[(int)ThesisMethod.Graph].Provider=="LM Studio") && preferFastGraph,
                ProfileKey=UseWorkProfiles?WorkSelection(GraphRoute()).Identity(GraphRoute()):"",
                UsesLuna=GraphLuna()};

        string? Folder(string? text = null)
        {
            text ??= preparationText.Text;
            return LoadedBook is { } book && !string.IsNullOrWhiteSpace(text)
                ? GraphThesisWorkflow.Folder(Options(book, text)) : null;
        }
        // Отчёт стадии учитывает сохранённый журнал этой книги. Текущие запросы и накопленная история
        // попадают в разные показатели интерфейса.
        void ShowCost(string? folder, bool luna, bool capture = false)
        {
            try
            {
                if (luna && capture && folder != null && Directory.Exists(folder)) ExperimentCost.CapturePrior(folder);
                cost.Text = luna ? ExperimentCost.ReadStageTotals(folder).Format() : ExperimentCost.FormatOther(folder, ModelKey(), thesisChoices[(int)ThesisMethod.Graph].Provider != "LM Studio");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { cost.Text = "Не удалось прочитать учёт затрат."; }
        }
        string? SavedGraph(string? folder) => GraphThesisWorkflow.SavedGraph(folder);

        void ShowEntities(ExperimentEntities.Result result)
        {
        grid.Rows.Clear();
        foreach (var entity in result.Entities)
            grid.Rows[grid.Rows.Add(entity.Name, entity.Kind, entity.Importance, entity.Meanings[0])].Tag = entity;
        }

        void ShowGraph(ExperimentDependencyGraph.Graph resultGraph)
        {
        graphGrid.Rows.Clear();
        var nodes = resultGraph.Nodes.ToDictionary(node => node.Id);
        var linked = new HashSet<string>();
        foreach (var edge in resultGraph.Edges)
        {
            linked.Add(edge.From);
            linked.Add(edge.Needs);
            graphGrid.Rows[graphGrid.Rows.Add(nodes[edge.From].Text, nodes[edge.Needs].Text,
                edge.Kind, edge.Reason)].Tag = edge.Evidence;
        }
        foreach (var node in resultGraph.Nodes.Where(node => !linked.Contains(node.Id)))
            graphGrid.Rows[graphGrid.Rows.Add(node.Text, "", node.Kind, "")].Tag = node.Evidence;
        }

        GraphReadTarget? readTarget = null;
        BookDocument? originalBook = null;
        string? originalText = null;
        string? loadedPreview = null;
        string? illustrationGraph = null;
        bool restoringIllustrations = false;
        // Пересчитываем доступность запуска и чтения после смены этапа. Источник истины здесь — фактически
        // сохранённые материалы выбранного графа.
        void RefreshRun()
        {
            run.Enabled = !ThesisWorkspaceBusy && !bookLoading && (UseWorkProfiles || thesisChoices[(int)ThesisMethod.Graph].Model.Length != 0)
                && LoadedBook != null && !string.IsNullOrWhiteSpace(preparationText.Text);
            string? folder = run.Enabled ? Folder() : null;
            graphRun.Enabled = folder != null && File.Exists(Path.Combine(folder, "entities.json"));
            structureRun.Enabled = planRun.Enabled = writeRun.Enabled = reviewRun.Enabled = readExperiment.Enabled = false;
            readTarget = null;
            try
            {
                string? graph = SavedGraph(folder);
                if (!ThesisWorkspaceBusy && illustrationGraph != graph)
                {
                    illustrationGraph = graph;
                    restoringIllustrations = true;
                    try
                    {
                        string? preference = graph == null ? null : ExperimentRetellingPlan.PreferencePath(graph);
                        if (File.Exists(preference)) illustrations.Value = Math.Clamp(ResultStore.Read<int>(preference!), 0, 100);
                    }
                    finally { restoringIllustrations = false; }
                }
                structureRun.Enabled = graph != null;
                // При возвращении на вкладку можно обнаружить готовый граф на диске. Показываем его в контексте выбранного плана.
                if (graph == null && graphRun.Enabled && mainTabs.SelectedTab == boundaryPage &&
                    CurrentThesisMethod == ThesisMethod.Graph && loadedPreview != folder)
                {
                    ShowEntities(ResultStore.Read<ExperimentEntities.Result>(Path.Combine(folder!, "entities.json")));
                    loadedPreview = folder;
                }
                if (graph != null)
                {
                    string structureFile = ExperimentRetellingPlan.StructurePath(graph);
                    string planFile = ExperimentRetellingPlan.PlanPath(graph, (int)illustrations.Value);
                    planRun.Enabled = GraphThesisWorkflow.PlanAvailable(structureFile);
                    writeRun.Enabled = planRun.Enabled && File.Exists(planFile);
                    reviewRun.Enabled = writeRun.Enabled && File.Exists(ExperimentRetellingText.DraftPath(planFile));
                    if (reviewRun.Enabled && File.Exists(ExperimentRetellingText.AcceptedPath(planFile)))
                    {
                        var review = ResultStore.Read<ExperimentRetellingText.Review>(ExperimentRetellingText.AcceptedPath(planFile));
                        if (review.Passed && !ExperimentLeadIns.NeedsUpdate(review))
                            readTarget = new(planFile, preparationText.Text, false);
                    }
                    if (mainTabs.SelectedTab == boundaryPage && CurrentThesisMethod == ThesisMethod.Graph && loadedPreview != planFile)
                    {
                        RestorePreview(folder!, graph, structureFile, planFile);
                        loadedPreview = planFile;
                    }
                }
                // Возможность читать результат восстанавливается отдельно от таблицы промежуточного графа.
                if (readTarget == null && folder != null && mainTabs.SelectedTab == boundaryPage && CurrentThesisMethod == ThesisMethod.Graph)
                    readTarget = ReadOriginalEdition(folder);
                readExperiment.Text = readTarget is { OriginalEdition: true } ? "Читать результат по исходной редакции" : "Читать результат";
                readExperiment.Enabled = readTarget != null && !openingReader;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { status.Text = "Не удалось прочитать результаты тезисов. " + error.Message; }
            if (!ThesisWorkspaceBusy && mainTabs.SelectedTab == boundaryPage && CurrentThesisMethod == ThesisMethod.Graph)
            {
                ShowCost(folder, GraphLuna(), capture: true);
                if (status.Text.Length == 0 || status.Text.StartsWith("Выполняйте этапы", StringComparison.Ordinal))
                    status.Text = readTarget is { OriginalEdition: true } ? "Доступен готовый результат по исходной редакции. Этапы ниже относятся к текущему тексту." :
                        readExperiment.Enabled ? "Результат сохранён. Его можно открыть в ридере." :
                        reviewRun.Enabled ? "Черновик сохранён. Можно запустить проверку." :
                        "Выполняйте этапы по порядку. Доступные этапы определяются по сохранённой работе.";
            }
        }

        GraphReadTarget? ReadOriginalEdition(string currentFolder)
        {
            if (LoadedBook is not { } book || !Directory.Exists(GraphBookDirectory(book))) return null;
            if (originalBook != book)
            {
                using var original = new RichTextBox { MaxLength = int.MaxValue };
                BookRichText.Render(original, book);
                originalText = original.Text;
                originalBook = book;
            }
            string? folder = Folder(originalText);
            if (folder == currentFolder || SavedGraph(folder) is not { } graph) return null;
            string preference = ExperimentRetellingPlan.PreferencePath(graph);
            int share = File.Exists(preference) ? ResultStore.Read<int>(preference) : (int)illustrations.Value;
            string plan = ExperimentRetellingPlan.PlanPath(graph, share);
            string accepted = ExperimentRetellingText.AcceptedPath(plan);
            if (!File.Exists(plan) || !File.Exists(accepted)) return null;
            var review = ResultStore.Read<ExperimentRetellingText.Review>(accepted);
            return review.Passed && !ExperimentLeadIns.NeedsUpdate(review) ? new(plan, originalText!, true) : null;
        }

        void RestorePreview(string folder, string graph, string structureFile, string planFile)
        {
            ShowEntities(ResultStore.Read<ExperimentEntities.Result>(Path.Combine(folder, "entities.json")));
            ShowGraph(ResultStore.Read<ExperimentDependencyGraph.Graph>(graph));
            results.SelectedIndex = 1;
            if (File.Exists(structureFile))
            {
                var structure = ResultStore.Read<ExperimentRetellingPlan.Structure>(structureFile);
                selectionView.Text = Describe(structure.Sections);
                PopulateSources(structureSources, structure.Sections);
                results.SelectedIndex = 2;
            }
            if (!File.Exists(planFile)) return;
            var plan = ResultStore.Read<ExperimentRetellingPlan.Plan>(planFile);
            planView.Text = Describe(plan.Sections);
            PopulateSources(planSources, plan.Sections);
            results.SelectedIndex = 3;
            string draftFile = ExperimentRetellingText.DraftPath(planFile);
            if (File.Exists(draftFile))
            {
                var draft = ResultStore.Read<ExperimentRetellingText.Draft>(draftFile);
                draftView.Text = ExperimentRetellingText.Format(plan, draft.Parts);
                PopulateSources(draftSources, plan.Sections);
                results.SelectedIndex = 4;
            }
            string accepted = ExperimentRetellingText.AcceptedPath(planFile);
            string reviewFile = File.Exists(accepted) ? accepted : ExperimentRetellingText.ReviewPath(planFile);
            if (!File.Exists(reviewFile)) return;
            var review = ResultStore.Read<ExperimentRetellingText.Review>(reviewFile);
            string prose = ExperimentRetellingText.Format(plan, review.Parts, review.LeadIns);
            reviewedView.Text = review.Passed ? prose : string.Join(Environment.NewLine,
                review.Issues.Select(issue => issue.Id + " · " + issue.Reason)) + "\n\n" + prose;
            PopulateSources(reviewedSources, plan.Sections, review.LeadIns);
            results.SelectedIndex = 5;
        }

        void Invalidate()
        {
            if (experimentRun == null)
            {
                grid.Rows.Clear();
                graphGrid.Rows.Clear();
                ClearRetellingViews();
                progress.Value = 0;
                status.Text = "";
            }
            RefreshRun();
        }
        void ClearRetellingViews()
        {
            loadedPreview = null;
            selectionView.Clear();
            planView.Clear();
            draftView.Clear();
            reviewedView.Clear();
            foreach (var source in new[] { structureSources, planSources, draftSources, reviewedSources })
            {
                while (source.Items.Count > 1) source.Items.RemoveAt(source.Items.Count - 1);
                source.SelectedIndex = 0;
            }
        }

        illustrations.ValueChanged += (_, _) =>
        {
            if (restoringIllustrations) return;
            ClearRetellingViews();
            if (illustrationGraph != null)
                try { ResultStore.Write(ExperimentRetellingPlan.PreferencePath(illustrationGraph), (int)illustrations.Value); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { status.Text = "Не удалось сохранить долю иллюстраций. " + error.Message; }
            RefreshRun();
        };
        preparationText.TextChanged += (_, _) => Invalidate();
        preparationShare.ValueChanged += (_, _) => Invalidate();
        ThesisSelectionChanged += Invalidate;

        graphFragmentSize.ValueChanged += (_, _) => {Invalidate();UpdateThesisWorkspace();};
        mainTabs.SelectedIndexChanged += (_, _) => RefreshRun();
        browse.EnabledChanged += (_, _) => RefreshRun();
        grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || grid.Rows[e.RowIndex].Tag is not ExperimentEntities.Entity entity) return;
            var mention = entity.Mentions[0];
            OpenThesisSource(mention.Start, mention.End);
        };
        graphGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || graphGrid.Rows[e.RowIndex].Tag is not ExperimentEntities.Mention mention) return;
            OpenThesisSource(mention.Start, mention.End);
        };
        readExperiment.Click += async (_, _) =>
        {
            if (!readExperiment.Enabled || openingReader || LoadedBook is not { } book || readTarget is not { } target) return;
            string planFile = target.Plan;
            string edited = target.Text;
            string? folder = Folder();
            int illustrationShare = (int)illustrations.Value;
            openingReader = true;
            readExperiment.Enabled = false;
            RetellsMello.Fb2Reader.TwoPages.MainWindow? window = null;
            try
            {
                var package = await Task.Run(() =>
                {
                    var plan = ResultStore.Read<ExperimentRetellingPlan.Plan>(planFile);
                    var review = ResultStore.Read<ExperimentRetellingText.Review>(ExperimentRetellingText.AcceptedPath(planFile));
                    string bookFolder = Path.Combine(ResultStore.DefaultRoot, "books", ResultStore.BookId(book));
                    return ExperimentReaderPackage.Create(bookFolder, book, edited, plan, review);
                }, lifetime.Token);
                if (IsDisposed || Disposing) return;
                await InvokeAsync(() =>
                {
                    if (LoadedBook != book || Folder() != folder || (int)illustrations.Value != illustrationShare ||
                        CurrentThesisMethod != ThesisMethod.Graph) return;
                    window = new RetellsMello.Fb2Reader.TwoPages.MainWindow(false);
                    new System.Windows.Interop.WindowInteropHelper(window) { Owner = Handle };
                    System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(window);
                    var area = Screen.FromControl(this).WorkingArea;
                    window.Width = Math.Min(1600, area.Width);
                    window.Height = Math.Min(1000, area.Height);
                    var reader = window;
                    readerWindows.Add(reader);
                    reader.Closed += (_, _) => readerWindows.Remove(reader);
                    reader.Show();
                    if (!reader.OpenTracePackage(package.OriginalPath, package.RetellingPath, package.ManifestPath, showError: false))
                        throw new InvalidDataException(reader.LastOpenError ?? "Не удалось связать оригинал и пересказ.");
                }, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!IsDisposed && !Disposing)
                    await InvokeAsync(() =>
                    {
                        window?.Close();
                        status.Text = "Не удалось открыть результат. " + AppLog.Redact(error.Message);
                    });
                AppLog.Write("experiment.result.open.failed", error: error);
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                    await InvokeAsync(() =>
                    {
                        openingReader = false;
                        RefreshRun();
                    });
            }
        };
        refreshGraphActions = RefreshRun;
        processGraph = ProcessGraph;
        graphIllustrationShare = () => (int)illustrations.Value;
        graphAttemptStatus = () => status.Text;
        captureGraphPackage = CaptureGraphPackage;
        stop.Click += (_, _) => (thesisBatchRun ?? experimentRun)?.Cancel();
        run.Click += async (_, _) => await ManualStage(1, "Сущности");
        graphRun.Click += async (_, _) => await ManualStage(2, "Граф зависимостей");
        structureRun.Click += async (_, _) => await ManualStage(3, "Структура тезисов");
        planRun.Click += async (_, _) => await ManualStage(4, "Смысловой план");
        writeRun.Click += async (_, _) => await ManualStage(5, "Написание");
        reviewRun.Click += async (_, _) => await ManualStage(6, "Проверка и правка");

        Task ManualStage(int stage, string step) => RunManualThesisStage(stage, step, () => Execute(stage),
            () => status.Text, (int)illustrations.Value, stage == 6 ? CaptureGraphPackage : null);

        Func<ReaderPackage?>? CaptureGraphPackage() => LoadedBook is { } book
            ? GraphThesisWorkflow.CapturePackage(Options(book, preparationText.Text)) : null;

        Task<bool> ProcessGraph(CancellationToken batch) => Execute(null, batch);

        // Один обработчик обслуживает отдельную кнопку стадии и пакетный запуск. Переданный токен позволяет
        // дочерней стадии работать в составе своего пакета.
        async Task<bool> Execute(int? manualStage, CancellationToken batch = default)
        {
            Button[] buttons = [run, graphRun, structureRun, planRun, writeRun, reviewRun];
            if (ThesisStageBusy(batch) || batch.IsCancellationRequested || LoadedBook is not { } book ||
                manualStage is int number && !buttons[number - 1].Enabled) return false;
            var options = Options(book, preparationText.Text);
            string folder = GraphThesisWorkflow.Folder(options);
            bool luna = GraphLuna();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, batch);
            experimentRun = cancel;
            UpdateThesisWorkspace();
            stop.Enabled = true;

            graphFragmentSize.Enabled = run.Enabled = graphRun.Enabled = structureRun.Enabled =
                planRun.Enabled = writeRun.Enabled = reviewRun.Enabled = illustrations.Enabled = readExperiment.Enabled = false;
            browse.Enabled = preparationText.Enabled = preparationShare.Enabled = false;
            progress.Value = 0;
            progress.Style = ProgressBarStyle.Marquee;
            var open = CaptureThesisModel(options.Model);

            // Dispatch synchronously on this context so a stage result is displayed after its last progress update.
            var context = SynchronizationContext.Current!;
            ExperimentCost.StageTotals? liveTotals = null;
            void UpdateCharge(TokenCharge charge) => context.Send(_ =>
            {
                if (experimentRun != cancel || IsDisposed || liveTotals == null) return;
                liveTotals.Include(charge);
                cost.Text = liveTotals.Format();
            }, null);
            var workflow = new GraphThesisWorkflow(options, ResolveThesisWriter,
                (writer, output) => open(writer, output, null), new ModelCatalog(http).LmStudio, UpdateCharge);
            GraphThesisWorkflow.Stage? displayedStage = null;
            var updates = new NonfictionWork.Progress<GraphThesisWorkflow.Update>(update => context.Send(_ =>
            {
                if (IsDisposed || experimentRun != cancel) return;
                if (update.Writer != null) resolvedAttemptWriter = update.Writer;
                string title = GraphStageName((int)update.Stage);
                string unit = update.Stage switch
                {
                    GraphThesisWorkflow.Stage.Writing or GraphThesisWorkflow.Stage.Review => "разделов",
                    GraphThesisWorkflow.Stage.Plan => "действий",
                    _ => "частей"
                };
                melloMeter?.Report(title, update.Message, update.Done, update.Total, unit);
                if (update.Finished) melloMeter?.Finish(title, update.Reused);
                status.Text = update.Message;
                if (update.Done is int done && update.Total is int total)
                {
                    progress.Style = ProgressBarStyle.Blocks;
                    progress.Maximum = total;
                    progress.Value = Math.Clamp(done, 0, total);
                }
                else if (displayedStage != update.Stage) progress.Style = ProgressBarStyle.Marquee;
                displayedStage = update.Stage;
            }, null));
            var outcomes = new NonfictionWork.Progress<GraphThesisWorkflow.Result>(result => context.Send(_ => Display(result), null));

            try
            {
                if (luna)
                {
                    if (Directory.Exists(folder)) ExperimentCost.CapturePrior(folder);
                    liveTotals = ExperimentCost.ReadStageTotals(folder);
                    cost.Text = liveTotals.Format();
                }
                if (manualStage is not int stage)
                    return await Task.Run(() => workflow.Run(updates, outcomes, cancel.Token), cancel.Token);
                var result = await Task.Run(() => workflow.RunStep((GraphThesisWorkflow.Stage)stage, updates, cancel.Token), cancel.Token);
                Display(result);
                return result.Passed;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            { if (!IsDisposed) status.Text = "Обработка остановлена. Выполненные части сохранены."; }
            catch (Exception error)
            {
                if (!IsDisposed) status.Text = "Операция прервана. " + AppLog.Redact(error.Message);
                MelloMeter.NoteFailure(error);
                AppLog.Write("experiment.stage.failed", new { stage = manualStage }, error);
            }
            finally
            {
                experimentRun = null;
                if (!IsDisposed)
                {
                    progress.Style = ProgressBarStyle.Blocks;
                    ShowCost(folder, luna);
                    stop.Enabled = false;

                    graphFragmentSize.Enabled = illustrations.Enabled = true;
                    browse.Enabled = preparationText.Enabled = preparationShare.Enabled = true;
                    UpdateThesisWorkspace();
                    RefreshRun();
                }
            }
            return false;

            void Display(GraphThesisWorkflow.Result result)
            {
                if (IsDisposed || experimentRun != cancel) return;
                results.SelectedIndex = (int)result.Stage - 1;
                DisplayContents(result);
                status.Text = result.Message;
                ShowCost(folder, luna);
            }

            void DisplayContents(GraphThesisWorkflow.Result result)
            {
                if (result.Entities is { } registry) ShowEntities(registry);
                if (result.Graph is { } graph) ShowGraph(graph);
                if (result.Structure is { } structure)
                {
                    selectionView.Text = Describe(structure.Sections);
                    PopulateSources(structureSources, structure.Sections);
                }
                if (result.Plan is not { } plan) return;
                if (result.Draft is { } draft)
                {
                    draftView.Text = ExperimentRetellingText.Format(plan, draft.Parts);
                    PopulateSources(draftSources, plan.Sections);
                }
                else if (result.Review is { } review)
                {
                    string prose = ExperimentRetellingText.Format(plan, review.Parts, review.LeadIns);
                    reviewedView.Text = review.Passed ? prose : string.Join(Environment.NewLine,
                        review.Issues.Select(issue => issue.Id + " · " + issue.Reason)) + "\n\n" + prose;
                    PopulateSources(reviewedSources, plan.Sections, review.LeadIns);
                }
                else
                {
                    planView.Text = $"Дополнительных иллюстраций сохранено: {plan.IncludedOptional} из {plan.OptionalCount}.\n\n"
                        + Describe(plan.Sections);
                    PopulateSources(planSources, plan.Sections);
                    progress.Maximum = progress.Value = 1;
                }
            }
        }
    }

    private sealed record GraphReadTarget(string Plan, string Text, bool OriginalEdition);

    private sealed record ExperimentSourceLink(string Label, int Start, int End)
    {
        public override string ToString() => Label;
    }

}
