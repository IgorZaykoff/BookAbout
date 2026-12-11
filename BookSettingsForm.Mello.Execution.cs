// Фиксирует выбранный пользователем маршрут как параметры запуска. По ним восстанавливаются рабочая
// вкладка, этапы выполнения и показ результата.

using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private MelloRecipe Recipe()
    {
        var v = desktop!; bool fiction = v.Kind == "fiction", thesis = v.Kind == "theses";
        var route = fiction ? FictionWorkRoute : ThesisWorkRoute;
        var selection = WorkSelection(route);
        return new(TextIndex.For(LoadedBook!).BookId, v.Kind, fiction ? retellingMethod.SelectedIndex : thesisMethod.SelectedIndex,
            RetellingMode, thesis ? FastRoute : null, (int)selection.Profile, selection.PaidLimit,
            v.Kind == "about" ? QuickAboutSelection.Writer : "", thesis ? preparationShare.Value : 100,
            thesis ? (int)(CurrentThesisMethod == ThesisMethod.Graph ? graphFragmentSize.Value : fragmentSize.Value) : 0,
            thesis && CurrentThesisMethod == ThesisMethod.Graph ? graphIllustrationShare?.Invoke() ?? 50 : 0,
            thesis ? ResultStore.Hash(preparationText.Text) : "", fiction || thesis ? selection.OverridesFor(route) : null);
    }

    // Восстанавливает параметры маршрута из записанного запуска. Это сохраняет смысл кнопки продолжения
    // после переключения профиля или экрана.
    private async Task<bool> ApplyRecipe(MelloRecipe r)
    {
        var v = desktop!;
        if (LoadedBook == null || TextIndex.For(LoadedBook).BookId != r.BookId || v.Book?.Id != r.BookId) return false;
        if (r.Kind is not ("fiction" or "theses" or "about") || !Enum.IsDefined((WorkModelProfile)r.Profile)) return false;
        var page = r.Kind == "fiction" ? workPage : r.Kind == "theses" ? boundaryPage : quickAboutPage;
        mainTabs.SelectedTab = page; if (mainTabs.SelectedTab != page) return false;
        v.Navigate("work", r.Kind);
        switch (r.Kind)
        {
            case "fiction":
                retellingMethod.SelectedIndex = r.Method;
                fictionMode.SelectedItem = fictionMode.Items.Cast<RetellingOption>().FirstOrDefault(o => o.Id == r.Mode);
                break;
            case "theses":
                if (ResultStore.Hash(preparationText.Text) != r.Edition)
                { v.Inform("Рабочая редакция изменилась. Выберите параметры для текущего текста."); PaintWork(); return false; }
                thesisMethod.SelectedIndex = r.Method; thesisRoute.CheckState = r.Fast == true ? CheckState.Checked : CheckState.Unchecked;
                preparationShare.Value = Math.Clamp(r.Share, 1, 100);
                (CurrentThesisMethod == ThesisMethod.Graph ? graphFragmentSize : fragmentSize).Value = Math.Clamp(r.FragmentSize, 100, 1000000);
                if (CurrentThesisMethod == ThesisMethod.Graph && desktopIllustrations != null) desktopIllustrations.Value = Math.Clamp(r.Illustrations, 0, 100);
                break;
            case "about":
                var model = quickAboutProvider.Items.Cast<QuickAboutModel>().FirstOrDefault(x => x.Writer == r.Writer);
                if (model == null) { v.Inform("Выберите доступную модель для обзора."); PaintWork(); return false; }
                quickAboutProvider.SelectedItem = model; break;
        }
        if (r.Kind != "about")
        {
            var route = r.Kind == "fiction" ? FictionWorkRoute : ThesisWorkRoute;
            var selection = WorkSelection(route) with { Profile = (WorkModelProfile)r.Profile, PaidLimit = Math.Clamp(r.Limit, 1, 50000) };
            SetWorkSelection(route, selection.WithOverrides(route, r.ModelOverrides));
        }
        await ViewRestoration;
        if (r.Kind == "fiction" && !DesktopFictionReady()) await RestoreSceneResult();
        PaintWork(); return true;
    }

    private static IEnumerable<string> PlannedRunStages(MelloRecipe recipe) => recipe.Kind switch
    {
        "about" => ["Быстрый обзор"],
        "theses" when recipe.Method == (int)ThesisMethod.Graph => GraphStageNames,
        "theses" when recipe.Fast == true => ["Конспект по фрагментам", "Сборка и ссылки"],
        "theses" => ["Границы фрагментов", "Черновик тезисов", "Проверка тезисов", "Литературная редактура"],
        "fiction" => SceneRetelling.ProgressStages(recipe.Profile == (int)WorkModelProfile.Quality),
        _ => []
    };

    // Передаёт выбранной операции параметры рабочего экрана. Состояние выполнения отражает тот же запуск,
    // который затем будет показан в отчёте.
    private async Task StartDesktopRun()
    {
        var v = desktop!;
        if (DesktopBusy || LoadedBook == null || v.Kind == "theses" && !ThesisRouteSelected) return;
        if (v.Kind == "fiction" && DesktopFictionReady())
        {
            var variant = DesktopResult(Recipe());
            if (variant != null && v.Book is { } book) { await OpenReaderAsync(book, variant); v.Inform(libraryStatus.Text); return; }
        }
        desktopLaunching = true; desktopStopping = false; melloThesisSucceeded = false; melloThesisResult = null;
        var recipe = Recipe();
        int source = recipe.Kind == "theses"
            ? FragmentBoundaries.Scope(preparationText.Text, recipe.Share).Sum(r => r.End - r.Start)
            : LoadedBook.Text.Length;
        using var meter = new MelloMeter(recipe, source, PlannedRunStages(recipe));
        melloMeter = meter;
        var previousVariant = v.Version?.Id;
        string message = ""; bool success = false;
        try
        {
            v.Navigate("run"); SaveDesktopRun(meter.Snapshot()); PaintRun(meter.Snapshot());
            var restartProgress = new Dictionary<string, int>();
            while (true)
            {
                meter.AttemptFailure = null;
                try
                {
                    switch (recipe.Kind)
                    {
                        case "fiction": await RunBookPipeline(); success = PipelineSucceeded; message = chunkStatus.Text; break;
                        case "theses":
                            await ProcessThesisText(); success = melloThesisSucceeded;
                            message = thesisConnection.Text.Contains("прерван", StringComparison.OrdinalIgnoreCase) ? thesisConnection.Text :
                                CurrentThesisMethod == ThesisMethod.Graph ? graphAttemptStatus?.Invoke() ?? thesisConnection.Text : DigestRoute ? digestStatus.Text : seamStatus.Text; break;
                        case "about": meter.Report("Быстрый обзор", "Готовлю обзор книги", unit: "%"); await CreateQuickAbout(); success = PipelineSucceeded; message = quickAboutStatus.Text; break;
                    }
                }
                catch (Exception error)
                {
                    meter.AttemptFailure = error;
                    message = AppLog.Redact(error.GetBaseException().Message);
                    AppLog.Write("desktop.run.failed", error: error);
                }
                if (success || desktopStopping || lifetime.IsCancellationRequested || IsDisposed) break;
                var failure = meter.Snapshot();
                string stage = failure.ActiveStage ?? "";
                var localLimit = meter.AttemptFailure?.GetBaseException() as GenerationInterruptedException;
                bool restart = localLimit is { IsLocalLimit: true } && failure.Done > restartProgress.GetValueOrDefault(stage, -1);
                AppLog.Write("desktop.run.interrupted", new { Run = failure.Id, Book = recipe.BookId, Stage = stage,
                    failure.Done, Reason = localLimit?.Reason, Restart = restart, Message = AppLog.Redact(message) });
                if (!restart) break;
                restartProgress[stage] = failure.Done;
                meter.AutomaticRestarts++;
                meter.Detail("Локальная модель достигла лимита. Продолжаю с последней сохранённой части.");
                var resumed = meter.Snapshot();
                SaveDesktopRun(resumed);
                if (v.Page == "run") PaintRun(resumed);
                await Task.Delay(500);
                if (desktopStopping || lifetime.IsCancellationRequested || IsDisposed) break;
            }
        }
        finally
        {
            if(success && recipe.Kind == "fiction" && retellingResult?.Integrity is {} integrity)
                message = string.Join("\n", new[] { message }.Concat(integrity.Checks
                    .Where(c => c.Kind is "model-sample" or "actor-attribution").Select(c => c.Summary)));
            var snapshot = meter.Snapshot(success ? "Готов" : desktopStopping ? "Остановлено" : "Прервано", message);
            melloMeter = null; desktopLaunching = false; desktopStopping = false;
            desktopRun = snapshot; SaveDesktopRun(snapshot);
            if (!IsDisposed)
            {
                try
                {
                    await RefreshShelf(v.Book?.Id, previousVariant);
                    var result = success ? DesktopResult(recipe) : null;
                    desktopRun = snapshot with { Variant = result?.Id }; SaveDesktopRun(desktopRun);
                    if (v.Book?.Id == recipe.BookId) await v.LoadHistory(ResultStore.DefaultRoot);
                    if (v.Page == "run") PaintRun(desktopRun);
                    if (v.Page == "work") PaintWork();
                }
                catch (Exception e) { DesktopError(e); }
            }
        }
    }
    private LibraryVariant? DesktopResult(MelloRecipe recipe)
    {
        var candidates = shelfIndex.Variants.Where(x => x.BookId == recipe.BookId && x.ResultFile.Length > 0 && x.Status == "Готов" && x.Method != ReaderEditions.Method).OrderByDescending(x => x.UpdatedUtc);
        if (recipe.Kind == "theses") return candidates.FirstOrDefault(x => x.Id == melloThesisResult);
        if (recipe.Kind == "about") return candidates.FirstOrDefault(x => x.Mode == QuickAbout.Mode && x.Stages.Any(s =>
            s.Model == QuickAboutSelection.Writer || s.Model == QuickAboutSelection.Identity || s.Model == StageModels.Luna && QuickAboutSelection.Cloud))
            ?? candidates.FirstOrDefault(x => x.Mode == QuickAbout.Mode && x.UpdatedUtc >= desktopRun?.Started.UtcDateTime);
        return candidates.FirstOrDefault(x => x.Mode == recipe.Mode && retellingFolder != null &&
            string.Equals(LibraryCatalog.Resolve(ResultStore.DefaultRoot, x.RunFolder), retellingFolder, StringComparison.OrdinalIgnoreCase));
    }
    private void StopDesktop()
    {
        if (!DesktopBusy) return;
        desktopStopping = true; pipelineStopRequested = true;
        thesisBatchRun?.Cancel(); seamRun?.Cancel(); experimentRun?.Cancel(); quickAboutRun?.Cancel(); chunkCancellation?.Cancel();
        desktop?.Inform("Останавливаю обработку. Выполненные этапы сохраняются.");
    }
    private void SaveDesktopRun(MelloRun run)
    {
        try { MelloRunHistory.Save(ResultStore.DefaultRoot, run); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { DesktopError(e); }
    }
    private static string Money(decimal usd, bool incomplete = false) =>
        (incomplete ? "от " : "") + "$" + usd.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);

    private static string ResultKind(LibraryVariant? v) => v?.Mode == QuickAbout.Mode ? "about" : v != null && (LibraryCatalog.IsThesisAttempt(v) || v.Mode is "workspace-theses" or Nonfiction.Mode or ThesisEdition.Mode) ? "theses" : "fiction";

    private void ReportHeader(LibraryBook? book, string kind, string state, string description)
    {
        var v = desktop!;
        string noun = kind == "about" ? "обзор" : kind == "theses" ? "тезисы" : "пересказ";
        v.RunHeading.Text = kind == "about" ? "Ход обзора" : kind == "theses" ? "Ход формирования тезисов" : "Ход пересказа";
        v.RunSubhead.Text = description;
        v.RunBook.Text = book == null ? "" : book.Title + "    /    " + book.Author;
        v.RunCover.Source = book == null ? null : shelfCovers.GetValueOrDefault(book.Id)?.Cover;
        v.RunState.Text = state switch { "Готов" => "✓   Завершено", "Остановлено" => "Ⅱ   Остановлено пользователем", "Прервано" => "△   Прервано", "Выполняется" => "◷   Выполняется", _ => state };
        v.RunState.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, state is "Готов" or "Выполняется" ? "StatusLight" : "StatusWarning");
        v.RunTitle.Text = state == "Готов" ? (kind == "about" ? "Обзор готов к чтению" : kind == "theses" ? "Тезисы готовы к чтению" : "Пересказ готов к чтению") : state;
        v.RunRead.Content = "Читать " + noun;
        v.CostLabel.Text = kind == "about" ? "УЧТЕНО ЗА ЭТОТ ОБЗОР" : kind == "theses" ? "УЧТЕНО ЗА ЭТИ ТЕЗИСЫ" : "УЧТЕНО ЗА ЭТОТ ПЕРЕСКАЗ";
        v.BookSpendLabel.Text = kind == "fiction" ? "По книге · худ. пересказы" : "По книге · Luna";
    }
    private void SetRunMetrics(decimal? money, int? missing, TimeSpan? elapsed, int? paid, int? local = null)
    {
        var v = desktop!;
        v.RunMoney.Text = money.HasValue ? Money(money.Value, missing > 0) : "—";
        v.RunElapsed.Text = elapsed.HasValue ? MelloWorkspace.ClockTime(TimeSpan.FromSeconds(Math.Round(elapsed.Value.TotalSeconds))) : "—";
        v.RequestsLabel.Text = "ЗАПРОСЫ LUNA"; v.RunCount.Text = paid?.ToString() ?? "—";
        v.LocalCount.Text = local > 0 ? "Локальных запросов · " + local : ""; v.LocalCount.Visibility = MelloWorkspace.Show(local > 0);
        v.PriceNote.Text = money == null ? "Стоимость при создании не записана." : missing > 0 ? $"Обращений без цены — {missing}. Показана подтверждённая сумма." : "";
        v.PriceNoteBox.Visibility = MelloWorkspace.Show(v.PriceNote.Text.Length > 0);
    }
    private bool desktopIncludesTerra;
    // Сумма по книге живёт дольше текущего запуска. При обновлении экрана она берётся по идентичности
    // книги и типу работы.
    private void SetBookTotal(LunaSpend? total, bool includesTerra)
    {
        var v = desktop!;
        v.BookSpend.Text = total == null ? "—" : Money(total.Usd, total.Unknown > 0);
        v.BookSpendNote.Text = includesTerra ? "С учётом прежних расходов на Terra." : "Все учтённые запуски по книге.";
        v.SpendFooter.Visibility = MelloWorkspace.Show(total != null);
    }
    private void PaintRun(MelloRun run)
    {
        var v = desktop!; bool active = melloMeter != null;
        var book = shelfIndex.Books.FirstOrDefault(x => x.Id == run.Recipe.BookId);
        string kind = run.Recipe.Kind;
        string method = kind == "fiction" ? (run.Recipe.Method == 0 ? SceneRetelling.CompactLabel : "Отбор по значимости") :
            kind == "about" ? "Быстрый обзор" : run.Recipe.Method == (int)ThesisMethod.Graph ? "Тезисы по графу" : "Тезисы по фрагментам";
        string description = kind == "about" ? method : string.Join(" · ", method, kind == "fiction" ? RetellingProtocol.Label(run.Recipe.Mode) : run.Recipe.Fast == true ? "Ускоренный вариант" : "Полный маршрут", "профиль «" + WorkProfileLabels[run.Recipe.Profile] + "»");
        ReportHeader(book, kind, run.State, description);
        if (active) v.RunTitle.Text = desktopStopping ? "Останавливаю обработку" : run.ActiveStage ?? run.State;
        var current = run.Stages.FirstOrDefault(s => s.Title == run.ActiveStage);
        int pending = run.Stages.Count(s => s.Status == "Ожидает");
        int finished = run.Stages.Count(s => s.Status is "Готов" or "Из сохранённого");
        v.RunUnits.Text = run.Total > 0 ? $"{(double)run.Done / run.Total:P0} текущего этапа" : "";
        v.ProgressText.Text = string.Join("\n", new[] { WorkUnits(run.Done, run.Total, current?.Unit), run.Message }.Where(s => s.Length > 0));
        v.Progress.IsIndeterminate = active && run.Total <= 0; v.Progress.Maximum = Math.Max(1, run.Total);
        v.Progress.Value = run.State == "Готов" ? v.Progress.Maximum : Math.Clamp(run.Done, 0, v.Progress.Maximum);
        int? output = run.Stages.LastOrDefault(s => s.OutputCharacters.HasValue)?.OutputCharacters;
        var volume = new List<string>();
        if (run.SourceCharacters > 0) volume.Add($"Объём исходника {run.SourceCharacters:N0} зн.");
        if (current?.InputCharacters is int input && current.CoveredCharacters is int covered)
            volume.Add($"На этапе обработано {covered:N0} из {input:N0} зн. · осталось {Math.Max(0, input - covered):N0} зн.");
        if (output.HasValue) volume.Add($"Текст результата {output.Value:N0} зн.");
        v.RunVolume.Text = string.Join(" · ", volume);
        v.RunVolume.Visibility = MelloWorkspace.Show(volume.Count > 0);
        var requests = run.RequestsInFlight ?? [];
        v.LiveRequests.Text = requests.Length > 0
            ? $"У моделей сейчас {requests.Length:N0} {RequestNoun(requests.Length)}\n" +
                string.Join("\n", requests.Select(r => $"{(r.Model == StageModels.Luna ? "Luna" : r.Model)} · {r.Operation} · {StageTime(r.Seconds)} · " +
                    (r.Characters == 0 ? "жду начало ответа" : $"{r.Characters:N0} знаков ответа")))
            : "";
        v.LiveRequestsBox.Visibility = MelloWorkspace.Show(requests.Length > 0);
        v.StageList.ItemsSource = run.Stages.Select(s =>
        {
            string status = !active && s.Seconds > 0 && s.Status == "Ожидает"
                ? s.Title == run.ActiveStage && run.State != "Готов" ? run.State : "Готов" : s.Status;
            var details = new[] { status, WorkUnits(s.Done, s.Total, s.Unit), s.RemainingSeconds is double eta ? $"ещё ≈ {StageTime(eta)}" : "" };
            return new HistoricalRow(s.Title, status == "Ожидает" ? "—" : StageTime(s.Seconds),
                status == "Ожидает" ? "—" : s.Requests.ToString(), status == "Ожидает" ? "—" : s.Money,
                status is "Готов" or "Из сохранённого" ? "\uE73E" : status == "Ожидает" ? "\uE916" : "\uE823",
                string.Join(" · ", details.Where(s => s.Length > 0)));
        }).ToArray();
        int paid = run.Stages.Sum(s => s.PaidRequests);
        SetRunMetrics(run.Stages.Sum(s => s.Dollars), run.Stages.Sum(s => s.Unpriced), run.Updated - run.Started, paid, run.Stages.Sum(s => s.Requests) - paid);
        if (active) SetBookTotal(kind == "fiction" ? desktopFictionTotal : desktopLunaTotal, kind == "fiction" && desktopIncludesTerra);
        v.RunDiagnostics.Text = run.Message;
        string estimate = active
            ? $"Этапов готово {finished:N0} · впереди {pending:N0}\n" +
                (current?.RemainingSeconds is double seconds ? $"Текущий этап · ещё ≈ {StageTime(seconds)}" :
                 run.Total > 0 && run.Done >= run.Total ? "Текущий этап · сохраняю результат" : "Текущий этап · рассчитываю по темпу работы") +
                (pending > 0 ? "\nДля общего прогноза нужен объём следующих этапов." : "")
            : "";
        v.RunEstimate.Text = estimate;
        v.RunEstimate.Visibility = MelloWorkspace.Show(!string.IsNullOrWhiteSpace(estimate));
        v.Stop.Visibility = MelloWorkspace.Show(active); v.Stop.IsEnabled = !desktopStopping;
        v.Resume.Visibility = MelloWorkspace.Show(!active && run.State != "Готов");
        v.RunRead.Visibility = MelloWorkspace.Show(!active && run.Variant != null);
    }
    private int runPageRevision;
    private async Task ShowDesktopRun()
    {
        var v = desktop!; int revision = ++runPageRevision;
        if (melloMeter != null) { PaintRun(melloMeter.Snapshot()); return; }
        if (v.Stored is { } saved && (v.Version == null || saved.Variant == v.Version.Id || saved.State != "Готов"))
        { desktopRun = saved; PaintRun(saved); await ShowStoredBookSpend(saved.Recipe.BookId, saved.Recipe.Kind == "fiction", revision); return; }
        var version = v.Version; var book = v.Book; desktopRun = null;
        string kind = ResultKind(version);
        string description = version == null ? "" : string.Join(" · ", new[] { LibraryCatalog.MethodLabel(version.Method), LibraryCatalog.ModeLabel(version), MelloWorkspace.ProfileCaption(version) }.Where(s => s.Length > 0));
        ReportHeader(book, kind, version?.Status ?? "Запусков пока нет", description);
        v.ProgressText.Text = version == null ? "Выберите книгу и способ обработки." : MelloWorkspace.Quantity(version.Characters) + " знаков";
        v.RunUnits.Text = v.RunDiagnostics.Text = v.RunEstimate.Text = v.RunVolume.Text = v.LiveRequests.Text = "";
        v.RunVolume.Visibility = v.LiveRequestsBox.Visibility = System.Windows.Visibility.Collapsed;
        v.RunEstimate.Visibility = System.Windows.Visibility.Collapsed;
        v.Progress.IsIndeterminate = false; v.Progress.Maximum = 1; v.Progress.Value = version?.Status == "Готов" ? 1 : 0;
        v.Stop.Visibility = v.Resume.Visibility = System.Windows.Visibility.Collapsed;
        v.RunRead.Visibility = MelloWorkspace.Show(version is { ResultFile.Length: > 0 });
        v.StageList.ItemsSource = null; SetBookTotal(null, kind == "fiction");
        var cost = version?.Cost;
        SetRunMetrics(cost?.KnownUsd, cost?.UnknownResponses, null, cost?.PaidResponses + cost?.UnknownResponses);
        if (version == null || book == null) return;
        string root = ResultStore.DefaultRoot;
        var history = await Task.Run(() => DesktopHistoricalStages(root, version));
        if (revision != runPageRevision || v.Page != "run" || melloMeter != null || v.Version?.Id != version.Id) return;
        v.StageList.ItemsSource = history.Rows;
        if (history.Audited > 0) v.RunUnits.Text = $"{history.Audited} из {history.Audited} проверенных сцен";
        if (history.Audited > 0 && version.Status == "Готов") v.ProgressText.Text = "Ссылки на оригинал проверены · " + MelloWorkspace.Quantity(version.Characters) + " знаков";
        v.RunDiagnostics.Text = history.Note;
        SetRunMetrics(cost?.KnownUsd, cost?.UnknownResponses, history.Elapsed, history.Paid ?? (cost?.PaidResponses + cost?.UnknownResponses));
        if(history.Paid==null)v.RequestsLabel.Text="ПЛАТНЫЕ ЗАПРОСЫ";
        await ShowStoredBookSpend(book.Id, kind == "fiction", revision);
    }
    private async Task ShowStoredBookSpend(string id, bool fiction, int revision)
    {
        string folder = LibraryCatalog.Resolve(ResultStore.DefaultRoot, Path.Combine("books", id));
        var (total, includesTerra) = await Task.Run(() => (BookLunaAccounting.RestoreBook(folder, fiction), fiction && HasLegacyTerra(folder)));
        if (!IsDisposed && desktop!.Page == "run" && revision == runPageRevision && melloMeter == null)
        {
            SetBookTotal(total, includesTerra);
        }
    }
    private static bool HasLegacyTerra(string folder)
    {
        foreach (var item in ReadLedger<JsonElement>(Path.Combine(folder, "fiction-api-cost")))
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Source", out var source) || source.ValueKind != JsonValueKind.String) continue;
            try
            {
                var receipts = LibraryCatalog.Resolve(folder, source.GetString()!);
                if (ReadLedger<TokenCharge>(receipts).Any(c => c.Model == StageModels.Terra)) return true;
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException)
            { AppLog.Write("desktop.history.source.unavailable", error: e); }
        }
        return false;
    }
    // Получает представление времени этапа для отчёта. При восстановлении важно отличать известную
    // длительность от отсутствующего измерения.
    private static string StageTime(double seconds) => seconds < 1 ? "<1 с" : MelloWorkspace.ClockTime(TimeSpan.FromSeconds(Math.Round(seconds)));
    private static string WorkUnits(int done, int total, string? unit) => total <= 0 ? "" :
        unit == "%" ? $"Готово {done:N0}% · осталось {Math.Max(0, total - done):N0}%" :
        $"Готово {done:N0} из {total:N0} {unit ?? "частей"} · осталось {Math.Max(0, total - done):N0}";
    private static string RequestNoun(int count) => count % 100 is >= 11 and <= 14 ? "запросов" :
        (count % 10) switch { 1 => "запрос", 2 or 3 or 4 => "запроса", _ => "запросов" };

    private sealed record HistoricalRow(string Title, string Time, string Requests, string Money, string Icon = "\uE73E", string Progress = "")
    {
        public System.Windows.Visibility ProgressVisibility => MelloWorkspace.Show(Progress.Length > 0);
        public string Ink => Icon == "\uE73E" ? "#40654D" : "#9F452D";
    }
    private sealed record HistoricalReport(HistoricalRow[] Rows, TimeSpan? Elapsed = null, int Audited = 0, string Note = "", int? Paid = null);
    internal static TimeSpan? VariantElapsed(string root, LibraryVariant v)
    {
        if (v.ResultFile.Length == 0) return null;
        string file = LibraryCatalog.Resolve(root, v.ResultFile);
        if (!File.Exists(file) || Math.Abs((File.GetLastWriteTimeUtc(file) - v.UpdatedUtc).TotalSeconds) > 2) return null;
        return SessionDuration(ReadLedger<AccountingSpan>(Path.Combine(Path.GetDirectoryName(file)!, "accounting", "spans")).Where(s => s.Kind == "session").ToArray());
    }
    private static TimeSpan? SessionDuration(AccountingSpan[] sessions) => sessions.Length > 0 && sessions.All(s => s.Finished != null) ?
        sessions.Max(s => s.Finished!.Value) - sessions.Min(s => s.Started) : null;
    private sealed record SavedStageTimes(string VariantId, Dictionary<string, double> Seconds);

    private static HistoricalReport DesktopHistoricalStages(string root, LibraryVariant variant)
    {
        var fallback = new HistoricalReport(variant.Stages.Select(s => new HistoricalRow(s.Title, "—", "—", "—", variant.Status == "Готов" ? "\uE73E" : "\uE916")).ToArray());
        if (variant.Version != SceneRetelling.Version || !SceneRetelling.Supports(variant.Mode) || variant.ResultFile.Length == 0) return fallback;
        string file = LibraryCatalog.Resolve(root, variant.ResultFile);
        if (!File.Exists(file) || Math.Abs((File.GetLastWriteTimeUtc(file) - variant.UpdatedUtc).TotalSeconds) > 2) return fallback;
        string dir = Path.GetDirectoryName(file)!;
        string timing = Path.Combine(dir, "timing.json"), accounting = Path.Combine(dir, "accounting");
        var rows = new Dictionary<string, HistoricalRow>();
        int audited = 0;
        string[] reviewSummary = [];
        if (File.Exists(timing))
        {
            using var doc = JsonDocument.Parse(ResultStore.ReadText(timing));
            if (doc.RootElement.TryGetProperty("ReviewSummary", out var reviews))
                reviewSummary = reviews.Deserialize<string[]>() ?? [];
            if (doc.RootElement.TryGetProperty("AuditedScenes", out var list) && list.ValueKind == JsonValueKind.Array) audited = list.GetArrayLength();
            if (doc.RootElement.TryGetProperty("Seconds", out var times))
                foreach (var entry in times.EnumerateObject())
                {
                    double seconds = entry.Value.GetDouble();
                    rows[entry.Name] = new(entry.Name, StageTime(seconds), "—", "—");
                }
        }
        var charges = ReadLedger<TokenCharge>(Path.Combine(accounting, "charges"))
            .Where(c => !c.Model.StartsWith("Ранее сохранённая работа", StringComparison.Ordinal)).ToArray();
        var lookup = charges.Any(c => string.IsNullOrEmpty(c.Stage)) ? ReadUsageStages(Path.Combine(dir, "requests")) : null;
        string Label(TokenCharge c)
        {
            var key = string.IsNullOrEmpty(c.Stage) ? lookup?.GetValueOrDefault((c.Input, c.CachedInput, c.Output)) : c.Stage;
            return key switch
            {
                "scene-write" or "scene-map-write" => "Написание",
                "scene-review" => "Сюжетная проверка",
                "scene-actors" => "Сверка действий персонажей",
                null or "" => "Этап не записан",
                _ => variant.Stages.FirstOrDefault(s => s.Key == key)?.Title ?? key
            };
        }
        foreach (var group in charges.GroupBy(Label))
        {
            var prior = rows.GetValueOrDefault(group.Key) ?? new HistoricalRow(group.Key, "—", "—", "—");
            rows[group.Key] = prior with { Requests = group.Count().ToString(), Money = (group.Any(c => c.Usd == null) ? "от " : "") + group.Sum(c => c.Usd ?? 0).ToString("F6") };
        }
        var sessions = ReadLedger<AccountingSpan>(Path.Combine(accounting, "spans")).Where(s => s.Kind == "session").ToArray();
        var elapsed = SessionDuration(sessions);
        string note = sessions.Length > 1 ? "Время этапов за последний проход. Запросы и расходы включают все проходы." : "";
        string savedTimes = LibraryCatalog.Resolve(root, Path.Combine("library", "stage-times", variant.Id + ".json"));
        if (File.Exists(savedTimes) && ResultStore.Read<SavedStageTimes>(savedTimes) is { } saved && saved.VariantId == variant.Id && saved.Seconds != null)
        {
            var grouped = new List<HistoricalRow>();
            var represented = new HashSet<string>();
            foreach (var (title, seconds) in saved.Seconds)
            {
                if (seconds < 0 || !double.IsFinite(seconds)) continue;
                string ledgerTitle = title == "Действия и реплики персонажей" ? "Сверка действий персонажей" : title;
                var row = rows.GetValueOrDefault(ledgerTitle);
                grouped.Add(new(title, StageTime(seconds), row?.Requests is null or "—" ? "0" : row.Requests, row?.Money is null or "—" ? "0" : row.Money));
                represented.Add(ledgerTitle);
            }
            grouped.AddRange(rows.Values.Where(row => row.Requests != "—" && !represented.Contains(row.Title)));
            rows = grouped.ToDictionary(row => row.Title);
            note = $"Проходов: {sessions.Length}. Время этапов восстановлено из журнала всех проходов. Число запросов включает прерванные обращения.";
        }
        int? paid = charges.Length > 0 ? charges.Count(c => c.Model == StageModels.Luna) : null;
        return new(rows.Count > 0 ? rows.Values.ToArray() : fallback.Rows, elapsed, audited,
            string.Join("\n", reviewSummary.Append(note).Where(line => line.Length > 0)), paid);
    }

    private static IEnumerable<T> ReadLedger<T>(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            T row;
            try { row = ResultStore.Read<T>(file); }
            catch (Exception e) when (e is IOException or JsonException) { AppLog.Write("desktop.history.ledger.failed", error: e); continue; }
            yield return row;
        }
    }

    // Older receipts retained the token counts even when the caller omitted the stage.
    // Use a receipt only when all saved responses with the same counts identify the same stage.
    // Переносит сведения об обращениях в строки стадий отчёта. Запрос и его стоимость относятся к
    // исполнявшемуся этапу.
    private static Dictionary<(long, long, long), string?> ReadUsageStages(string directory)
    {
        var result = new Dictionary<(long, long, long), string?>();
        if (!Directory.Exists(directory)) return result;
        foreach (var file in Directory.EnumerateFiles(directory, "*.usage.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(ResultStore.ReadText(file));
                var row = doc.RootElement;
                if (!row.TryGetProperty("provider", out var provider) || provider.GetString() != "openai" ||
                    !row.TryGetProperty("stage", out var stage) || !row.TryGetProperty("inputTokens", out var input) ||
                    !row.TryGetProperty("outputTokens", out var output) || row.TryGetProperty("reused", out var reused) && reused.ValueKind == JsonValueKind.True) continue;
                var key = (input.GetInt64(), row.TryGetProperty("cachedInputTokens", out var cached) ? cached.GetInt64() : 0, output.GetInt64());
                string? value = stage.GetString();
                if (!result.TryAdd(key, value) && result[key] != value) result[key] = null;
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or FormatException)
            { AppLog.Write("desktop.history.usage.failed", error: e); }
        }
        return result;
    }
}
