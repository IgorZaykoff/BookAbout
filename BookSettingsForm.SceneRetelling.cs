// Отображает сохранённую карту и запускает сценовый пересказ. Выбор процента, метода и профиля
// участвует в поиске папки конкретной редакции.

using BookForm.Providers;
using System.Collections.Concurrent;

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
    private SceneRunSelection SceneSelection(BookDocument book) => new(
        Path.Combine(ResultStore.DefaultRoot,"books",TextIndex.For(book).BookId), RetellingMode,
        SignificanceMethod, CompactPlanMethod, SceneModelChoice, FictionProfileKey);

    private void DisplaySceneMap(string run)
    {
        sceneMapGrid.Rows.Clear();
        var timings=SceneRunSelection.ReadTimings(run,RetellingMode);
        if(timings.Count>0)retellingSummary.Text+="\n"+string.Join(" · ",timings.Select(t=>t.Key+" "+DurationText(t.Value)));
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

    // Пока диск читается в другом потоке, пользователь может сменить книгу или схему. Перед публикацией
    // перепроверяются ревизия, объект книги и параметры выбора.
    async Task<bool> RestoreSceneResult()
    {
        if(LoadedBook is not {} book || !SceneRetelling.Supports(RetellingMode))return false;
        int revision=retellingViewRead;
        var selection = SceneSelection(book);
        var saved = await Task.Run(selection.Restore,lifetime.Token);
        if(saved == null || revision != retellingViewRead || !ReferenceEquals(book,LoadedBook) || selection != SceneSelection(book)) return false;
        retellingFolder = saved.Folder;
        if(saved.Result is not {} result)
        {
            retellingResult=null;
            retellingSummary.Text=$"Пересказ приостановлен. Пакетов текста на диске: {saved.Parts}. «Запустить» продолжит с сохранённого места.";
            DisplaySceneMap(saved.Folder);
            return true;
        }
        ShowRetelling(result);DisplaySceneMap(saved.Folder);
        if(UseWorkProfiles && WorkSelection(FictionWorkRoute).Profile==WorkModelProfile.Quality &&
            ResultReadiness.Ready(result) && !SceneRetelling.ActorAuditCompleted(result))
            retellingSummary.Text+="\nНажмите «Запустить», чтобы сверить действия персонажей во всех сценах готового текста.";
        RestoreWorkflow();
        return true;
    }

    async Task<bool> CreateSceneRetelling(BookDocument book,string mode)
    {
        SaveSettings();
        bool significance=SignificanceMethod, compact=CompactPlanMethod;
        string choice=SceneModelChoice;
        string embedding=EmbeddingModel;
        var route=FictionWorkRoute;
        var selection=WorkSelection(route);
        string profileKey=FictionProfileKey;
        var runSelection=SceneSelection(book);
        using var routing=UseWorkProfiles?OpenWorkModels(route):null;
        bool auditActors=routing!=null && selection.Profile==WorkModelProfile.Quality;
        retellingRunning=true;
        chunkCancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token=chunkCancellation.Token;
        StartProcessingStatus(auditActors?"Художественный пересказ · Качество":"Локальный художественный пересказ",
            WorkflowPhase.Preparation);
        try
        {
            if(await RestoreSceneResult() && retellingFolder is {} previousFolder &&
                await Task.Run(()=>SceneRunSelection.CanReuse(retellingResult,auditActors,Path.Combine(previousFolder,mode)),token))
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
            retellingFolder=runSelection.Select(model);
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
                    LocalModelSettings.For(model).Streams,Ask,progress,token,compact,profileKey,stages,auditActors,WorkersFor,embedding),token);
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
