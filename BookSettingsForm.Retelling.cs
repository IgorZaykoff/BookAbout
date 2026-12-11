// Восстанавливает состояние выбранного художественного маршрута. Одновременно могут завершаться
// несколько чтений с диска, поэтому публикация результата учитывает смену выбора.

using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TabPage retellingTab=new("Пересказ");
    private readonly Button createRetelling=new(){Text="Запустить",Width=175,Height=28};
    private readonly Button readNonfiction=new(){Text="Тезисы и источники",Width=165,Height=28,Enabled=false};
    private readonly ComboBox retellingMode=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=250,AccessibleName="Результат обработки"};
    private readonly ComboBox retellingMethod=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=248,AccessibleName="Способ формирования пересказа"};
    private readonly RichTextBox retellingText=new(){Dock=DockStyle.Fill,ReadOnly=true,Font=new Font("Georgia",12),BackColor=Color.FromArgb(255,253,247),DetectUrls=false};
    private readonly Label retellingSummary=new(){Dock=DockStyle.Fill,AutoEllipsis=true};
    private readonly DataGridView retellingParts=IndexGrid(),retellingIssues=IndexGrid(),retellingSources=IndexGrid();
    private readonly TabControl retellingViews=new(){Dock=DockStyle.Fill};
    private readonly TabPage retellingTextPage=new("Текст"),retellingPartsPage=new("Фрагменты"),retellingIssuesPage=new("Замечания");
    private RetellingResult? retellingResult;private string? retellingFolder;private bool retellingRunning,updatingRetelling,retellingNeedsRepair;
    private int retellingViewRead;
    private readonly List<(int Start,int End,RetellingParagraph Paragraph)> retellingParagraphRanges=[];
    private sealed record RetellingOption(string Id,string Label){public override string ToString()=>Label;}
    private string RetellingMode=>(retellingMode.SelectedItem as RetellingOption)?.Id??"25";
    private bool SignificanceMethod=>retellingMethod.SelectedIndex==1;
    private bool CompactPlanMethod=>!SignificanceMethod && SceneRetelling.Supports(RetellingMode);
    internal bool ReadyForRetelling=>LoadedBook!=null&&resultsFolder!=null&&kinshipGraph?.Complete==true&&kinshipGraph.ImportanceFinal&&eventGraph?.Complete==true;
    private void InitializeRetelling()
    {
        foreach(string mode in RetellingProtocol.OutputModes)retellingMode.Items.Add(new RetellingOption(mode,RetellingProtocol.Label(mode)));retellingMode.SelectedIndex=0;
        retellingMethod.Items.AddRange([SceneRetelling.CompactLabel,"Отбор по значимости"]);retellingMethod.SelectedIndex=1;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true,AutoScroll=true};
        var openText=new Button{Text="Открыть текст",Width=125,Height=28};bar.Controls.Add(openText);
        bar.Controls.Add(readNonfiction);
        bar.Controls.Add(nonfictionDeferred);
        nonfictionDeferred.Click += (_, _) =>
        {
            if (ActiveDeferred(retellingResult) is { Length: > 0 } fragments)
                new NonfictionDeferredForm(fragments).Show(this);
        };
        readNonfiction.Click+=(_,_)=>{if(LoadedBook!=null&&retellingResult?.Nonfiction is {} d)new NonfictionReaderForm(LoadedBook,d).Show(this);};
        openText.Click+=async (_,_)=>await OpenCurrentRetelling();
        void Columns(DataGridView grid,params string[] names){foreach(string name in names){int n=grid.Columns.Add("c"+grid.Columns.Count,name);grid.Columns[n].SortMode=DataGridViewColumnSortMode.NotSortable;}}
        Columns(retellingParts,"№","Эпизод / фрагмент","Ориентир","Написано","Проверка");Columns(retellingIssues,"Фрагмент","Абзац","Замечание");Columns(retellingSources,"Чанк","Абзац","Предложение","Оригинал");retellingSources.Columns[3].FillWeight=300;
        retellingTextPage.Controls.Add(retellingText);retellingPartsPage.Controls.Add(retellingParts);retellingIssuesPage.Controls.Add(retellingIssues);retellingViews.TabPages.AddRange([retellingTextPage,retellingPartsPage,retellingIssuesPage]);
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4};layout.RowStyles.Add(new(SizeType.Absolute,72));layout.RowStyles.Add(new(SizeType.Absolute,65));layout.RowStyles.Add(new(SizeType.Percent,72));layout.RowStyles.Add(new(SizeType.Percent,28));
        layout.Controls.Add(bar,0,0);layout.Controls.Add(retellingSummary,0,1);layout.Controls.Add(retellingViews,0,2);layout.Controls.Add(retellingSources,0,3);retellingTab.Controls.Add(layout);indexTabs.TabPages.Add(retellingTab);
        createRetelling.Click+=(_,_)=>StartBookPipeline();
        InitializeSignificanceViews();
        retellingMethod.SelectedIndexChanged+=async (_,_)=>{if(!updatingRetelling&&!retellingRunning&&!initializing){if(persistSession)SaveSettings();RestoreRetelling();await ViewRestoration;}};
        retellingMode.SelectedIndexChanged+=async (_,_)=>{if(!updatingRetelling&&!retellingRunning&&!initializing){if(persistSession)SaveSettings();RestoreRetelling();await ViewRestoration;}};
        retellingText.SelectionChanged+=(_,_)=>{if(!updatingRetelling&&retellingViews.SelectedTab==retellingTextPage){var range=retellingParagraphRanges.FirstOrDefault(r=>retellingText.SelectionStart>=r.Start&&retellingText.SelectionStart<=r.End);if(range.Paragraph!=null)ShowRetellingSources(range.Paragraph.Sources);}};
        retellingParts.CurrentCellChanged+=(_,_)=>{if(!updatingRetelling&&retellingViews.SelectedTab==retellingPartsPage&&retellingParts.CurrentRow?.Tag is RetellingPart p)ShowRetellingSources(p.Paragraphs.SelectMany(x=>x.Sources));};
        retellingIssues.CurrentCellChanged+=(_,_)=>{if(!updatingRetelling&&retellingViews.SelectedTab==retellingIssuesPage&&retellingIssues.CurrentRow?.Tag is RetellingParagraph p)ShowRetellingSources(p.Sources);};
        retellingViews.SelectedIndexChanged+=(_,_)=>{if(retellingViews.SelectedTab==retellingPartsPage&&retellingParts.CurrentRow?.Tag is RetellingPart p)ShowRetellingSources(p.Paragraphs.SelectMany(x=>x.Sources));};
        retellingSources.CurrentCellChanged+=(_,_)=>{if(retellingSources.CurrentRow?.Tag is KinshipCitation c&&indexTabs.SelectedTab==retellingTab){ShowNavigationCitation(c);readingLocation.Text=readingLocation.Text.Replace("Связанные графы","Пересказ");}};
        ResetRetellingView();
    }
    private void ResetRetellingView(){retellingViewRead++;retellingResult=null;retellingFolder=null;retellingNeedsRepair=false;readNonfiction.Enabled=false;createRetelling.Enabled=LoadedBook!=null&&!pipelineRunning;ClearRetelling();}
    private async Task OpenCurrentRetelling()
    {
        if(LoadedBook is not {} book || retellingResult is not {} result)return;
        string id=ResultStore.BookId(book);
        var entry=new LibraryBook(id,book.Title,book.Author,book.Path,Path.Combine("books",id),book.Text.Length);
        var variant=new LibraryVariant(ResultStore.Hash(id+"|reader|"+VolumeApproval.Fingerprint(result)),id,"retelling",result.Mode,
            [],"","","",result.Version,result.Actual,result.Complete?"Готов":"Черновик",DateTime.UtcNow);
        await OpenReaderAsync(entry,variant,result);
        if(libraryStatus.Text.StartsWith("Ридер:",StringComparison.Ordinal))chunkStatus.Text=libraryStatus.Text;
    }
    private void ClearRetelling(){updatingRetelling=true;try{createRetelling.Text=RetellingMode==Nonfiction.Mode?"Запустить всё":"Запустить";retellingText.Clear();retellingParts.Rows.Clear();retellingIssues.Rows.Clear();retellingSources.Rows.Clear();retellingParagraphRanges.Clear();ClearSignificanceViews();retellingViews.TabPages.Remove(sceneMapTab);retellingSummary.Text="Выберите результат обработки и нажмите «Запустить». Необходимые этапы выполнятся автоматически; сохранённые результаты будут использованы.";}finally{updatingRetelling=false;}}
    private void RestoreRetelling()=>ViewRestoration=RestoreRetellingAsync();
    // Чтение сценовой редакции выполняется по её собственному указателю. Архивный полный план не
    // подставляется как результат сжатого маршрута.
    private async Task RestoreRetellingAsync()
    {
        if(retellingRunning)return;ResetRetellingView();RestoreWorkflow();PaintFictionModels();
        retellingMethod.Enabled=RetellingMode is not (QuickAbout.Mode or Nonfiction.Mode);
        if(RetellingMode==QuickAbout.Mode){RestoreQuickAbout();return;}
        if(RetellingMode==Nonfiction.Mode){await RestoreNonfiction();return;}
        if(await RestoreSceneResult() || CompactPlanMethod && SceneRetelling.Supports(RetellingMode))return;
        if(resultsFolder==null||LoadedBook==null||kinshipGraph==null||eventGraph?.Complete!=true){RestoreWorkflow();return;}
        retellingSummary.Text=$"Готовые графы доступны. Результат: {RetellingProtocol.Label(RetellingMode)}.\nНажмите «Запустить». Формат выбирается над линейкой стадий.";
        string chunksFolder=resultsFolder,source=OperationProvider("retelling"),model=OperationModel("retelling"),mode=RetellingMode;
        string? eventsFolder=eventFolder;bool significance=SignificanceMethod;
        var book=LoadedBook;var people=kinshipGraph;var events=eventGraph;var profile=stageProfile.Snapshot();
        int read=retellingViewRead,run=processingRun;
        bool Current()=>!IsDisposed&&!Disposing&&read==retellingViewRead&&run==processingRun&&ReferenceEquals(book,LoadedBook)&&
            ReferenceEquals(people,kinshipGraph)&&ReferenceEquals(events,eventGraph)&&resultsFolder==chunksFolder&&eventFolder==eventsFolder&&
            OperationProvider("retelling")==source&&OperationModel("retelling")==model&&RetellingMode==mode&&SignificanceMethod==significance;
        try{
            var restored=await Task.Run(()=>{
            var stages=WithStageModels(LibraryCatalog.DescribeStages(chunksFolder,people,eventsFolder,source,model),"retelling",profile);
            string pointer=Path.Combine(chunksFolder,significance?"latest-retelling-significance.json":"latest-retelling.json");
            string expected=significance?SignificanceRetelling.Folder(chunksFolder,people,events,source,model,stages):RetellingAnalysis.Folder(chunksFolder,people,events,source,model,stages);
            string? folder=SavedResultFolder(expected,"run-info.json",pointer,Path.Combine(chunksFolder,significance?"retelling-significance":"retelling"));
            if(folder==null)return (Folder:(string?)null,Result:(RetellingResult?)null);
            using var metadata=JsonDocument.Parse(ResultStore.ReadText(Path.Combine(folder,"run-info.json")));
            if(!MatchesModel(metadata.RootElement,source,model)||!LibraryCatalog.MatchesStages(metadata.RootElement,stages))return (Folder:(string?)null,Result:(RetellingResult?)null);
            string version=metadata.RootElement.GetProperty("Version").GetString()??"retelling-v1";
            if(significance&&mode!="about"&&version!=SignificanceProtocol.Version)return (Folder:(string?)null,Result:(RetellingResult?)null);
            if(metadata.RootElement.GetProperty("Fingerprint").GetString()!=RetellingAnalysis.Fingerprint(people,events,version))return (Folder:(string?)null,Result:(RetellingResult?)null);
            string path=Path.Combine(folder,mode,"result.json");
            return (Folder:folder,Result:File.Exists(path)?LibraryCatalog.ReadResult(path):null);
            },lifetime.Token);
            if(!Current()||restored.Folder==null)return;
            retellingFolder=restored.Folder;ClearRetelling();
            if(restored.Result is {} result)ShowRetelling(result);
            else{retellingSummary.Text="Этот вариант ещё не готов. Сохранённая общая подготовка будет использована при запуске.";LoadSignificanceViews();}
            await significanceLoading;
        }catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or KeyNotFoundException){if(!Current())return;AppLog.Write("retelling.restore.failed",error:ex);retellingSummary.Text="Не удалось восстановить пересказ: "+AppLog.Redact(ex.Message);}
        finally{if(Current()){createRetelling.Enabled=LoadedBook!=null&&!pipelineRunning&&!bookLoading&&!chunkRunning&&!kinshipRunning&&!eventRunning&&!retellingRunning&&!refreshing;RestoreWorkflow();}}
    }
    // Текст может быть сохранён при незавершённой проверке, после неё с замечаниями или после смены
    // правил. Следующая команда зависит от этого состояния.
    private void ShowRetelling(RetellingResult result)
    {
        if(result.Mode!=RetellingMode)return;
        bool legacyAbout=result.Mode=="about"&&result.Version!=LiteraryAbout.Version;
        if(legacyAbout)result=result with{Complete=false,Integrity=null};
        bool staleReview=result.Mode=="about"&&!legacyAbout&&result.Integrity?.Complete==true&&!LiteraryAbout.CurrentVerification(result);
        retellingNeedsRepair=LiteraryAbout.CanRevise(result);
        createRetelling.Text=staleReview?"Перепроверить текст":retellingNeedsRepair?"Исправить замечания":"Запустить";
        retellingResult=result;readNonfiction.Enabled=result.Nonfiction!=null;updatingRetelling=true;
        int deferredCount = ActiveDeferred(result).Length;
        nonfictionDeferred.Visible = deferredCount > 0;
        nonfictionDeferred.Text = $"Незавершённые ({deferredCount})";
        try{
            int position=retellingText.SelectionStart;retellingText.Text=result.Text;retellingText.Select(Math.Min(position,retellingText.TextLength),0);
            retellingParts.Rows.Clear();retellingIssues.Rows.Clear();retellingParagraphRanges.Clear();int offset=0,n=0;
            foreach(var part in result.Parts){int row=retellingParts.Rows.Add(++n,part.Title,part.Target,string.Join("\n\n",part.Paragraphs.Select(p=>p.Text)).Length,result.Version==SceneRetelling.Version?"Источники и порядок":!part.Reviewed?"Не завершена":result.Nonfiction!=null&&!part.IntegrityVerified?"Есть замечания":part.Issues.Length==0?"Проверено моделью":"Есть замечания");retellingParts.Rows[row].Tag=part;
                foreach(var p in part.Paragraphs){retellingParagraphRanges.Add((offset,offset+p.Text.Length,p));offset+=p.Text.Length+2;}
                foreach(var issue in part.Issues){int ir=retellingIssues.Rows.Add(n,issue.Paragraph>0?issue.Paragraph:"—",issue.Message);if(issue.Paragraph>0&&issue.Paragraph<=part.Paragraphs.Length)retellingIssues.Rows[ir].Tag=part.Paragraphs[issue.Paragraph-1];}
            }
            foreach(string warning in result.Warnings)retellingIssues.Rows.Add("—","—",warning);
            var allParagraphs=result.Parts.SelectMany(p=>p.Paragraphs).ToArray();
            if(result.Integrity is {} integrity)foreach(var issue in integrity.Issues){if(result.Nonfiction!=null&&result.Warnings.Contains(issue.Message))continue;int row=retellingIssues.Rows.Add("Итог",string.Join(", ",issue.Paragraphs),issue.Message);int p=issue.Paragraphs.FirstOrDefault();if(p>0&&p<=allParagraphs.Length)retellingIssues.Rows[row].Tag=allParagraphs[p-1];}
            string status=result.Integrity==null?"Итоговая проверка ещё не выполнена":!result.Integrity.Complete?$"Итоговая проверка: {result.Integrity.ParagraphsChecked}/{result.Integrity.ParagraphsTotal} абзацев":result.Integrity.Passed?(result.Mode=="about"?"Литературная оценка, обоснованность и отсутствие спойлеров проверены":"Обязательное содержание и связность проверены"):"Итоговая проверка: есть замечания";
            retellingSummary.Text=$"{(result.Complete?"Текст сформирован":"Сохранённый черновик")}: {result.Completed}/{result.Total} фрагментов. {result.Actual:N0} символов — {100.0*result.Actual/result.SourceLength:F1}% оригинала. Цель: {(result.Mode=="about"?"5000–6000":result.Target.ToString("N0"))}.\n{status}. Замечаний: {retellingIssues.Rows.Count}. Выберите абзац для просмотра источников.";
            if(result.Mode=="about")retellingSummary.Text=legacyAbout?"Сохранён прежний сюжетный обзор. Нажмите «Запустить», чтобы получить литературную оценку и рекомендацию читателю.":$"{(result.Complete?"Рассказ о книге готов":"Литературная оценка: сохранён черновик")}. {result.Actual:N0} знаков (ориентир 5000–6000).\n{status}. Замечаний: {retellingIssues.Rows.Count}. Выберите абзац для просмотра источников.";
            if(staleReview)retellingSummary.Text=$"Рассказ сохранён: {result.Actual:N0} знаков. Замечания относятся к прежним правилам проверки.\nНажмите «Перепроверить текст»: обновится только проверка, сам рассказ сохранится.";
            if(retellingNeedsRepair)retellingSummary.Text=$"Нужна доработка: {retellingIssues.Rows.Count} замечаний. Сохранено {result.Actual:N0} знаков. Проверено {result.Integrity!.ParagraphsChecked}/{result.Integrity.ParagraphsTotal} абзацев.\nНажмите «Исправить замечания»: программа отредактирует сохранённый текст и проверит его. Анализ книги повторяться не будет.";

            if(result.Version==SceneRetelling.Version)
                retellingSummary.Text=$"Пересказ по сценам · {result.Actual:N0} знаков ({100.0*result.Actual/result.SourceLength:F1}%). "+string.Join(" ",result.Integrity?.Checks.Select(c=>c.Summary)??[]);
            else LoadSignificanceViews();
            if(result.Nonfiction is {} nf){
                foreach(DataGridViewRow row in retellingParts.Rows)if(row.Tag is RetellingPart part)row.Cells[4].Value=part.IntegrityVerified?"Проверены ссылки":"Есть замечания";
                string editorial=nf.Editorial is {} edit?$" Редактура LM Studio — {edit.AppliedEdits} правок, {edit.AppliedBridges} переходов. Интерпретации связей модели — {edit.ProposedRelations}. Пакетов с техническим возвратом к источнику — {edit.SourceOnlyPackets}.":"";
                if(nf.GraphRun is {} run) editorial=$" Luna — {run.LunaRequests}, Terra — {run.TerraRequests} зарезервированных запросов. Удержано до ${NonfictionGraphModels.Usd(run.ReservedUsd)} из ${NonfictionGraphModels.Usd(run.LimitUsd)}. Принято {run.RetainedSteps} связей, {run.Rewrites} правок и {run.Bridges} подводок.";
                if (nf.SemanticParts == null)
                    retellingSummary.Text=$"Научпоп · {Nonfiction.ReadingClaims(nf).Length} тезисов, {nf.Arguments.Length} связей между тезисами, {NonfictionEvidenceLinks.Build(nf).Length} связей внутри фрагментов, {result.Actual:N0} знаков.\n{(Nonfiction.Ready(result)?"Структура и адреса источников проверены":"Сохранён черновик с замечаниями")}.{editorial} «Тезисы и источники» открывает оригинал.";
                if (nf.SemanticParts is { } semantic)
                {
                    int checkedParts = semantic.Count(p => p.Status is "accepted" or "no-thesis");
                    string state = NonfictionUnchecked.IsResult(result) ? NonfictionUnchecked.Status(result) + "." :
                        result.Complete ? "Смысловые части и адреса проверены." : "Сохранён черновик.";
                    retellingSummary.Text = $"Научпоп · Проверено {checkedParts}/{semantic.Length} частей. {nf.Claims.Length} тезисов.\n{state}{editorial} «Тезисы и источники» показывает карту частей и оригинал.";
                }
            }
            if(result.Mode==QuickAbout.Mode){retellingSummary.Text=$"Быстрый обзор · {QuickAbout.Volume(result)}.\n{QuickAbout.ResultScope(result)}";foreach(DataGridViewRow row in retellingParts.Rows)row.Cells[4].Value="Формат и объём";}
            if(result.Nonfiction is {} styled)
            {
                var blocks=styled.Passages.SelectMany(p=>p.Blocks).ToDictionary(b=>b.Id);
                using var thesisFont=new Font(retellingText.Font.FontFamily,retellingText.Font.Size+2,FontStyle.Bold);
                foreach(var range in retellingParagraphRanges)
                {
                    var block=blocks.GetValueOrDefault(range.Paragraph.VariantId??"");
                    string role=block?.DetailRole??block?.Kind??range.Paragraph.FormatKind;
                    retellingText.Select(range.Start,Math.Max(0,range.End-range.Start));
                    retellingText.SelectionFont=role=="thesis"?thesisFont:retellingText.Font;
                    retellingText.SelectionColor=role=="thesis"?Color.Black:ReaderThesisLayout.BeforeThesis(role)?Color.FromArgb(48,88,105):
                        role=="example"?Color.FromArgb(66,89,50):Color.FromArgb(95,66,109);
                }
                retellingText.Select(Math.Min(position,retellingText.TextLength),0);
            }
        }finally{updatingRetelling=false;}
        if(!processingClock.IsRunning){
            chunkStatus.Text=RetellingOutcome(result);chunkStatus.ForeColor=RetellingReady(result)?Color.FromArgb(35,105,65):Color.DarkOrange;
            processingLabel.Text=RetellingOutcomeCompact(result);processingLabel.ToolTipText=chunkStatus.Text;
            responseLabel.Visible=responseBar.Visible=false;processingBar.Visible=false;processingEta.Visible=false;processingActivity.Text="Не выполняется";
        }
    }
    private string RetellingOutcomeCompact(RetellingResult result)=>
        NonfictionUnchecked.IsResult(result) ? NonfictionUnchecked.Status(result) : $"{(RetellingReady(result)?"Текст готов":retellingNeedsRepair?"Нужна доработка":result.Mode!="about"&&result.Integrity?.Passed==true&&!RetellingProtocol.InRange(result.Mode,result.Actual,result.Target)?"Объём вне допуска":result.Integrity?.Complete==true?"Нужна перепроверка":"Сохранён черновик")} · {result.Actual:N0} знаков · проверено {result.Integrity?.ParagraphsChecked??0}/{result.Integrity?.ParagraphsTotal??result.Parts.Sum(p=>p.Paragraphs.Length)} · замечаний: {retellingIssues.Rows.Count}";
    private NonfictionDeferredFragment[] ActiveDeferred(RetellingResult? result)
    {
        var fragments = result?.Nonfiction?.GraphRun?.DeferredFragments ?? [];
        return retellingFolder is { } folder ? fragments.Where(item =>
            NonfictionGraphModels.IsDeferredActive(Path.Combine(folder, Nonfiction.Mode), item)).ToArray() : fragments;
    }
    private string RetellingOutcome(RetellingResult result)
    {
        if (NonfictionUnchecked.IsResult(result)) return NonfictionUnchecked.Status(result);
        if(result.Mode!="about"&&result.Integrity is {Complete:true,Passed:true}&&!RetellingProtocol.InRange(result.Mode,result.Actual,result.Target)){
            bool attempted=result.Parts.Length>0&&(result.Version==RetellingProtocol.Version&&result.Parts.All(p=>p.VolumePolicy==RetellingVolume.PlanPolicy)||
                result.Version==SignificanceProtocol.Version&&result.Parts.All(p=>!RetellingVolume.ShouldAdjust(result.Mode,result.Actual,result.Target,string.Join("\n\n",p.Paragraphs.Select(q=>q.Text)).Length,p.Target)||!RetellingVolume.NeedsPass(p,true)));
            return $"Содержание проверено, но объём вне допуска: {result.Actual:N0} знаков; требуется {Math.Ceiling(result.Target*.85):N0}–{Math.Floor(result.Target*1.15):N0}. "+
                (attempted?"Сохранённый текст и этапы доступны. Коррекция объёма уже выполнена; повторный запуск не отправит те же запросы.":"Нажмите «Запустить»: сохранённые этапы будут использованы повторно.");
        }
        string status=RetellingReady(result)?"Обработка завершена. Текст готов":
            result.Integrity?.Complete==true?"Обработка завершена с замечаниями. Текст пока не прошёл проверку":
            "Обработка остановлена. Черновик сохранён, проверка не закончена";
        string checkedCount=result.Integrity is {} report?$" Проверено абзацев: {report.ParagraphsChecked}/{report.ParagraphsTotal}.":"";
        string next=retellingNeedsRepair?" Нажмите «Исправить замечания»: редакция сохранённого текста и повторная проверка, без повторного анализа книги.":
            result.Version==LiteraryAbout.Version&&result.Integrity?.Complete==true&&!LiteraryAbout.CurrentVerification(result)?" Правила проверки изменились. Нажмите «Перепроверить текст».":
            !RetellingReady(result)?" Нажмите «Запустить», чтобы продолжить с сохранённого места.":"";
        return $"{status}. Сохранено {result.Actual:N0} знаков.{checkedCount} Замечаний: {retellingIssues.Rows.Count}.{next}";
    }
    private void ShowRetellingSources(IEnumerable<string> ids)
    {
        if(retellingResult?.Nonfiction is {} nf){retellingSources.Rows.Clear();var selected=ids.ToHashSet();foreach(var s in nf.Sources.Where(s=>selected.Contains(s.Id))){int n=retellingSources.Rows.Add(s.Component=="notes"?"Прим.":"Текст",s.Paragraph,s.Sentence,s.Text);if(s.Component=="body")retellingSources.Rows[n].Tag=new KinshipCitation(nf.BookId,0,s.Paragraph,s.Sentence,1,s.Start,s.End,s.Text);}return;}
        if(retellingResult==null)return;retellingSources.Rows.Clear();foreach(var c in RetellingPlanning.Evidence(retellingResult,ids)){int row=retellingSources.Rows.Add(c.ChunkNumber,c.ParagraphNumber,c.SentenceNumber,c.Quote);retellingSources.Rows[row].Tag=c;}
        if(retellingSources.Rows.Count>0){retellingSources.CurrentCell=retellingSources.Rows[0].Cells[0];if(retellingSources.Rows[0].Tag is KinshipCitation c){ShowNavigationCitation(c);readingLocation.Text=readingLocation.Text.Replace("Связанные графы","Пересказ");}}
    }
    private LibraryStage[]? RetellingStages()=>resultsFolder==null||kinshipGraph==null?null:WithStageModels(LibraryCatalog.DescribeStages(resultsFolder,kinshipGraph,eventFolder,OperationProvider("retelling"),OperationModel("retelling")),"retelling",stageProfile);
    private async Task CreateRetelling()
    {
        if(bookLoading||chunkRunning||kinshipRunning||eventRunning||retellingRunning||refreshing)return;
        // A click queued during a selection change must use the restored revision state.
        while(true){
            var restoring=ViewRestoration;await restoring;
            if(IsDisposed||Disposing)return;
            if(ReferenceEquals(restoring,ViewRestoration))break;
        }
        if(bookLoading||chunkRunning||kinshipRunning||eventRunning||retellingRunning||refreshing)return;
        if(!ReadyForRetelling){chunkStatus.Text="Сначала завершите анализ героев и событий.";AppLog.Write("retelling.start.blocked",new{Provider=LlmProvider,Model=LlmModel,Reason="missing_complete_graphs"});return;}
        if(!stageProfile.Enabled && string.IsNullOrWhiteSpace(LlmModel)){chunkStatus.Text="Выберите модель для пересказа.";return;}
        var book=LoadedBook!;var people=kinshipGraph!;var graph=eventGraph!;string source=OperationProvider("retelling"),model=OperationModel("retelling"),mode=RetellingMode,chunkFolder=resultsFolder!;bool significance=SignificanceMethod,revise=retellingNeedsRepair;var stages=RetellingStages();
        AppLog.Write("retelling.start",new{Provider=source,Model=model,Mode=mode,Method=significance?"significance":"plan",RevisionRequested=revise,CharacterProvider=people.Provider,CharacterModel=people.Model,EventSource=eventModelSource});
        SaveSettings();retellingRunning=true;SetChunkBusy(true);indexTabs.SelectedTab=retellingTab;StartProcessingStatus(revise?"Исправление замечаний в сохранённом тексте":"Подготовка пересказа",revise?WorkflowPhase.Writing:WorkflowPhase.Selection);chunkCancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try{
            using var guard=new FileStream(Path.Combine(ResultStore.DefaultRoot,"processing.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            using var client=new HttpClient{Timeout=Timeout.InfiniteTimeSpan};await using var operation=CreateOperationModel(client);var llm=operation.Model;
            retellingFolder=significance?SignificanceRetelling.Folder(chunkFolder,people,graph,source,model,stages):RetellingAnalysis.Folder(chunkFolder,people,graph,source,model,stages);SaveOperationProfile(retellingFolder);
            using var accounting=RetellingAccounting.Begin(Path.Combine(retellingFolder,mode));
            var progress=new Progress<string>(s=>{if(!IsDisposed&&retellingRunning)chunkStatus.Text=s;});
            var publish = PublishOnUi<RetellingResult>(ShowRetelling,latestOnly:true);
            var result=await Task.Run(async () => significance?await SignificanceRetelling.Run(book,Chunking.LoadChunks(chunkFolder,book),chunkFolder,people,graph,source,model,mode,llm,progress,publish,chunkCancellation.Token,measuredProgress,stages,revise):
                await RetellingAnalysis.Run(book,Chunking.LoadChunks(chunkFolder,book),chunkFolder,people,graph,source,model,mode,llm,progress,publish,chunkCancellation.Token,measuredProgress,stages,revise),chunkCancellation.Token);
            ShowRetelling(result);
            await significanceLoading;
            chunkStatus.ForeColor=RetellingReady(result)?Color.FromArgb(35,105,65):Color.DarkOrange;
            chunkStatus.Text=RetellingOutcome(result);
            processingCompletionSummary=RetellingOutcomeCompact(result);
            AppLog.Write("retelling.finished",new{result.Complete,result.Actual,IntegrityComplete=result.Integrity?.Complete,Passed=result.Integrity?.Passed,Issues=retellingIssues.Rows.Count,CanRevise=retellingNeedsRepair});
        }catch(OperationCanceledException){chunkStatus.Text="Пересказ остановлен или истекло время ответа. Подготовка и готовые фрагменты сохранены; повторный запуск продолжит работу.";}
        catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException){AppLog.Write("retelling.failed",error:ex);chunkStatus.ForeColor=Color.Firebrick;chunkStatus.Text="Пересказ: "+AppLog.Redact(ex.Message)+" Промежуточные результаты сохранены.";}
        finally{chunkCancellation.Dispose();chunkCancellation=null;retellingRunning=false;SetChunkBusy(false);StopProcessingStatus();if(closeAfterChunk)Close();}
    }
}
