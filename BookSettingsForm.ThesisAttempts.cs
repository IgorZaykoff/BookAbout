// Регистрирует отдельные попытки формирования тезисов. Каждая ручная стадия сохраняет контекст выбора,
// нужный для повторного просмотра.

namespace BookForm;

public partial class BookSettingsForm
{
    private sealed record ManualThesisAttempt(LibraryVariant Entry, string Key, int Stage);
    private readonly ManualThesisAttempt?[] manualThesisAttempts = new ManualThesisAttempt?[2];
    private string? resolvedAttemptWriter;
    private bool savingThesisAttempt;

    private LibraryStage AttemptWriter(ThesisMethod method)
    {
        if(UseWorkProfiles)
        {
            var route=ThesisWorkRoute;
            var selection=WorkSelection(route);
            string writing=selection.Model(route,route==BookWorkRoute.FullFragments?"thesis-fragment-literary":"writing");
            return new("writing","Тезисы",writing==WorkModelSelection.Luna?"GPT API":"LM Studio",WorkModelSelection.Label(writing));
        }
        var choice = resolvedAttemptWriter == null
            ? thesisChoices[(int)method] : ThesisModelChoice.FromKey(resolvedAttemptWriter);
        return new("writing", "Тезисы", choice.Provider, choice.Model);
    }

    private LibraryVariant BeginAttempt(BookDocument book, ThesisMethod method, int? illustrations)
    {
        bool graph = method == ThesisMethod.Graph;
        return ThesisAttemptStorage.Begin(ResultStore.DefaultRoot, book, graph, AttemptWriter(method),
            preparationShare.Value, (int)(graph ? graphFragmentSize.Value : fragmentSize.Value), illustrations,
            graph || DigestRoute ? null : FragmentTextLimits.Current,FastRoute,
            UseWorkProfiles?WorkProfileLabels[(int)WorkSelection(ThesisWorkRoute).Profile]:null);
    }

    private Task RecordAttempt(LibraryVariant attempt, ThesisMethod method, string state, string step,
        Func<ReaderPackage?>? buildPackage) =>
        ThesisAttemptStorage.Record(ResultStore.DefaultRoot, attempt, AttemptWriter(method), state, step, buildPackage);

    // Ручной запуск также регистрируется как попытка. Это позволяет вновь открыть результат именно того
    // шага, который пользователь выполнил отдельно.
    private async Task RunManualThesisStage(int stage, string step, Func<Task<bool>> execute,
        Func<string> details, int? illustrations = null, Func<Func<ReaderPackage?>?>? capturePackage = null)
    {
        if (ThesisWorkspaceBusy || LoadedBook is not { } book) return;
        using var models=BeginThesisModels();
        using var lunaSpend = TrackLunaSpend(book,UseWorkProfiles ? WorkSelection(ThesisWorkRoute).UsesLuna(ThesisWorkRoute) : ExperimentCost.IsLuna(CurrentThesisModel.Key));
        var method = CurrentThesisMethod;
        int slot = (int)method;
        resolvedAttemptWriter = null;
        string Key() => ResultStore.Hash(preparationText.Text) + "|" + preparationShare.Value + "|" +
            (method == ThesisMethod.Graph ? graphFragmentSize.Value : fragmentSize.Value) + "|" +
            (UseWorkProfiles?WorkSelection(ThesisWorkRoute).Identity(ThesisWorkRoute):thesisChoices[slot].Key) + "|" +
            FastRoute + "|" + illustrations + "|" +
            (method == ThesisMethod.Fragments ? FragmentTextLimits.Current.ToString() : "");
        string? storageFailure = null;
        try
        {
            var previous = manualThesisAttempts[slot];
            var attempt = previous != null && previous.Stage < stage && previous.Key == Key()
                ? previous.Entry : BeginAttempt(book, method, illustrations);
            manualThesisAttempts[slot] = null;
            bool passed = await execute();
            string status = details();
            string nextKey = Key();
            bool final = capturePackage != null;
            savingThesisAttempt = true;
            UpdateThesisWorkspace();
            await RecordAttempt(attempt, method, passed && final ? "Готов" :
                !passed && (status.Contains("Обработка остановлена") || status.StartsWith("Черновик остановлен"))
                    ? "Остановлена" : "Не завершена", step + ". " + AppLog.Redact(status),
                method == ThesisMethod.Fragments || passed ? capturePackage?.Invoke() : null);
            if (passed && !final) manualThesisAttempts[slot] = new(attempt, nextKey, stage);
        }
        catch (Exception error) when (ThesisAttemptStorage.IsStorageError(error))
        {
            storageFailure = "История пересказа: " + AppLog.Redact(error.Message);
            AppLog.Write("thesis.attempt.save.failed", error: error);
        }
        finally
        {
            savingThesisAttempt = false;
            if (!IsDisposed)
            {
                UpdateThesisWorkspace();
                UpdateFragmentActions();
                refreshGraphActions?.Invoke();
                if (storageFailure != null) thesisConnection.Text = storageFailure;
            }
        }
    }
}
