// Управляет редактируемой копией книги и границами фрагментов. Перед переходом к тезисам учитывает
// несохранённые изменения, от которых зависят адреса оригинала.

using RetellsMello.Fb2Reader.TwoPages;
namespace BookForm;

public partial class BookSettingsForm
{
    readonly TabPage preparationPage=new("Подготовка книги"),boundaryPage=new("Научно-популярная книга");
    readonly RichTextBox preparationText=new(){Dock=DockStyle.Fill,HideSelection=false,DetectUrls=false,MaxLength=int.MaxValue};
    readonly TrackBar preparationShare=new(){Minimum=1,Maximum=100,Value=100,TickFrequency=10,Width=215};
    readonly Label shareCaption=new(){AutoSize=true,Margin=new(5,10,10,0)};
    readonly Button nextPage=new(){Text="Далее  →",Size=new(175,44),BackColor=Color.FromArgb(26,92,143),ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
    readonly Button saveEdition=new(){Text="Сохранить изменения",AutoSize=true};
    readonly NumericUpDown fragmentSize=new(){Minimum=100,Maximum=1000000,Increment=100,Value=5000,Width=98,ThousandsSeparator=true};
    readonly Button markFragments=new(){Text="Определить границы",AutoSize=true},stopFragments=new(){Text="Остановить",AutoSize=true,Enabled=false};
    readonly Button readFragments=new(){Text="Открыть ридер фрагментов",AutoSize=true,Enabled=false};
    readonly Button draftFragments=new(){Text="1. Черновик тезисов",AutoSize=true,Enabled=false};
    readonly Button readDrafts=new(){Text="Читать черновик",AutoSize=true,Enabled=false};
    readonly DataGridView seamGrid=IndexGrid();
    readonly Label seamStatus=new(){AutoEllipsis=true,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
    CancellationTokenSource? seamRun;
    FragmentBoundaries.Plan? boundaryPlan;
    FragmentBoundaries.Plan? reviewedPlan;
    FragmentDrafts.Work[] draftWork=[];
    NonfictionPartReading.Candidate?[] fragmentDrafts=[];
    string? editionPath;
    bool dirtyEdition,loadingEdition;
    FragmentSession? fragmentSession;
    int stageViewVersion,defaultFragmentSize;
    string? SessionPath=>editionPath==null?null:Path.Combine(Path.GetDirectoryName(editionPath)!,"stages.json");

    void InitializeBoundaryWorkspace()
    {
        processingStatus.Visible=false;
        mainTabs.TabPages.Insert(0,preparationPage);mainTabs.TabPages.Insert(1,boundaryPage);
        // The library retains reading/export, the preparation page owns book input.
        libraryOpenBook.Text = "Подготовить книгу";

        TableLayoutPanel Layout(Control page,params RowStyle[] rows){
            page.Padding=new(4);var t=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=rows.Length};
            t.ColumnStyles.Add(new(SizeType.Percent,100));foreach(var row in rows)t.RowStyles.Add(row);
            page.Controls.Add(t);return t;
        }
        static FlowLayoutPanel Bar()=>new(){Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        var prep=Layout(preparationPage,new(SizeType.Absolute,38),new(SizeType.Absolute,32),new(SizeType.Percent,100),new(SizeType.Absolute,58));
        var files=browse.Parent!;files.Dock=DockStyle.Fill;prep.Controls.Add(files,0,0);
        bookStatus.Dock=DockStyle.Fill;prep.Controls.Add(bookStatus,0,1);prep.Controls.Add(preparationText,0,2);
        var bar=Bar();bar.Controls.AddRange([saveEdition,new Label{Text="Доля книги от начала",AutoSize=true,Margin=new(18,10,0,0)},preparationShare,shareCaption,nextPage]);prep.Controls.Add(bar,0,3);
        InitializeFictionWorkspace();
        InitializeThesisWorkspace();
        InitializeGraphTheses(graphThesisPanel);
        var work=Layout(classicThesisPanel,new(SizeType.Absolute,43),new(SizeType.AutoSize),new(SizeType.Absolute,42),new(SizeType.Percent,100),new(SizeType.Absolute,36));
        var actions=Bar();actions.Controls.AddRange([new Label{Text="Целевой размер фрагмента, символов",AutoSize=true,Margin=new(0,7,4,0)},fragmentSize,markFragments,stopFragments,readFragments,readDrafts]);work.Controls.Add(actions,0,0);
        var limitBar = CreateTextLimitControls();
        work.Controls.Add(limitBar,0,1);
        fragmentSize.EnabledChanged += (_,_) => limitBar.Enabled = persistSession && fragmentSize.Enabled;
        work.Controls.Add(seamStatus,0,2);
        seamGrid.Dock=DockStyle.Fill;seamGrid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
        foreach(var col in new[]{("part","Фрагмент",45),("before","Эмбеддер · абзацы",85),("score","Сходство на стыке",85),("after","После Gemma · абзацы",95),("size","Оригинал",72),("change","Решение о левой границе",180),("draftSize","Черновик",72),("revisionSize","Правка",72)}){
            var c=seamGrid.Columns[seamGrid.Columns.Add(col.Item1,col.Item2)];c.FillWeight=col.Item3;c.SortMode=DataGridViewColumnSortMode.NotSortable;}
        seamGrid.DefaultCellStyle.WrapMode=DataGridViewTriState.True;seamGrid.AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.DisplayedCells;
        work.Controls.Add(seamGrid,0,3);
        var drafts=Bar();drafts.Controls.AddRange([draftFragments,reviseFragments,editLiterary,readLiterary]);work.Controls.Add(drafts,0,4);
        readLiterary.Click+=async(_,_)=>await OpenLiteraryReader();
        editLiterary.Click+=async(_,_)=>await RunManualThesisStage(3, "Литературная редактура",
            () => RunWorkspaceLiterary(), () => seamStatus.Text, capturePackage: CaptureLiteraryPackage);
        nextPage.Click+=(_,_)=>{if(LoadedBook!=null && (!dirtyEdition||SaveEdition()))mainTabs.SelectedTab=boundaryPage;};
        mainTabs.Selecting+=(_,e)=>{if(e.TabPage==boundaryPage&&(pipelineRunning||bookLoading||LoadedBook==null||dirtyEdition&&!SaveEdition()))e.Cancel=true;};
        mainTabs.SelectedIndexChanged+=(_,_)=>AcceptButton=mainTabs.SelectedTab==preparationPage?nextPage:
            mainTabs.SelectedTab==workPage?createRetelling:mainTabs.SelectedTab==boundaryPage && ThesisRouteSelected && CurrentThesisMethod==ThesisMethod.Fragments?(DigestRoute?thesisProcess:markFragments):null;
        preparationText.TextChanged+=(_,_)=>{if(loadingEdition)return;dirtyEdition=true;ResetBoundaries();};
        saveEdition.Click+=(_,_)=>SaveEdition();
        preparationShare.ValueChanged+=async(_,_)=>{shareCaption.Text=preparationShare.Value+" %";await SelectionChanged();};
        ThesisSelectionChanged += UpdateFragmentActions;
        fragmentSize.ValueChanged+=async(_,_)=>{chunkSize.Text=fragmentSize.Value.ToString();await SelectionChanged();};
        if(int.TryParse(chunkSize.Text,out int size))fragmentSize.Value=Math.Clamp(size,100,1000000);
        defaultFragmentSize=(int)fragmentSize.Value;
        shareCaption.Text=preparationShare.Value+" %";mainTabs.SelectedTab=preparationPage;
        markFragments.Click+=async(_,_)=>await RunBoundaries();
        stopFragments.Click+=(_,_) => (thesisBatchRun ?? seamRun)?.Cancel();
        readFragments.Click+=(_,_)=>OpenFragmentReader();
        draftFragments.Click+=async(_,_)=>await RunManualThesisStage(1, "Черновик",
            () => RunFragmentDrafts(), () => seamStatus.Text);
        readDrafts.Click+=(_,_)=>OpenFragmentReader(showDraft:true);
        reviseFragments.Click+=async(_,_)=>await RunManualThesisStage(2, "Правка",
            () => RunFragmentReview(), () => seamStatus.Text);
        seamGrid.CellDoubleClick+=(_,e)=>{if(e.RowIndex>=0)OpenFragmentReader();};
        FormClosing+=(_,e)=>{if(!ConfirmEdition())e.Cancel=true;else seamRun?.Cancel();};
        ResetBoundaries();
    }

    private FlowLayoutPanel CreateTextLimitControls()
    {
        var selected = FragmentTextLimits.Current;
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Enabled = persistSession };
        NumericUpDown AddPercent(string name, string caption, int initial)
        {
            var field = new NumericUpDown { Name = name, AccessibleName = caption, Minimum = 0,
                Maximum = 100, Value = initial, Width = 65, Margin = new(3, 2, 16, 2) };
            var group = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            group.Controls.Add(new Label { Text = caption, AutoSize = true, Margin = new(0, 5, 1, 0) });
            group.Controls.Add(field);
            panel.Controls.Add(group);
            return field;
        }
        var reduction = AddPercent("minimumReductionPercent", "Сокращение по символам и словам, минимум %", selected.MinimumReductionPercent);
        var maximum = AddPercent("maximumReductionPercent", "Максимум сокращения, %", selected.MaximumReduction);
        reduction.Maximum = maximum.Value;
        maximum.Minimum = reduction.Value;
        bool updatingLimits = false;
        reduction.ValueChanged += UpdateLimits;
        maximum.ValueChanged += UpdateLimits;
        return panel;

        async void UpdateLimits(object? sender, EventArgs e)
        {
            if (!persistSession || updatingLimits) return;
            int minimum = (int)reduction.Value, upper = (int)maximum.Value;
            if (minimum == selected.MinimumReductionPercent && upper == selected.MaximumReduction) return;
            var limits = selected with { MinimumReductionPercent = minimum, MaximumReductionPercent = upper };
            updatingLimits = true;
            try
            {
                limits.Save();
                selected = limits;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reduction.Value = selected.MinimumReductionPercent;
                maximum.Value = selected.MaximumReduction;
                seamStatus.Text = "Не удалось сохранить проценты. " + ex.Message;
                return;
            }
            finally { updatingLimits = false; }
            reduction.Maximum = upper;
            maximum.Minimum = minimum;
            if (reviewedPlan != null)
            {
                draftFragments.Enabled = reviseFragments.Enabled = false;
                await RestoreStageView(delay: true);
            }
        }
    }
    void ResetBoundaries()
    {
        stageViewVersion++;
        ResetDrafts();
        markFragments.Text="Определить границы";draftFragments.Text="1. Черновик тезисов";
        boundaryPlan=null;seamGrid.Rows.Clear();readFragments.Enabled=false;
        saveEdition.Enabled=dirtyEdition;nextPage.Enabled=LoadedBook!=null;UpdateFragmentActions();
        seamStatus.Text="Выберите размер и запустите определение границ.";
    }
    void ResetDrafts()
    {
        reviewedPlan=null;draftWork=[];fragmentDrafts=[];
        editLiterary.Enabled=readLiterary.Enabled=draftFragments.Enabled=readDrafts.Enabled=reviseFragments.Enabled=false;
    }
    bool SaveEdition()
    {
        if(editionPath==null)return false;
        try{ResultStore.Text(editionPath,preparationText.Rtf!);dirtyEdition=false;saveEdition.Enabled=false;bookStatus.Text="Изменения сохранены в рабочей копии книги.";_=RestoreStageView();return true;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){MessageBox.Show(this,ex.Message,"Сохранение книги");return false;}
    }
    // Перед заменой исходного текста проверяет, остались ли несохранённые изменения. Все построенные по
    // тексту позиции зависят от выбранной редакции.
    bool ConfirmEdition()
    {
        if(!dirtyEdition)return true;
        var answer=MessageBox.Show(this,"Сохранить изменения текста книги?",Text,MessageBoxButtons.YesNoCancel);
        return answer==DialogResult.No || answer==DialogResult.Yes && SaveEdition();
    }
    // Восстанавливает рабочий текст вместе с относящейся к нему разметкой. Переключение книги не должно
    // переносить границы из прежней редакции.
    async Task LoadEdition(BookDocument book,string folder)
    {
        loadingEdition=true;
        bool discover=false;
        try{
            editionPath=Path.Combine(folder,"preparation","edited.rtf");
            if(File.Exists(editionPath))preparationText.Rtf=ResultStore.ReadText(editionPath);
            else BookRichText.Render(preparationText,book);
            preparationText.Select(0,0);dirtyEdition=false;ResetBoundaries();
            discover=!File.Exists(SessionPath);
            fragmentSession=discover ? new(100,defaultFragmentSize,EmbeddingModel,
                UsableLocalPreference() ?? thesisChoices[(int)ThesisMethod.Fragments].Key) : ResultStore.Read<FragmentSession>(SessionPath!);
            if(UseWorkProfiles)fragmentSession=fragmentSession with {Writer=FragmentWriter};
            else if (fragmentSession.Writer is { Length: > 0 } writer)
            {
                var choice = ThesisModelChoice.FromKey(writer);
                thesisChoices[(int)ThesisMethod.Fragments] = choice;
                if (writer.StartsWith("ollama/", StringComparison.Ordinal)) fragmentSession = fragmentSession with { Writer = choice.Key };
                if (CurrentThesisMethod == ThesisMethod.Fragments) ShowThesisSelection();
            }
            preparationShare.Value=Math.Clamp(fragmentSession.Share,1,100);
            fragmentSize.Value=Math.Clamp(fragmentSession.Target,100,1000000);
        }finally{loadingEdition=false;}
        await RestoreStageView(discover);
    }

    private void UpdateFragmentActions()
    {
        if (seamRun != null) return;
        bool idle = !ThesisWorkspaceBusy && !bookLoading && LoadedBook != null;
        markFragments.Enabled = idle;
        bool writer = thesisChoices[(int)ThesisMethod.Fragments].Model.Length != 0;
        draftFragments.Enabled = idle && writer && reviewedPlan != null &&
            (fragmentDrafts.Length == 0 || fragmentDrafts.Any(draft => draft == null));
        reviseFragments.Enabled = idle && writer && fragmentDrafts.Any(draft => draft != null);
        editLiterary.Enabled = idle && writer && draftWork.Length > 0;
    }

    private async void SelectFragmentWriter(string writer)
    {
        if (fragmentSession == null || fragmentSession.Writer == writer || ThesisWorkspaceBusy) return;
        ResetDrafts();
        foreach (DataGridViewRow row in seamGrid.Rows)
        {
            row.Cells["draftSize"].Value = null;
            row.Cells["revisionSize"].Value = null;
        }
        try
        {
            StoreSession(fragmentSession with { Writer = writer });
            await RestoreStageView();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { seamStatus.Text = "Не удалось сохранить модель. " + error.Message; }
    }

    void StoreSession(FragmentSession settings)
    {
        settings.Save(Path.GetDirectoryName(editionPath!)!);
        fragmentSession=settings;
    }
    async Task SelectionChanged()
    {
        if(loadingEdition||fragmentSession==null)return;
        ResetBoundaries();
        try
        {
            StoreSession(fragmentSession with {Share=preparationShare.Value,Target=(int)fragmentSize.Value});
            if(!dirtyEdition)await RestoreStageView(delay:true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){seamStatus.Text="Не удалось сохранить параметры. "+ex.Message;}
    }
    async Task RestoreStageView(bool discover=false,bool delay=false)
    {
        if(fragmentSession is not {} settings || editionPath==null || dirtyEdition || seamRun!=null)return;
        int version=++stageViewVersion;
        string preparation=Path.GetDirectoryName(editionPath)!;
        var token=lifetime.Token;
        bool Current()=>version==stageViewVersion && !IsDisposed && !Disposing && !token.IsCancellationRequested;
        try
        {
            if(delay)await Task.Delay(170,token);
            if(!Current())return;
            string text=preparationText.Text;
            var view=await Task.Run(()=>settings.Restore(text,ResultStore.DefaultRoot,preparation,discover,token),token);
            if(!Current())return;
            if(discover && view.Boundaries!=null)
            {
                loadingEdition=true;
                try{StoreSession(view.Settings);preparationShare.Value=view.Settings.Share;fragmentSize.Value=view.Settings.Target;}
                finally{loadingEdition=false;}
            }
            if(view.Boundaries is not {} saved)return;
            ShowBoundaries(saved.Plan,view.Settings.Target);
            if(!saved.Complete)
            {
                markFragments.Text="Продолжить разметку";
                int reviewed=saved.Plan.Reasons.Skip(1).Count(reason=>reason!="Ожидает решения");
                seamStatus.Text=$"Разметка эмбеддера восстановлена · проверено стыков {reviewed} из {saved.Plan.Final.Length-1}.";
                return;
            }
            reviewedPlan=saved.Plan;draftWork=view.Work;fragmentDrafts=view.Drafts;
            editLiterary.Enabled=readLiterary.Enabled=view.Work.Length>0 && !string.IsNullOrWhiteSpace(view.Settings.Writer);
            ShowDraftSizes();
            int count=fragmentDrafts.Count(d=>d!=null),total=saved.Plan.Final.Length;
            draftFragments.Enabled=count<total;readDrafts.Enabled=count>0;
            reviseFragments.Enabled=count>0;
            draftFragments.Text=count>0 && count<total?"1. Продолжить черновик":"1. Черновик тезисов";
            seamStatus.Text=$"Границы восстановлены · фрагментов {total} · готово черновиков {count} из {total}.";
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {if(Current())seamStatus.Text="Не удалось восстановить этап. "+ex.Message;}
    }
    private FragmentThesisWorkflow.Options FragmentOptions(BookDocument book) => new(ResultStore.DefaultRoot,
        Path.GetDirectoryName(editionPath!)!, book, preparationText.Text,
        fragmentSession! with { Share = preparationShare.Value, Target = (int)fragmentSize.Value },
        EmbeddingModel, FragmentWriter, FragmentTextLimits.Current);

    async Task<bool> RunBoundaries()
    {
        if (ThesisWorkspaceBusy || LoadedBook is not { } book || bookLoading || dirtyEdition && !SaveEdition()) return false;
        var options = FragmentOptions(book);
        var boundaries = ReportOnUi<FragmentThesisWorkflow.BoundaryUpdate>(update =>
        {
            if (update.Session != null) fragmentSession = update.Session;
            if (update.Plan != null) ShowBoundaries(update.Plan, options.Session.Target);
        });
        var catalog = new ModelCatalog(http);
        var ready = ReportOnUi<FragmentThesisWorkflow.BoundaryResult>(ShowReviewedBoundaries);
        reviewedPlan = null;
        ResetDrafts();
        bool passed = await RunFragmentAction("Разметка", default, async (progress, token) =>
        {
            using var guard = ThesisProcessing.Acquire(options.Root);
            var result = await FragmentThesisWorkflow.Boundaries(options, catalog.LmStudio, boundaries,
                new NonfictionWork.Progress<string>(message => progress.Report(new(message))), token);
            ready.Report(result);
            return result.Plan.Final.Length > 0;
        });
        if (passed) await RestoreStageView();
        return passed;
    }

    private void ShowReviewedBoundaries(FragmentThesisWorkflow.BoundaryResult result)
    {
        reviewedPlan = result.Plan;
        markFragments.Text = "Определить границы";
        int moved = result.Plan.Initial.Zip(result.Plan.Final).Count(pair => pair.First.First != pair.Second.First);
        seamStatus.Text = $"Готово · {result.Paragraphs} абз. · {result.End:N0} символов · {result.Plan.Final.Length} фрагм. · сдвигов Gemma 12B: {moved}.";
    }

    // Связывает последовательные стадии обработки фрагментов с общим запуском из интерфейса. Отмена и
    // обновления состояния относятся ко всей этой операции.
    private async Task<bool> RunFragmentBatch(CancellationToken token, Action literaryStarted)
    {
        if (LoadedBook is not { } book || editionPath == null) return false;
        var workflow = CreateFragmentWorkflow();
        var options = FragmentOptions(book);
        var boundaries = ReportOnUi<FragmentThesisWorkflow.BoundaryUpdate>(update =>
        {
            if (update.Session != null) fragmentSession = update.Session;
            if (update.Plan != null)
            {
                ShowBoundaries(update.Plan, options.Session.Target);
                if (update.Session != null) reviewedPlan = update.Plan;
            }
        });
        var drafts = ReportOnUi<FragmentThesisWorkflow.DraftUpdate>(ShowDraftUpdate);
        var catalog = new ModelCatalog(http);
        reviewedPlan = null;
        ResetDrafts();
        return await RunFragmentAction("Тезисы по фрагментам", token, (progress, ct) =>
            workflow.Run(options, catalog.LmStudio, boundaries, drafts, progress, literaryStarted, ct));
    }

    private IProgress<T> ReportOnUi<T>(Action<T> report)
    {
        var context = SynchronizationContext.Current!;
        return new NonfictionWork.Progress<T>(value => context.Send(_ =>
        {
            if (!IsDisposed) report(value);
        }, null));
    }

    void ShowBoundaries(FragmentBoundaries.Plan plan,int target)
    {
        boundaryPlan=plan;int index=seamGrid.CurrentRow?.Index??0;seamGrid.Rows.Clear();
        string text = preparationText.Text;
        for(int i=0;i<plan.Initial.Length;i++){
            var a=plan.Initial[i];var b=plan.Final[i];int length=b.End-b.Start;
            string reason=plan.Reasons[i];
            if(length*2L<target||length>2L*target)reason+=" · вне диапазона при целых абзацах";
            var size = FragmentDrafts.MeasureText(text[b.Start..b.End]);
            seamGrid.Rows.Add(i+1,$"{a.First}–{a.After-1}",i==0?"—":plan.Scores[a.First-1].ToString("F3"),$"{b.First}–{b.After-1}",SizeLabel(size),reason);
        }
        if(seamGrid.Rows.Count>0)seamGrid.CurrentCell=seamGrid.Rows[Math.Min(index,seamGrid.Rows.Count-1)].Cells[0];
        readFragments.Enabled=plan.Final.Length>0;
    }

    private static string SizeLabel(FragmentDrafts.Size size) => $"{size.Characters:N0} симв.\n{size.Words:N0} слов";

    private void ShowDraftSizes()
    {
        for(int i=0;i<fragmentDrafts.Length;i++)
            if(fragmentDrafts[i] is {} draft)
                seamGrid.Rows[i].Cells["draftSize"].Value = SizeLabel(FragmentDrafts.Measure(draftWork[i], draft).Retelling);
    }

    async Task<bool> RunFragmentDrafts()
    {
        if (ThesisWorkspaceBusy || bookLoading || LoadedBook is not { } book ||
            reviewedPlan is not { } plan || editionPath == null) return false;
        var options = FragmentOptions(book);
        var workflow = CreateFragmentWorkflow();
        var drafts = ReportOnUi<FragmentThesisWorkflow.DraftUpdate>(ShowDraftUpdate);
        return await RunFragmentAction("Черновик тезисов", default, async (progress, token) =>
        {
            using var guard = ThesisProcessing.Acquire(options.Root);
            var state = await workflow.Draft(options.Text, plan, options.PreparationFolder, options.Writer,
                options.Session, options.Limits, drafts, token);
            progress.Report(new($"Черновик тезисов готов · сохранено {state.Drafts.Count(d => d != null)} из {state.Work.Length}."));
            return state.Drafts.All(draft => draft != null);
        });
    }

    // Показывает результат обновившегося фрагмента по его месту в наборе. Порядок завершения фоновых задач
    // может отличаться от порядка строк на экране.
    private void ShowDraftUpdate(FragmentThesisWorkflow.DraftUpdate update)
    {
        seamStatus.Text = update.Message;
        melloMeter?.Detail(update.Message,update.Index+1,update.State?.Work.Length);
        if (update.Writer is { } writer)
        {
            if(!UseWorkProfiles)thesisChoices[(int)ThesisMethod.Fragments] = ThesisModelChoice.FromKey(writer);
            fragmentSession = fragmentSession! with { Writer = writer };
        }
        if (update.State is { } state)
        {
            draftWork = state.Work;
            fragmentDrafts = state.Drafts;
            ShowDraftSizes();
        }
        if (update.Index is int index && fragmentDrafts[index] is { } draft)
            seamGrid.Rows[index].Cells["draftSize"].Value = SizeLabel(FragmentDrafts.Measure(draftWork[index], draft).Retelling);
        readDrafts.Enabled = fragmentDrafts.Any(candidate => candidate != null);
    }

    void OpenFragmentReader(bool showDraft=false)
    {
        if(boundaryPlan is not {} plan||LoadedBook==null)return;
        using var copy=new RichTextBox{Rtf=preparationText.Rtf};
        string Slice(int i,bool final){
            if (showDraft && final) return fragmentDrafts[i] is {} draft ? FragmentDrafts.Render(draftWork[i], draft)
                : NonfictionReaderForm.FormatBlocks([("", "context", "Черновик этого фрагмента ещё не готов.")]);
            var fragment=(final||showDraft?plan.Final:plan.Initial)[i];
            copy.Select(fragment.Start,fragment.End-fragment.Start);return copy.SelectedRtf!;
        }
        var items=plan.Final.Select((f,i)=>$"{i+1}. Абз. {f.First}–{f.After-1}").ToArray();
        var selected=seamGrid.CurrentRow?.Index??0;
        var reader=showDraft ? new FragmentReaderWindow(LoadedBook.Title,items,selected,Slice,"Оригинал","Черновик тезисов")
            : new FragmentReaderWindow(LoadedBook.Title,items,selected,Slice);
        new System.Windows.Interop.WindowInteropHelper(reader){Owner=Handle};reader.ShowDialog();
    }
}

