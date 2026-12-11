// Переносит настройки моделей между таблицей этапов и рабочим профилем. Доступность локальной модели
// проверяется по каталогу LM Studio.

using System.Net.Http;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private static readonly string StageSettingsPath=Path.Combine(ResultStore.SettingsFolder,"stage-models.json");
    private StageModelProfile stageProfile=StageModels.Defaults() with{Enabled=false};
    private readonly TabPage stageModelsPage=new("Настройки");
    private readonly TabControl settingsTabs=new(){Dock=DockStyle.Fill};
    private readonly TabPage difficultyPage=new("Группы сложности"),pipelineReferencePage=new("Порядок этапов · справка"),parametersPage=new("Параметры и подключения");
    private readonly DataGridView stageModelGrid=new(){Dock=DockStyle.Fill,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.AllCells,BackgroundColor=Color.White,BorderStyle=BorderStyle.FixedSingle};
    private readonly CheckBox useStageModels=new(){Text="Распределять работу по группам сложности",AutoSize=true};
    private readonly Label stageProfileStatus=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly Button restoreStageDefaults=new(){Text="По умолчанию",AutoSize=true},refreshStageModels=new(){Text="Проверить подключения",AutoSize=true},enterStageModel=new(){Text="Другая модель для группы…",AutoSize=true};
    private bool paintingStages,refreshingStages;
    private readonly HashSet<int> collapsedStageGroups=[];
    private sealed record StageAssignmentRow(int Difficulty,string StageId);
    internal StageModelProfile StageProfile=>stageProfile.Snapshot();
    private void InitializeStageModels(bool restore){
        string? warning=null;
        if(restore){
            stageProfile=StageModels.Defaults();
            if(File.Exists(StageSettingsPath))try{stageProfile=StageModels.UpgradeSettings(ResultStore.Read<StageModelProfile>(StageSettingsPath));}
            catch(Exception e)when(e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException){stageProfile=StageModels.Defaults();AppLog.Write("stage-settings.invalid",error:e);warning="Сохранённые настройки повреждены; восстановлены значения по умолчанию.";}
        }
        stageModelsPage.Padding=new(12);stageModelsPage.BackColor=BackColor;mainTabs.TabPages.Add(stageModelsPage);
        settingsTabs.TabPages.AddRange([pipelineReferencePage,parametersPage]);stageModelsPage.Controls.Add(settingsTabs);
        difficultyPage.Padding=new(16);difficultyPage.BackColor=BackColor;difficultyPage.AutoScroll=true;difficultyPage.AutoScrollMinSize=new(1050,640);
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=5,ColumnCount=1};
        layout.RowStyles.Add(new(SizeType.Absolute,48));layout.RowStyles.Add(new(SizeType.Absolute,66));layout.RowStyles.Add(new(SizeType.Absolute,42));layout.RowStyles.Add(new(SizeType.Percent,100));layout.RowStyles.Add(new(SizeType.Absolute,72));
        layout.Controls.Add(new Label{Text="Четыре группы — четыре назначения",Font=new Font(Font.FontFamily,18,FontStyle.Bold),Dock=DockStyle.Fill},0,0);
        layout.Controls.Add(new Label{Text="Gemma 4 — бесплатная локальная работа, в том числе длительная фоновая. Luna — единственная облачная модель.\nОдно изменение назначает модель всем этапам группы. Порядок выполнения не меняется и приведён в справке. Gemma 26B доступна для переноса сложной работы на локальный компьютер.",Dock=DockStyle.Fill},0,1);
        var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};bar.Controls.AddRange([restoreStageDefaults,refreshStageModels,enterStageModel]);layout.Controls.Add(bar,0,2);
        stageModelGrid.DefaultCellStyle.WrapMode=DataGridViewTriState.True;stageModelGrid.DefaultCellStyle.Padding=new Padding(8);stageModelGrid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
        stageModelGrid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        stageModelGrid.Columns.Add(new DataGridViewTextBoxColumn{Name="difficulty",HeaderText="Категория сложности",ReadOnly=true,FillWeight=22,MinimumWidth=210});
        stageModelGrid.Columns.Add(new DataGridViewComboBoxColumn{Name="model",HeaderText="Модель группы / этапа",DisplayMember="Name",ValueMember="Key",FillWeight=25,MinimumWidth=260});
        var parallel=new DataGridViewComboBoxColumn{Name="streams",HeaderText="Потоки",FillWeight=7,MinimumWidth=80};parallel.Items.AddRange(1,2,3,4);stageModelGrid.Columns.Add(parallel);
        stageModelGrid.Columns.Add(new DataGridViewTextBoxColumn{Name="stages",HeaderText="Какие этапы входят",ReadOnly=true,FillWeight=46,MinimumWidth=440});
        stageModelGrid.CurrentCellDirtyStateChanged+=(_,_)=>{if(stageModelGrid.IsCurrentCellDirty)stageModelGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        stageModelGrid.CellValueChanged+=StageCellChanged;
        stageModelGrid.CellClick+=(_,e)=>{
            if(e.RowIndex<0||e.ColumnIndex!=0||stageModelGrid.Rows[e.RowIndex].Tag is not int difficulty)return;
            if(!collapsedStageGroups.Add(difficulty))collapsedStageGroups.Remove(difficulty);
            PaintStageModels();
        };
        stageModelGrid.DataError+=(_,e)=>{e.ThrowException=false;stageProfileStatus.Text="Выберите модель из списка или используйте «Другая модель для группы».";};
        layout.Controls.Add(stageModelGrid,0,3);layout.Controls.Add(stageProfileStatus,0,4);difficultyPage.Controls.Add(layout);
        useStageModels.CheckedChanged+=(_,_)=>{if(paintingStages)return;stageProfile=stageProfile with{Enabled=useStageModels.Checked};StageSettingsChanged();};
        restoreStageDefaults.Click+=(_,_)=>{stageProfile=StageModels.Defaults();PaintStageModels();StageSettingsChanged();};
        refreshStageModels.Click+=async(_,_)=>await RefreshStageCatalogs();
        enterStageModel.Click+=(_,_)=>EnterStageModelId();
        InitializeSettingsParameters();InitializePipelineReference();PaintStageModels();
        if(warning!=null)stageProfileStatus.Text=warning+"\n"+stageProfileStatus.Text;
    }
    private List<StageModelPreset> GroupChoices(int difficulty){
        var choices=StageModels.Presets.ToList();
        foreach(var c in StageModels.AtDifficulty(difficulty).Select(s=>stageProfile.For(s.Id)).DistinctBy(c=>(c.Provider,c.Model)))
            if(!choices.Any(p=>p.Choice.Provider==c.Provider&&p.Choice.Model==c.Model))choices.Add(new(c.Provider+"|"+c.Model,StageModels.Title(c.Model)+" — "+c.Provider,c));
        if(stageProfile.DifficultyChoice(difficulty)==null)choices.Insert(0,new("mixed","Разные назначения (сохранены)",new("","",1)));
        return choices.Where(p=>p.Key=="mixed"||StageModels.EligibleForDifficulty(p.Choice,difficulty)).ToList();
    }
    private static DataGridViewTextBoxCell LocalStreamsCell(string model) => new()
    {
        Value = LocalModelSettings.StreamsFor(model),
        ToolTipText = "Задаётся для этой модели в разделе «Настройки → Модели LM Studio»."
    };

    private void PaintStageModels(){
        paintingStages=true;try{
            useStageModels.Checked=stageProfile.Enabled;stageModelGrid.Rows.Clear();
            foreach(var group in StageModels.DifficultyGroups){
                var choice=stageProfile.DifficultyChoice(group.Difficulty);int n=stageModelGrid.Rows.Add();var row=stageModelGrid.Rows[n];row.Tag=group.Difficulty;row.MinimumHeight=105;
                row.Cells[0].Value=(collapsedStageGroups.Contains(group.Difficulty)?"▶ ":"▼ ")+group.Title+"\n\n"+group.Purpose;var options=GroupChoices(group.Difficulty);
                ((DataGridViewComboBoxCell)row.Cells[1]).DataSource=options;
                row.Cells[1].Style.NullValue="Назначение сохранено; выберите подходящую модель";
                row.Cells[1].Value=choice==null?"mixed":options.FirstOrDefault(p=>p.Choice.Provider==choice.Provider&&p.Choice.Model==choice.Model)?.Key;
                if (choice?.Provider == "LM Studio")
                {
                    row.Cells[2] = LocalStreamsCell(choice.Model);
                    row.Cells[2].ReadOnly = true;
                }
                else row.Cells[2].Value=choice?.Parallelism;
                row.Cells[3].Value=string.Join("; ",StageModels.AtDifficulty(group.Difficulty).Where(s=>s.Group!="nonfiction").Select(s=>s.Title))+".";
                row.Cells[1].ToolTipText=choice==null?"Сохранены прежние индивидуальные назначения. Выбор модели заменит их для всей группы.":ModelAvailability(choice);
                row.Cells[0].ToolTipText="Нажмите для раскрытия или сворачивания этапов";
                if(!collapsedStageGroups.Contains(group.Difficulty))foreach(var stage in StageModels.AtDifficulty(group.Difficulty).Where(s=>s.Group!="nonfiction")){
                    var assignment=stageProfile.For(stage.Id);
                    var detail=new DataGridViewRow();
                    detail.Cells.Add(new DataGridViewTextBoxCell{Value="    ↳ "+stage.Title});
                    var stageOptions=GroupChoices(stage.Difficulty).Where(p=>p.Key!="mixed").ToList();
                    detail.Cells.Add(new DataGridViewComboBoxCell{DisplayMember="Name",ValueMember="Key",DataSource=stageOptions,
                        Value=stageOptions.FirstOrDefault(p=>p.Choice.Provider==assignment.Provider&&p.Choice.Model==assignment.Model)?.Key,
                        Style=new DataGridViewCellStyle{NullValue="Сохранённая модель не подходит; выберите другую"}});
                    var stageStreams=new DataGridViewComboBoxCell{Value=assignment.Parallelism};
                    stageStreams.Items.AddRange(1,2,3,4);
                    detail.Cells.Add(assignment.Provider == "LM Studio" ? LocalStreamsCell(assignment.Model) : stageStreams);
                    detail.Cells.Add(new DataGridViewTextBoxCell{Value=assignment.Model});
                    detail.Tag=new StageAssignmentRow(group.Difficulty,stage.Id);
                    detail.DefaultCellStyle.BackColor=Color.FromArgb(240,245,250);
                    stageModelGrid.Rows.Add(detail);
                    if (assignment.Provider == "LM Studio") detail.Cells[2].ReadOnly = true;
                }
            }
            UpdateStageStatus();
        }finally{paintingStages=false;}
    }
    private string ModelAvailability(StageModelChoice choice){
        string status=choice.Provider+" / "+choice.Model;
        if(modelLists.TryGetValue(choice.Provider,out var models))try{string id=StageModels.Resolve(choice.Model,models);status+="\n"+(models.Any(m=>m.Id==id)?"Есть в каталоге: "+id:"Не найдена в доступном каталоге");}catch(InvalidDataException e){status+="\n"+e.Message;}
        return status;
    }
    // У локального экземпляра число потоков задаётся в настройках модели. Выбор провайдера и изменение
    // доступной колонки должны сохранять индивидуальные назначения остальных стадий.
    private void StageCellChanged(object? sender,DataGridViewCellEventArgs e){
        if(paintingStages||e.RowIndex<0||e.ColumnIndex is not (1 or 2))return;
        var row=stageModelGrid.Rows[e.RowIndex];
        var stageRow=row.Tag as StageAssignmentRow;
        int difficulty=stageRow?.Difficulty??(row.Tag is int d?d:0);
        if(difficulty==0)return;
        var stages=StageModels.AtDifficulty(difficulty).Where(s=>stageRow==null||s.Id==stageRow.StageId).ToArray();
        if(e.ColumnIndex==1){
            var selected=GroupChoices(difficulty).FirstOrDefault(p=>p.Key==(string?)row.Cells[1].Value);
            if(selected==null||selected.Key=="mixed")return;
            foreach(var stage in stages){
                var previous=stageProfile.For(stage.Id);
                stageProfile.Stages[stage.Id]=previous.Provider==selected.Choice.Provider&&previous.Model==selected.Choice.Model
                    ?previous:selected.Choice;
            }
        }else{
            if(row.Cells[2].Value==null)return;
            int streams=Convert.ToInt32(row.Cells[2].Value);
            foreach(var stage in stages){
                var choice=stageProfile.For(stage.Id);
                if (choice.Provider != "LM Studio") stageProfile.Stages[stage.Id]=choice with{Parallelism=streams};
            }
        }
        StageSettingsChanged();
        // Rebuild after the combo box commit, preserving the visible position.
        BeginInvoke((Action)(()=>{
            if(IsDisposed)return;
            int first=stageModelGrid.FirstDisplayedScrollingRowIndex;
            object? tag=row.Tag;int column=e.ColumnIndex;
            PaintStageModels();
            foreach(DataGridViewRow current in stageModelGrid.Rows)
                if(Equals(current.Tag,tag)){stageModelGrid.CurrentCell=current.Cells[column];break;}
            if(first>=0&&first<stageModelGrid.Rows.Count)stageModelGrid.FirstDisplayedScrollingRowIndex=first;
        }));
    }
    private void StageSettingsChanged(){
        try{stageProfile.Validate();}catch(InvalidDataException e){stageProfileStatus.Text=e.Message;return;}
        if(persistSession)try{ResultStore.Write(StageSettingsPath,stageProfile);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){stageProfileStatus.Text="Не удалось сохранить настройки: "+e.Message;return;}
        UpdateStageStatus();ConfigureProvider();
    }
    private void UpdateStageStatus()=>stageProfileStatus.Text=(stageProfile.IsDefault?"Профиль: По умолчанию — локальные Gemma + Luna.":stageProfile.Enabled?"Профиль: Пользовательский. «По умолчанию» восстановит назначения для всех четырёх групп.":"Группы выключены: используется общая модель из раздела «Параметры и подключения».")+
        "\n★ — ориентир для 2B; ★★★★★★★ — используется Luna по умолчанию. Звёзды — оценка задач, не результат тестирования моделей.\n4B / 12B: до 3 запросов; 26B: по умолчанию 1. Порядок зависимых этапов сохраняется. Плата за локальную генерацию API не взимается.";
    private void EnterStageModelId(){
        if(stageModelGrid.CurrentRow?.Tag is not int difficulty)return;
        var choice=stageProfile.DifficultyChoice(difficulty)??StageModels.Defaults().DifficultyChoice(difficulty)!;
        using var dialog=new Form{Text="Модель всей группы",StartPosition=FormStartPosition.CenterParent,ClientSize=new(650,170),FormBorderStyle=FormBorderStyle.FixedDialog,MinimizeBox=false,MaximizeBox=false};
        var source=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,DataSource=LlmProviderOption.ForSettings,DisplayMember="Label",ValueMember="Id",Location=new(16,16),Width=250};source.SelectedValue=choice.Provider;
        var input=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Location=new(16,58),Width=618,DisplayMember="Name",ValueMember="Id"};
        void Fill(){string providerId=(string?)source.SelectedValue??choice.Provider;input.Items.Clear();input.Items.AddRange(modelLists.GetValueOrDefault(providerId,[]).Where(m=>StageModels.EligibleForDifficulty(new(providerId,m.Id,1),difficulty)).ToArray());if(input.Items.Count>0){input.SelectedIndex=0;foreach(ModelOption model in input.Items)if(model.Id==choice.Model){input.SelectedItem=model;break;}}}
        Fill();source.SelectedIndexChanged+=(_,_)=>Fill();
        var ok=new Button{Text="Применить ко всей группе",DialogResult=DialogResult.OK,Location=new(414,115),Width=220};dialog.Controls.AddRange([source,input,ok]);dialog.AcceptButton=ok;
        if(dialog.ShowDialog(this)!=DialogResult.OK||input.SelectedItem is not ModelOption)return;
        string providerId=(string)source.SelectedValue!;string model=SelectedModelId(input).Trim();
        var selected=providerId==choice.Provider&&model==choice.Model?choice:StageModels.RecommendedChoice(providerId,model);
        var candidate=stageProfile.Snapshot();candidate.AssignDifficulty(difficulty,selected);
        try{candidate.Validate();}catch(InvalidDataException e){stageProfileStatus.Text=e.Message;return;}
        stageProfile=candidate;PaintStageModels();StageSettingsChanged();
    }
    internal async Task RefreshStageCatalogs(){
        if(refreshingStages||chunkRunning||kinshipRunning||eventRunning||retellingRunning)return;
        refreshingStages=true;refreshStageModels.Enabled=false;stageProfileStatus.Text="Проверяю каталоги; генерация не запускается…";
        try{
            var catalog=new ModelCatalog(http);var local=Fetch(catalog.LmStudio(lifetime.Token));
            var openai=string.IsNullOrWhiteSpace(apiKey.Text)?null:Fetch(catalog.OpenAi(apiKey.Text,lifetime.Token));
            var l=await local;var a=openai==null?default:await openai;
            if(IsDisposed)return;
            if(l.Value!=null){modelLists["LM Studio"]=l.Value.Language;SetModels(embeddingModel,l.Value.Embedding,EmbeddingModel);}if(a.Value!=null)modelLists["GPT API"]=a.Value;
            PaintStageModels();var errors=new[]{l.Error,a.Error}.Where(x=>x!=null).ToList();
            if(l.Value?.Language.Length==0)errors.Add("LM Studio: языковые модели не найдены.");
            if(openai==null)errors.Add("Ключ OpenAI не задан; сохраните его в «Параметры и подключения».");
            stageProfileStatus.Text+="\n"+(errors.Count>0?string.Join(" ",errors):"Каталоги доступны. Доступность выбранной модели — в подсказке над её названием.");
            if(persistSession)SaveSettings();
        }finally{refreshingStages=false;if(!IsDisposed)refreshStageModels.Enabled=true;}
    }
    private string OperationProvider(string group)=>stageProfile.Enabled?"Профиль этапов":LlmProvider;
    private string OperationModel(string group)=>stageProfile.Enabled?"Этапы · "+stageProfile.Signature(group):LlmModel;
    private IDisposableModel CreateOperationModel(HttpClient client)=>new(stageProfile.Enabled?
        new StageModelRouter(client,stageProfile.Snapshot(),apiKey.Text,Path.Combine(ResultStore.DefaultRoot,"stage-request-cache")):
        new KinshipModel(client,LlmProvider,LlmModel,apiKey.Text));
    private sealed class IDisposableModel(IKinshipModel model):IKinshipModel,IDisposable,IAsyncDisposable{
        internal IKinshipModel Model=>model;public int Parallelism=>model.Parallelism;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>model.CountAsync(s,i,t);
        public Task<string> ExtractAsync(string s,string i,CancellationToken t)=>model.ExtractAsync(s,i,t);
        public Task<ContextBudget> GetBudgetAsync(CancellationToken t)=>model.GetBudgetAsync(t);
        public void Dispose(){if(model is IDisposable d)d.Dispose();}
        public async ValueTask DisposeAsync(){if(model is IAsyncDisposable d)await d.DisposeAsync();else Dispose();}
    }
    private void SaveOperationProfile(string folder){if(stageProfile.Enabled)ResultStore.Write(Path.Combine(folder,"model-profile.json"),stageProfile.Snapshot());}
    private static LibraryStage[] WithStageModels(LibraryStage[] stages,string group,StageModelProfile profile)=>!profile.Enabled?stages:
        stages.Where(s=>!new[]{"preparation","selection","writing","verification"}.Contains(s.Key)).Concat(StageModels.ForGroup(group).Select(s=>{var c=profile.For(s.Id);return new LibraryStage("model:"+s.Id,s.Title,c.Provider,c.Model);})).ToArray();
}
