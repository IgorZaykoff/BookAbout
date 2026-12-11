// Показывает готовность этапов по существующим результатам. Уведомления фоновых операций публикуются в
// потоке интерфейса.

namespace BookForm;

public partial class BookSettingsForm
{
    readonly WorkflowState workflow = new();
    readonly Label[] workflowSteps = Enum.GetValues<WorkflowPhase>().Select(_ => new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Margin = new Padding(2), AutoEllipsis = true }).ToArray();
    readonly Label workflowTitle = new() { Dock = DockStyle.Top, Height = 24, ForeColor = Color.FromArgb(60, 80, 105) };
    readonly Label workflowRoute = new() { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    string? workflowVariant;
    void InitializeWorkflow(SplitContainer results)
    {
        var panel = new Panel { Location = new Point(16, results.Top), Size = new Size(results.Width, 116), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        var chain = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = workflowSteps.Length, RowCount = 1 };
        for (int i = 0; i < workflowSteps.Length; i++) { chain.ColumnStyles.Add(new(SizeType.Percent, 100f / workflowSteps.Length)); chain.Controls.Add(workflowSteps[i], i, 0); }
        panel.Controls.Add(chain); panel.Controls.Add(workflowTitle); panel.Controls.Add(workflowRoute); Controls.Add(panel);
        results.Top += 120; results.Height -= 120;
        MinimumSize = new Size(MinimumSize.Width, 850);
        Shown += (_, _) => RestoreWorkflow();
        PaintWorkflow();
    }
    void RestoreWorkflow()
    {
        if (processingClock.IsRunning) return;
        var saved = new HashSet<WorkflowPhase>();
        if (LoadedBook != null) saved.Add(WorkflowPhase.Book);
        if (LoadedBook != null && chunkGrid.Rows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<TextChunk>().Any(c => c.End == LoadedBook.Text.Length)) saved.Add(WorkflowPhase.Preparation);
        if (kinshipGraph?.Complete == true && kinshipGraph.ImportanceFinal) saved.Add(WorkflowPhase.Characters);
        if (eventGraph?.Complete == true) saved.Add(WorkflowPhase.Events);
        if(RetellingMode==Nonfiction.Mode){saved.Remove(WorkflowPhase.Preparation);saved.Remove(WorkflowPhase.Characters);saved.Remove(WorkflowPhase.Events);if(retellingResult?.Nonfiction is {} nf){if(nf.Sources.Length>0)saved.Add(WorkflowPhase.Preparation);if(nf.Claims.Length>0)saved.Add(WorkflowPhase.Characters);if(nf.ArgumentAudits.Length>0||nf.Passages.Length>0)saved.Add(WorkflowPhase.Events);}}
        if (retellingResult?.Version==SceneRetelling.Version) saved.UnionWith([WorkflowPhase.Preparation,WorkflowPhase.Characters,WorkflowPhase.Events]);
        if (retellingResult?.Parts.Length > 0) { saved.Add(WorkflowPhase.Selection); saved.Add(WorkflowPhase.Writing); }
        if (RetellingReady(retellingResult)) { saved.Add(WorkflowPhase.Verification); saved.Add(WorkflowPhase.Ready); }
        string variant = (retellingMethod.SelectedItem as string ?? "По смысловому плану") + " · " + RetellingProtocol.Label(RetellingMode);
        workflow.Restore(saved, variant, workflowVariant != null && workflowVariant != variant, retellingResult?.Integrity?.Complete == true && !RetellingReady(retellingResult));
        workflowVariant = variant; PaintWorkflow();
    }
    static bool RetellingReady(RetellingResult? result) => ResultReadiness.Ready(result);
    void PaintNonfictionWorkflow()
    {
            var chain = (TableLayoutPanel)workflowSteps[0].Parent!;
            chain.SuspendLayout();
            try
            {
            for (int i = 0; i < workflowSteps.Length; i++)
            {
                bool visible = i < 5;
                workflowSteps[i].Visible = visible;
                var sizeType = visible ? SizeType.Percent : SizeType.Absolute;
                float width = visible ? 20 : 0;
                if (chain.ColumnStyles[i].SizeType != sizeType) chain.ColumnStyles[i].SizeType = sizeType;
                if (chain.ColumnStyles[i].Width != width) chain.ColumnStyles[i].Width = width;
                if (!visible) continue;
                bool active = nonfictionWorkRunning && (int)activeNonfictionStage == i;
                bool saved = nonfictionWorkRunning ? i < (int)activeNonfictionStage : i switch
                {
                    0 => retellingResult?.Nonfiction?.Sources.Length > 0,
                    1 => retellingResult?.Nonfiction?.SemanticParts?.Length > 0,
                    2 => retellingResult?.Nonfiction?.SemanticParts?.Any(p => p.Status is "draft" or "accepted" or "no-thesis") == true,
                    4 => retellingResult?.Nonfiction?.LiteraryPolicy == NonfictionLiteraryPass.Policy,
                    _ => retellingResult != null && Nonfiction.Ready(retellingResult)
                };
                string status = active ? "● Сейчас" : saved ? "✓ Сохранено" : "○ Впереди";
                workflowSteps[i].Text = $"{i + 1}. {NonfictionWork.Label((NonfictionWorkStage)i)}\n{status}";
                workflowSteps[i].BackColor = active ? Color.FromArgb(215, 233, 252) :
                    saved ? Color.FromArgb(225, 240, 227) : Color.FromArgb(239, 241, 244);
            }
            workflowTitle.Text = "Научпоп — все этапы одной кнопкой";
            workflowRoute.Text = "Индекс → границы частей → черновик → проверка → литературная редактура. Сохранённый материал используется повторно.";
            }
            finally { chain.ResumeLayout(true); }
    }

    void PaintWorkflow()
    {
        if (RetellingMode == Nonfiction.Mode) { PaintNonfictionWorkflow(); return; }
        workflowTitle.Text = "Путь к готовому тексту  ·  " + (workflowVariant ?? RetellingProtocol.Label(RetellingMode));
        for (int i = 0; i < workflowSteps.Length; i++)
        {
            var phase = (WorkflowPhase)i; bool active = workflow.Running && workflow.Current == phase, saved = workflow.Saved.Contains(phase);
            bool review = workflow.NeedsReview && phase == WorkflowPhase.Verification;
            bool staleReview=review&&retellingResult is {Version:LiteraryAbout.Version} reviewed&&!LiteraryAbout.CurrentVerification(reviewed);
            string status = active ? "● Сейчас" : review ? staleReview?"↻ Перепроверить":"! Есть замечания" : saved ? "✓ Сохранено" : workflow.Current == phase ? "Остановлено" : "○ Впереди";
            workflowSteps[i].Text = $"{i + 1}. {WorkflowState.Names[i]}{(i < 7 ? " →" : "")}\n{status}";
            workflowSteps[i].BackColor = active ? Color.FromArgb(215, 233, 252) : review ? Color.FromArgb(255, 236, 202) : saved ? Color.FromArgb(225, 240, 227) : Color.FromArgb(239, 241, 244);
            workflowSteps[i].ForeColor = active ? Color.FromArgb(22, 71, 128) : Color.FromArgb(60, 70, 80);
        }
        workflowRoute.Text = SceneRetelling.Supports(RetellingMode)
            ? CompactPlanMethod
                ? "План → пересказ с сохранением фрагментов оригинала → проверка."
                : "Карта сцен → отбор → пересказ → проверка."
            : workflow.Route;
        {
            var chain = (TableLayoutPanel)workflowSteps[0].Parent!;
            for (int i = 0; i < workflowSteps.Length; i++)
            {
                workflowSteps[i].Visible = true;
                chain.ColumnStyles[i].SizeType = SizeType.Percent;
                chain.ColumnStyles[i].Width = 100f / workflowSteps.Length;
            }
        }
        if(RetellingMode==QuickAbout.Mode){
            workflowTitle.Text="О чём эта книга — быстро";
            foreach(int i in new[]{1,2,3,4}){workflowSteps[i].Text=WorkflowState.Names[i]+"\nНе требуется";workflowSteps[i].BackColor=Color.FromArgb(239,241,244);}
            workflowSteps[6].Text="Формат и объём";
            workflowRoute.Text="Откройте вкладку «О чём книга».";
        }
        if(!workflow.Running&&retellingNeedsRepair)
            workflowRoute.Text="Нужна доработка. Нажмите «Исправить замечания»: программа исправит сохранённый текст и проверит результат. Анализ книги уже сохранён.";
        if(!workflow.Running&&retellingResult is {Version:LiteraryAbout.Version,Integrity.Complete:true} literary&&!LiteraryAbout.CurrentVerification(literary))
            workflowRoute.Text="Правила проверки обновлены. Нажмите «Перепроверить текст» — анализ книги и написание повторяться не будут.";
    }
    // Created on the UI thread; publications never block the model worker on painting.
    Action<T> PublishOnUi<T>(Action<T> display, bool latestOnly=false)
    {
        int run = processingRun;
        if(latestOnly){
            object gate=new();T latest=default!;bool pending=false;
            IProgress<int> signal=new Progress<int>(_=>{
                T value;lock(gate){value=latest;latest=default!;pending=false;}
                if(!IsDisposed&&run==processingRun&&processingClock.IsRunning)display(value);
            });
            return value=>{lock(gate){latest=value;if(pending)return;pending=true;}signal.Report(0);};
        }
        IProgress<T> updates = new Progress<T>(value => { if (!IsDisposed && run == processingRun && processingClock.IsRunning) display(value); });
        return updates.Report;
    }
}
