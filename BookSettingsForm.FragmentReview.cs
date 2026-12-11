// Запускает проверку выбранного фрагмента и отображает результат решения. Сохранённый отказ можно
// изучить в контексте исходного фрагмента.

using RetellsMello.Fb2Reader.TwoPages;

namespace BookForm;

public partial class BookSettingsForm
{
    readonly Button reviseFragments = new() { Text = "2. Правка", AutoSize = true, Enabled = false };

    async Task<bool> RunFragmentReview(CancellationToken batch = default)
    {
        if (ThesisStageBusy(batch) || batch.IsCancellationRequested || bookLoading || dirtyEdition || LoadedBook == null ||
            fragmentSession?.Writer is not { } writer || writer != FragmentWriter ||
            !fragmentDrafts.Any(draft => draft != null)) return false;
        var workflow = CreateFragmentWorkflow();
        var work = draftWork;
        var drafts = fragmentDrafts;
        var limits = FragmentTextLimits.Current;
        string root = ResultStore.DefaultRoot;
        return await RunFragmentAction("Правка", batch, async (progress, token) =>
        {
            using var guard = ThesisProcessing.Acquire(root);
            return await workflow.Review(writer, work, drafts, limits, batch.CanBeCanceled, progress, token);
        });
    }

    private async Task<bool> RunFragmentAction(string title, CancellationToken batch,
        Func<IProgress<FragmentThesisWorkflow.Update>, CancellationToken, Task<bool>> action)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, batch);
        stageViewVersion++;
        seamRun = cancel;
        UpdateThesisWorkspace();
        editLiterary.Enabled = reviseFragments.Enabled = draftFragments.Enabled = markFragments.Enabled = browse.Enabled =
            preparationText.Enabled = preparationShare.Enabled = fragmentSize.Enabled = false;
        stopFragments.Enabled = true;
        FragmentThesisWorkflow.Rejection? rejection = null;
        var progress = ReportOnUi<FragmentThesisWorkflow.Update>(update =>
        {
            if (seamRun != cancel) return;
            if (update.Message != null){seamStatus.Text = update.Message;melloMeter?.Detail(update.Message);}
            if (update.Number is int number && update.Size is { } size)
                seamGrid.Rows[number - 1].Cells["revisionSize"].Value = SizeLabel(size);
            if (update.Rejection != null) rejection = update.Rejection;
        });
        try
        {
            bool passed = await Task.Run(() => action(progress, cancel.Token), cancel.Token);
            if (!IsDisposed && rejection != null)
                ShowFragmentReviewRejection(rejection.Work, rejection.Range, rejection.Step, rejection.Reason, rejection.Exchange);
            return !IsDisposed && passed;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        { if (!IsDisposed) seamStatus.Text = title + " · обработка остановлена. Готовые части сохранены."; }
        catch (Exception error)
        {
            MelloMeter.NoteFailure(error);
            if (!IsDisposed) seamStatus.Text = title + " · " + AppLog.Redact(error.Message);
            AppLog.Write("fragment.stage.failed", new { title }, error);
        }
        finally
        {
            seamRun = null;
            if (!IsDisposed)
            {
                markFragments.Enabled = browse.Enabled = preparationText.Enabled =
                    preparationShare.Enabled = fragmentSize.Enabled = true;
                draftFragments.Enabled = reviewedPlan is { Final.Length: > 0 } && (fragmentDrafts.Length == 0 || fragmentDrafts.Any(draft => draft == null));
                reviseFragments.Enabled = fragmentDrafts.Any(draft => draft != null);
                editLiterary.Enabled = readLiterary.Enabled = draftWork.Length > 0;
                stopFragments.Enabled = false;
                UpdateThesisWorkspace();
            }
        }
        return false;
    }

    void ShowFragmentReviewRejection(FragmentDrafts.Work work, string range, string step, string reason, FragmentThesisWorkflow.ReviewExchange exchange)
    {
        string Rtf(string text) => NonfictionReaderForm.FormatBlocks([("", "context", text)]);
        var reader = new FragmentReaderWindow(LoadedBook!.Title + " · " + range,
            ["Оригинал и ответ", "Промпт и ответ"], 0, (index, right) =>
            {
                if (right) return Rtf(step + "\n" + reason + "\n\n" + exchange.Answer);
                if (index == 1) return Rtf(exchange.Prompt + "\n\n" + exchange.Input);
                return Rtf(string.Join("\n\n", work.Input.Rows.Select((row, i) => $"[{i+1}] {row.Text.Trim()}")));
            }, "Оригинал / промпт", "Ответ Gemma и причина остановки");
        new System.Windows.Interop.WindowInteropHelper(reader) { Owner = Handle };
        reader.ShowDialog();
    }
}
