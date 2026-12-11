using BookForm.Providers;
using System.Collections.Concurrent;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly DataGridView sceneMapGrid=IndexGrid();
    private readonly TabPage sceneMapTab=new("Карта сцен");
    string SceneModelChoice => UseWorkProfiles ? WorkModelSelection.Small : stageProfile.Enabled && stageProfile.For("writing").Provider=="LM Studio" ? stageProfile.For("writing").Model : OperationProvider("retelling")=="LM Studio" && !string.IsNullOrWhiteSpace(OperationModel("retelling"))
        ? OperationModel("retelling") : "@gemma4:12b";
    private string FictionProfileKey => UseWorkProfiles && (WorkSelection(FictionWorkRoute).Profile!=WorkModelProfile.Economy ||
        WorkSelection(FictionWorkRoute).OverridesFor(FictionWorkRoute)!=null)
        ? WorkSelection(FictionWorkRoute).Identity(FictionWorkRoute) : "";
    string ScenePointer(BookDocument book,string mode,bool significance,string choice)=>Path.Combine(ResultStore.DefaultRoot,"books",
        TextIndex.For(book).BookId,"chunks",SceneRetelling.Version,"selected",ResultStore.Hash(choice+significance+mode+(CompactPlanMethod?SceneRetelling.CompactMethod:"")+FictionProfileKey)+".json");

    private void DisplaySceneMap(string run)
    {
        sceneMapGrid.Rows.Clear();
        string timing=Path.Combine(run,RetellingMode,"timing.json");
        if(File.Exists(timing))
        {
            using var doc=JsonDocument.Parse(ResultStore.ReadText(timing));
            retellingSummary.Text+="\n"+string.Join(" · ",doc.RootElement.GetProperty("Seconds").EnumerateObject()
                .Select(p=>p.Name+" "+DurationText(p.Value.GetDouble())));
        }
        string graph=SceneRetelling.MapPath(run,CompactPlanMethod);
        if(!File.Exists(graph))return;
        if(!retellingViews.TabPages.Contains(sceneMapTab))
        {
            if(sceneMapGrid.Columns.Count==0)
            {
                foreach(string name in new[]{"Сцена","Событие","Герои","Следствие","Связи с предыдущими сценами"})sceneMapGrid.Columns.Add("c"+sceneMapGrid.Columns.Count,name);
                sceneMapGrid.Columns[1].FillWeight=260;sceneMapTab.Controls.Add(sceneMapGrid);
            }
            retellingViews.TabPages.Add(sceneMapTab);
        }
        var map=ResultStore.Read<SceneMap>(graph);
        var links=map.Links.ToLookup(l=>l.To);
        foreach(var s in map.Scenes)sceneMapGrid.Rows.Add(s.Id,s.Event,string.Join(", ",s.Actors),s.Consequence,
            string.Join(", ",links[s.Id].Select(l=>$"{l.Label} ({l.From} → {l.To})")));
    }

    async Task<bool> RestoreSceneResult()
    {
        if(LoadedBook is not {} book || !SceneRetelling.Supports(RetellingMode))return false;
        int revision=retellingViewRead;
        string mode=RetellingMode, pointer=ScenePointer(book,mode,SignificanceMethod,SceneModelChoice);
        if(!File.Exists(pointer))return false;
        string folder=SceneRetelling.Folder(Path.Combine(ResultStore.DefaultRoot,"books",TextIndex.For(book).BookId),SignificanceMethod,ResultStore.Read<string>(pointer),CompactPlanMethod,FictionProfileKey);
        string path=Path.Combine(folder,mode,"result.json");
        if(!File.Exists(path))
        {
            if(!Directory.Exists(folder))return false;
            retellingResult=null;
            retellingFolder=folder;
            string parts=Path.Combine(folder,mode,"parts");
            int count=Directory.Exists(parts)?Directory.EnumerateFiles(parts,"*.json").Count():0;
            retellingSummary.Text=$"Локальный пересказ приостановлен. Пакетов текста на диске: {count}. «Запустить» продолжит с сохранённого места.";
            DisplaySceneMap(folder);
            return true;
        }
        var result=await Task.Run(()=>LibraryCatalog.ReadResult(path),lifetime.Token);
        if(revision==retellingViewRead && ReferenceEquals(book,LoadedBook))
        {
            retellingFolder=folder;ShowRetelling(result);DisplaySceneMap(folder);
            if(UseWorkProfiles && WorkSelection(FictionWorkRoute).Profile==WorkModelProfile.Quality &&
                ResultReadiness.Ready(result) && !SceneRetelling.ActorAuditCompleted(result))
                retellingSummary.Text+="\nНажмите «Запустить», чтобы сверить действия персонажей во всех сценах готового текста.";
            RestoreWorkflow();
        }
        return true;
    }

    async Task<bool> CreateSceneRetelling(BookDocument book,string mode)
    {
        SaveSettings();
        bool significance=SignificanceMethod, compact=CompactPlanMethod;
        string choice=SceneModelChoice;
        var route=FictionWorkRoute;
        var selection=WorkSelection(route);
        string profileKey=FictionProfileKey;
        using var routing=UseWorkProfiles?OpenWorkModels(route):null;
        bool auditActors=routing!=null && selection.Profile==WorkModelProfile.Quality;
        retellingRunning=true;
        chunkCancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token=chunkCancellation.Token;
        StartProcessingStatus(auditActors?"Художественный пересказ · Качество":"Локальный художественный пересказ",
            WorkflowPhase.Preparation);
        try
        {
            if(await RestoreSceneResult() && RetellingReady(retellingResult) &&
                (!auditActors || SceneRetelling.ActorAuditCompleted(retellingResult)))
            {chunkStatus.Text="Открыт готовый пересказ из библиотеки.";return true;}
            using var http=NonfictionLocalModel.CreateClient();
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var overrides = routing == null ? null : selection.OverridesFor(route);
            bool customized = overrides != null;
            bool needsLocal = !customized || WorkModelSelection.Stages(route)
                .Any(stage => selection.Model(route, stage.Operation) != WorkModelSelection.Luna);
            ModelOption[] available = needsLocal ? (await new ModelCatalog(http).LmStudio(deadline.Token)).Language : [];
            // Keep the established map identity if its model is still available.
            string ResolveAnchor()
            {
                try { return StageModels.Resolve(choice, available); }
                catch (InvalidDataException) when (customized) { return choice; }
            }
            string model = overrides?.GetValueOrDefault("map") is { } map
                ? "scene-map/" + StageModels.Resolve(map, available) : ResolveAnchor();
            retellingFolder=SceneRetelling.Folder(Path.Combine(ResultStore.DefaultRoot,"books",TextIndex.For(book).BookId),significance,model,compact,profileKey);
            ResultStore.Write(ScenePointer(book,mode,significance,choice),model);
            var locals=new ConcurrentDictionary<string,Lazy<NonfictionLocalModel>>();
            string ResolveLocal(string selector) => !customized && selector == WorkModelSelection.Small
                ? model : StageModels.Resolve(selector, available);
            NonfictionLocalModel Local(string id) => locals.GetOrAdd(id,
                resolved => new Lazy<NonfictionLocalModel>(() => new(resolved))).Value;
            string requests=Path.Combine(retellingFolder,mode,"requests");
            LibraryStage Stage(string operation,string title)
            {
                string selected=selection.Model(route,operation);
                if (selected == WorkModelSelection.Luna) return new(operation, title, "GPT API", StageModels.Luna);
                try { selected = ResolveLocal(selected); }
                catch (InvalidDataException) { /* Resolve when the stage needs to send a request. */ }
                return new(operation, title, "LM Studio", selected);
            }
            LibraryStage[]? stages=routing==null?null:
                [compact?Stage("scene-map-write","Карта вместе с написанием"):Stage("scene-map","Карта при отсутствии сохранённой"),
                    Stage("scene-write","Написание"),Stage("scene-review","Выборочная сюжетная проверка")];
            if(auditActors && stages!=null)stages=[..stages,Stage("scene-actors","Действия персонажей во всех сценах")];
            async Task<string?> Ask(string system,string input,object schema,CancellationToken ct)
            {
                if(routing==null)return await SceneRetelling.Local(Local(model))(system,input,schema,ct);
                string operation=SceneRetelling.Operation(schema);
                async Task<string?> AskLocal(string prompt,string data,object format,CancellationToken t)
                {
                    string selected=selection.Model(route,operation);
                    return await SceneRetelling.Local(Local(ResolveLocal(selected)))(prompt,data,format,t);
                }
                return await routing.AskScene(operation,system,input,schema,requests,AskLocal,ct);
            }
            int WorkersFor(string operation)
            {
                if (routing == null) return LocalModelSettings.For(model).Streams;
                string selected = selection.Model(route, operation);
                if (selected == WorkModelSelection.Luna) return 3;
                return LocalModelSettings.For(ResolveLocal(selected)).Streams;
            }
            indexTabs.SelectedTab=retellingTab;
            var progress=measuredProgress;
            RetellingResult result;
            try
            {
                result=await Task.Run(()=>SceneRetelling.Run(ResultStore.DefaultRoot,book,mode,significance,model,
                    LocalModelSettings.For(model).Streams,Ask,progress,token,compact,profileKey,stages,auditActors,WorkersFor),token);
            }
            finally
            {
                foreach(var extra in locals.Values)
                    if(extra.IsValueCreated)await extra.Value.DisposeAsync();
            }
            ShowRetelling(result);DisplaySceneMap(retellingFolder);indexTabs.SelectedTab=retellingTab;
            chunkStatus.Text=ResultReadiness.Ready(result)?$"Пересказ готов. {result.Actual:N0} знаков · {(routing==null?model:WorkSelection(route).Summary(route))}.":
                string.Join(" ",result.Integrity!.Issues.Select(i=>i.Message));
            return RetellingReady(result);
        }
        finally {retellingRunning=false;StopProcessingStatus();chunkCancellation.Dispose();chunkCancellation=null;}
    }
}
