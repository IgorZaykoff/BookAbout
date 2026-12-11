// Показывает оценку значимости объектов и основания отбора. Выбранное решение связано с цитатами,
// которые пользователь может открыть в книге.

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly TabPage significanceWeightsPage=new("Значимость"),significanceDecisionsPage=new("Отбор");
    private readonly DataGridView significanceWeights=IndexGrid(),significanceDecisions=IndexGrid();
    private string? significanceDetailsKey;
    private RetellingResult? significanceSources;
    private int significanceViewRead;
    private Task significanceLoading=Task.CompletedTask;
    private void InitializeSignificanceViews(){
        foreach(string title in new[]{"Объект","Вес","Сохранить обязательно","Основание оценки"})significanceWeights.Columns.Add("c"+significanceWeights.Columns.Count,title);
        foreach(string title in new[]{"Шаг","Вес","Исключённые объекты","Было → осталось","Основание"})significanceDecisions.Columns.Add("c"+significanceDecisions.Columns.Count,title);
        significanceWeights.Columns[3].FillWeight=260;significanceDecisions.Columns[4].FillWeight=220;
        significanceWeightsPage.Controls.Add(significanceWeights);significanceDecisionsPage.Controls.Add(significanceDecisions);retellingViews.TabPages.AddRange([significanceWeightsPage,significanceDecisionsPage]);
        foreach(var grid in new[]{significanceWeights,significanceDecisions}){
            foreach(DataGridViewColumn col in grid.Columns)col.SortMode=DataGridViewColumnSortMode.NotSortable;
            grid.CurrentCellChanged+=(_,_)=>{if(!updatingRetelling&&grid.CurrentRow?.Tag is string[] ids)ShowSelectionSources(ids);};
        }
        retellingViews.SelectedIndexChanged+=(_,_)=>{var grid=retellingViews.SelectedTab==significanceWeightsPage?significanceWeights:retellingViews.SelectedTab==significanceDecisionsPage?significanceDecisions:null;if(grid?.CurrentRow?.Tag is string[] ids)ShowSelectionSources(ids);};
    }
    private void ClearSignificanceViews(){significanceViewRead++;significanceWeights.Rows.Clear();significanceDecisions.Rows.Clear();significanceDetailsKey=null;significanceSources=null;}
    private void LoadSignificanceViews()=>significanceLoading=LoadSignificanceViewsAsync();
    private async Task LoadSignificanceViewsAsync(){
        if(!SignificanceMethod||retellingFolder==null)return;
        string folder=retellingFolder,mode=RetellingMode;string? previousKey=significanceDetailsKey;var result=retellingResult;var book=LoadedBook;
        int read=++significanceViewRead,run=processingRun,method=retellingMethod.SelectedIndex;
        bool Current()=>!IsDisposed&&!Disposing&&read==significanceViewRead&&run==processingRun&&ReferenceEquals(book,LoadedBook)&&
            retellingFolder==folder&&RetellingMode==mode&&retellingMethod.SelectedIndex==method&&ReferenceEquals(result,retellingResult);
        try{
            var publish=await Task.Run<Action?>(()=>{
            string aboutPath=Path.Combine(folder,"about","whole-book-v3","grounded-plan.json");
            string projectionPath=Path.Combine(folder,mode,"safe-fragments","projection.json"),verifiedPath=Path.Combine(folder,"fragment-graph",FragmentProtocol.Policy,"verified-graph.json");
            bool verified=mode!="about"&&File.Exists(verifiedPath)&&result!=null;
            string key=folder+"|"+mode+"|"+(File.Exists(aboutPath)?File.GetLastWriteTimeUtc(aboutPath).Ticks:0)+"|"+result?.References.Length+"|"+(File.Exists(projectionPath)?File.GetLastWriteTimeUtc(projectionPath).Ticks:0);if(previousKey==key)return null;
            string scores=Path.Combine(folder,"ratings.json"),objectsPath=Path.Combine(folder,"objects.json"),citations=Path.Combine(folder,"citations.json");
            if(!File.Exists(citations)||!verified&&(!File.Exists(scores)||!File.Exists(objectsPath)))return null;
            var graph=verified?ResultStore.Read<FragmentVerifiedGraph>(verifiedPath):null;
            string meaningsPath=Path.Combine(folder,mode,"safe-fragments","meanings","projection-meanings.json");
            if(graph!=null&&File.Exists(meaningsPath)){using var meanings=System.Text.Json.JsonDocument.Parse(ResultStore.ReadText(meaningsPath));graph=graph with{Anchors=System.Text.Json.JsonSerializer.Deserialize<FragmentAnchor[]>(meanings.RootElement.GetProperty("Projected").GetRawText())!};}
            var projection=verified&&File.Exists(projectionPath)?ResultStore.Read<FragmentProjection>(projectionPath):null;
            var objects=graph==null?ResultStore.Read<SignificanceObject[]>(objectsPath):graph.Anchors.Select(a=>new SignificanceObject(a.Id,a.Kind,a.Text,a.Evidence.SelectMany(e=>result!.References.Where(r=>r.Id==e.Unit).SelectMany(r=>r.Sources)).Distinct().ToArray(),a.Requires)).ToArray();
            var ratings=graph==null?ResultStore.Read<SignificanceRating[]>(scores):graph.Anchors.Select(a=>new SignificanceRating(a.Id,a.Weight,$"Проверено по оригиналу; статус: {a.Status}. Предпосылок: {a.Requires.Length}.",projection?.Anchors.Contains(a.Id)??a.Core,a.Requires)).ToArray();
            if(objects.Any(o=>o==null||o.Id==null||o.Text==null||o.Sources==null)||ratings.Any(r=>r==null||r.Id==null||r.Reason==null))
                throw new InvalidDataException("Неполные сохранённые оценки значимости.");
            var names=objects.ToDictionary(o=>o.Id,o=>o.Text);
            var sources=new RetellingResult(SignificanceProtocol.Version,"","",mode,1,1,0,0,false,[],objects.Select(o=>new RetellingReference(o.Id,o.Text,o.Sources)).ToArray(),ResultStore.Read<KinshipCitation[]>(citations),[]);
            var core=mode=="about"&&File.Exists(aboutPath)?ResultStore.Read<AboutPlan>(aboutPath):null;
            string planPath=Path.Combine(folder,mode,"selection.json");
            var plan=core==null&&File.Exists(planPath)?ResultStore.Read<SignificancePlan>(planPath):null;
            if(core!=null&&(core.Points==null||core.Points.Any(p=>p==null||p.Sources==null))||
                plan!=null&&(plan.Decisions==null||plan.Decisions.Any(d=>d==null||d.Removed==null)))
                throw new InvalidDataException("Неполный сохранённый план отбора.");
            // Only this continuation touches controls; all files and records are ready.
            return ()=>{
            significanceSources=sources;
            significanceWeights.Rows.Clear();foreach(var r in ratings){int row=significanceWeights.Rows.Add(names.GetValueOrDefault(r.Id,r.Id),r.Weight,r.Essential||r.Weight>=9?"да":"нет",r.Reason);significanceWeights.Rows[row].Tag=new[]{r.Id};}
            significanceDecisions.Rows.Clear();
            if(core!=null){
                significanceDecisions.Columns[2].HeaderText="Смысловая опора";significanceDecisions.Columns[3].HeaderText="Объём обзора";
                if(result!=null)significanceSources=result;
                foreach(var p in core.Points){int row=significanceDecisions.Rows.Add(p.Id,p.Weight,p.Text,"5000–6000",p.Reason);significanceDecisions.Rows[row].Tag=p.Sources;}
                significanceDetailsKey=key;return;
            }
            significanceDecisions.Columns[2].HeaderText="Исключённые объекты";significanceDecisions.Columns[3].HeaderText="Было → осталось";
            if(projection!=null){
                significanceDecisions.Columns[2].HeaderText="Решение / затронутые опоры";
                foreach(var d in projection.Decisions){int row=significanceDecisions.Rows.Add(d.Step,"—",(d.Accepted?"Удалено: ":"Сохранено: ")+string.Join(", ",d.LostAnchors.Select(id=>names.GetValueOrDefault(id,id))),$"{d.Before:N0} → {(d.Accepted?d.After:d.Before):N0}",d.Reason);significanceDecisions.Rows[row].Tag=d.LostAnchors;}
                significanceDetailsKey=key;return;
            }
            if(plan==null)return;
            foreach(var d in plan.Decisions){int row=significanceDecisions.Rows.Add(d.Step,d.Weight,string.Join(", ",d.Removed),$"{d.Before:N0} → {d.After:N0}",d.Reason);significanceDecisions.Rows[row].Tag=d.Removed;}
            significanceDetailsKey=key;
            };
            },lifetime.Token);
            if(Current()){
                bool previous=updatingRetelling;updatingRetelling=true;
                try{publish?.Invoke();}finally{updatingRetelling=previous;}
            }
        }catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or OperationCanceledException or ArgumentException){if(Current())AppLog.Write("significance.details.failed",error:ex);}
    }
    private void ShowSelectionSources(string[] ids){
        if(significanceSources==null)return;retellingSources.Rows.Clear();foreach(var c in RetellingPlanning.Evidence(significanceSources,ids)){int row=retellingSources.Rows.Add(c.ChunkNumber,c.ParagraphNumber,c.SentenceNumber,c.Quote);retellingSources.Rows[row].Tag=c;}
        if(retellingSources.Rows.Count>0&&retellingSources.Rows[0].Tag is KinshipCitation first){retellingSources.CurrentCell=retellingSources.Rows[0].Cells[0];ShowNavigationCitation(first);}
    }
}
