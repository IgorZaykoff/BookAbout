// Разделяет счётчик этапа и часы всей операции. Сообщения предыдущего запуска не должны менять
// показания уже начавшейся работы.

using System.Diagnostics;
namespace BookForm;

public enum ProcessingActivity { None, Started, Finished, Failed }
public sealed record ProcessingProgress(string Stage,int Completed,int Total,WorkflowPhase? Phase=null)
{
    public string? Step { get; init; }
    public string? RequestId { get; init; }
    public ProcessingActivity Activity { get; init; }
}

// A resumed operation starts its timing baseline at the restored count, not at zero.
public sealed class StageEstimate(int initial,double started)
{
    public int Initial {get;}=initial;
    public double Started {get;}=started;
    public int Last {get;set;}=initial;
    public int Samples {get;set;}
    public double? Remaining(int done,int total,double now)=>done>=total?0:
        Samples<2||done<=Initial||now-Started<2?null:Math.Max(0,(total-done)*(now-Started)/(done-Initial));
}
public partial class BookSettingsForm
{
    private readonly ProcessingPower processingPower=new();
    private readonly StatusStrip processingStatus=new(){SizingGrip=false};
    private readonly ToolStripStatusLabel processingLabel=new(){Text="Готово к работе",Spring=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly ToolStripProgressBar processingBar=new(){Minimum=0,Maximum=1000,Width=110,Visible=false};
    private readonly ToolStripProgressBar responseBar=new(){Minimum=0,Maximum=1000,Width=85,Visible=false};
    private readonly ToolStripStatusLabel responseLabel=new(){Visible=false};
    private readonly ToolStripStatusLabel processingActivity=new(){Text="Не выполняется",AutoSize=false,Width=245,TextAlign=ContentAlignment.MiddleLeft};
    private readonly ToolStripStatusLabel processingEta=new(){Text="",Width=210,AutoSize=false,TextAlign=ContentAlignment.MiddleRight};
    private readonly ToolStripStatusLabel processingElapsed=new(){Text="",Width=140,AutoSize=false,TextAlign=ContentAlignment.MiddleRight};
    private readonly System.Windows.Forms.Timer processingTimer=new(){Interval=1000};
    private readonly Stopwatch processingClock=new();
    private readonly Dictionary<string,StageEstimate> processingStages=[];
    private readonly Dictionary<string,ProcessingProgress> processingCounts=[];
    private readonly Dictionary<string,double> processingRequests=[];
    private double? lastModelResponse;
    private ProcessingProgress? processingCurrent;
    private string? processingCompletionSummary;
    private IProgress<ProcessingProgress>? measuredProgress;
    private int processingRun;
    private string? chronologicalStep;
    internal static string ElapsedText(TimeSpan elapsed)=>"Прошло "+(long)elapsed.TotalHours+elapsed.ToString(@"\:mm\:ss");
    internal static string DurationText(double seconds)=>ElapsedText(TimeSpan.FromSeconds(Math.Max(0,seconds)))[7..];

    private void InitializeProcessingStatus()
    {
        processingStatus.Items.AddRange([processingLabel,processingBar,responseLabel,responseBar,processingActivity,processingElapsed,processingEta]);
        processingStatus.Height = processingStatus.PreferredSize.Height;
        processingStatus.AutoSize = false;
        Controls.Add(processingStatus);processingStatus.BringToFront();
        processingTimer.Tick+=(_,_)=>RefreshProcessingStatus();FormClosed+=(_,_)=>processingTimer.Dispose();
    }
    private static string StatusLine(string text)
    {
        int end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }
    // Каждому запуску назначается собственное состояние прогресса. Поздно доставленный отчёт предыдущей
    // операции не должен изменить новый счётчик.
    private void StartProcessingStatus(string stage, WorkflowPhase phase)
    {
        RestoreWorkflow(); workflow.Move(phase); PaintWorkflow();
        bool retellingOperation = phase >= WorkflowPhase.Selection;
        processingStages.Clear();processingCounts.Clear();processingRequests.Clear();lastModelResponse=null;
        processingCompletionSummary=null;
        chronologicalStep=null;
        processingBar.Visible=true;processingEta.Visible=true;
        processingClock.Restart();processingCurrent=new(stage,0,0,phase);
        int run=++processingRun;
        measuredProgress=new Progress<ProcessingProgress>(p=>{
            if(IsDisposed||!processingClock.IsRunning||run!=processingRun)return;
            double now=processingClock.Elapsed.TotalSeconds;
            string step=p.Step??p.Stage;
            if(p.Activity==ProcessingActivity.None&&chronologicalStep!=step){chronologicalStep=step;AppLog.Write("processing.step",new{Book=LoadedBook?.Title,Stage=p.Stage,Step=step,Phase=p.Phase?.ToString(),p.Completed,p.Total,ElapsedSeconds=now});}
            if(p.Activity!=ProcessingActivity.None){
                if(p.RequestId==null)return;
                if(p.Activity==ProcessingActivity.Started){
                    processingRequests.TryAdd(p.RequestId,now);
                    // Request labels describe retelling steps. For preparation, characters
                    // and events, only the operation's own reports can name the current step.
                    if(retellingOperation){
                        // Keep the counter of an unfinished step, but never reuse a finished pass.
                        processingCurrent=processingCounts.TryGetValue(step,out var count)&&count.Total>0&&count.Completed<count.Total
                            ? count : p with{Activity=ProcessingActivity.None,RequestId=null};
                        if(p.Phase is {} requestPhase&&workflow.Current!=requestPhase){workflow.Move(requestPhase);PaintWorkflow();}
                    }
                }else if(processingRequests.Remove(p.RequestId)&&p.Activity==ProcessingActivity.Finished)lastModelResponse=now;
                RefreshProcessingStatus();return;
            }
            if(p.Phase is {} phase){workflow.Move(phase);PaintWorkflow();}
            if(!processingStages.TryGetValue(step,out var estimate)||p.Completed<estimate.Last)
                processingStages[step]=estimate=new(p.Completed,now);
            if(p.Completed>estimate.Last)estimate.Samples++;
            estimate.Last=p.Completed;processingCurrent=p;processingCounts[step]=p;RefreshProcessingStatus();
        });
        processingTimer.Start();RefreshProcessingStatus();
    }
    private void RefreshProcessingStatus()
    {
        if(!processingClock.IsRunning||processingCompletionSummary!=null||processingCurrent is not {} p)return;
        double now=processingClock.Elapsed.TotalSeconds;
        processingElapsed.Text=ElapsedText(processingClock.Elapsed);
        string caption = StatusLine(p.Stage);
        processingLabel.Text=caption+(p.Total>0?$" · {p.Completed:N0} / {p.Total:N0} ({Math.Clamp(100.0*p.Completed/p.Total,0,100):F0}%)":"");
        processingBar.Style=p.Total>0?ProgressBarStyle.Continuous:ProgressBarStyle.Marquee;
        if(p.Total>0)processingBar.Value=(int)Math.Clamp(1000L*p.Completed/p.Total,0,1000);
        var live = KinshipModel.LiveResponses.Values.MinBy(response => response.Started);
        responseLabel.Visible=responseBar.Visible=live != null;
        if(live != null){
            int chars=Volatile.Read(ref live.Characters);
            responseLabel.Text=$"Ответ · {chars:N0} зн.";
            responseBar.Value=chars==0?0:(chars-1)%1000+1;
            responseBar.ToolTipText=responseLabel.ToolTipText="Старейший активный ответ Gemma. Одно заполнение шкалы — 1 000 полученных символов.";
        }
        string last=lastModelResponse is {} received?"Последний ответ "+DurationText(now-received)+" назад":"";
        processingActivity.Text=processingRequests.Count>0?$"Ожидаем ответов: {processingRequests.Count} · {DurationText(now-processingRequests.Values.Min())}":string.IsNullOrEmpty(last)?"Выполняется":last;
        double? remaining=p.Total>0?processingStages.GetValueOrDefault(p.Step??p.Stage)?.Remaining(p.Completed,p.Total,now):null;
        processingEta.Text=remaining is null?(p.Total>0?$"Осталось: {Math.Max(0,p.Total-p.Completed):N0}":processingRequests.Count>0?"Время зависит от модели":"Без оценки времени"):
            remaining<=0?(processingRequests.Count>0?"Ожидание ответа модели":"Подэтап завершён"):
            "До конца шага ≈ "+(remaining>=3600?((long)(remaining/3600))+" ч "+((int)(remaining%3600/60))+" мин":
                TimeSpan.FromSeconds(remaining.Value).ToString(@"m\:ss"));
        string activity=processingRequests.Count>0?$"В работе запросов к модели: {processingRequests.Count}. Самое долгое ожидание: {DurationText(now-processingRequests.Values.Min())}.":"";
        string detail=string.Join(" · ",new[]{processingLabel.Text,processingEta.Text,activity,last}.Where(s=>!string.IsNullOrEmpty(s))) +
            p.Stage[caption.Length..];
        // A request label (for example "text verification") can temporarily replace
        // the writing counter. Its unfinished work still bounds the book forecast.
        double? liveLowerBound=processingCounts.Values.Where(c=>c.Total>0&&c.Completed<c.Total)
            .Select(c=>processingStages.GetValueOrDefault(c.Step??c.Stage)?.Remaining(c.Completed,c.Total,now)).Append(remaining).Max();
        string forecast=PipelineTimeHint(liveLowerBound);processingEta.ToolTipText=forecast;
        if(forecast.Length>0){detail+=" · "+forecast;workflowRoute.Text=forecast;}
        processingLabel.ToolTipText=detail;processingActivity.ToolTipText=activity+" "+last;
        if(processingClock.IsRunning){
            chunkStatus.ForeColor=Color.FromArgb(75,95,120);
            chunkStatus.Text=chunkCancellation?.IsCancellationRequested==true?"Останавливаю; готовые результаты сохранены… "+activity:detail;
        }
    }
    // Останавливает обновление работающего индикатора и фиксирует длительность. Последний текст о
    // результате остаётся доступен пользователю.
    private void StopProcessingStatus()
    {
        processingTimer.Stop();processingClock.Stop();processingBar.Style=ProgressBarStyle.Continuous;
        responseLabel.Visible=responseBar.Visible=false;processingBar.Value=0;processingBar.Visible=false;processingEta.Visible=false;
        processingRequests.Clear();processingActivity.Text="Не выполняется";processingActivity.ToolTipText="Фоновых запросов нет. Последняя операция закончилась.";
        processingElapsed.Text="Затрачено "+DurationText(processingClock.Elapsed.TotalSeconds);
        processingLabel.Text=StatusLine(processingCompletionSummary??chunkStatus.Text);
        processingLabel.ToolTipText=processingLabel.Text;processingEta.Text="";
        var stopped = workflow.Current; RestoreWorkflow();
        if (stopped is {} phase && !workflow.Saved.Contains(phase)) workflow.Move(phase);
        workflow.Stop(RetellingReady(retellingResult),retellingResult?.Integrity?.Complete==true); PaintWorkflow();
    }
}
