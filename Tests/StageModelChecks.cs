// Проверяет совместимость стадии с моделью и запрет неподдерживаемой облачной генерации. Подставной
// обработчик фиксирует, дошло ли дело до сетевого запроса.

using BookForm;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

static class StageModelChecks
{
    // Проверяет влияние модели и её возможностей на стадии. Блокирующие правила должны срабатывать до
    // отправки HTTP-запроса.
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("cloud_generation_rejects_prohibited_models_before_network",async()=>{
            using var http = new HttpClient(new NoNetwork());
            using var client = new BookForm.Providers.CloudModelClient(http);
            var luna = BookForm.Providers.CloudModelClient.OpenAiModel(StageModels.Luna);
            foreach (var model in new[]{BookForm.Providers.CloudModelClient.OpenAiModel(StageModels.Terra),
                luna with { InstanceId = StageModels.Terra }, luna with { Provider = "ollama" }})
            {
                try { await client.Complete(model,"test","test",32,"guard",root,null,default,false,null,false); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("запрещена")) { continue; }
                throw new Exception("Forbidden generation passed the policy");
            }
        });
        await test("model_choices_admit_only_known_task_capabilities",()=>{
            foreach(var selected in new[]{StageModels.Presets.Single(p=>p.Key=="local26").Choice,StageModels.RecommendedChoice("LM Studio","gemma-4-26b-a4b-it-qat")})
                assert(selected.ContextTokens==16384&&selected.OutputTokens==4096&&selected.Parallelism==1,"Choosing Gemma26 lost practical resource limits");
            assert(!StageModels.EligibleForDifficulty(new("LM Studio","@gemma4:4b",3),6),"Small model offered for complex group");
            assert(StageModels.EligibleForDifficulty(new("LM Studio","gemma-4-26b-a4b-it-qat",1),6),"Known local model excluded");
            assert(!StageModels.EligibleForDifficulty(new("LM Studio","gemma-4-26b-a4b-it-qat",1),7),"Local model offered as independent responsible verifier");
            assert(StageModels.EligibleForDifficulty(new("LM Studio","qwen3.8-9b-distill",3),5),"Known Qwen model excluded");
            assert(!StageModels.EligibleForDifficulty(new("LM Studio","unknown-200b",1),3),"Size alone granted admission");
            foreach(var group in StageModels.DifficultyGroups)assert(StageModels.EligibleForDifficulty(StageModels.Defaults().DifficultyChoice(group.Difficulty)!,group.Difficulty),"Default is not eligible");
            return Task.CompletedTask;
        });
        await test("importance_schema_limits_results_to_requested_ids",()=>{
            string input=JsonSerializer.Serialize(new{requestedIds=new[]{"p7","p12"},characters=new[]{new{related="p1"}}});
            var schema=JsonSerializer.SerializeToElement(StoryProtocol.Schema(StoryProtocol.ImportanceInstructions,input));
            var items=schema.GetProperty("properties").GetProperty("importance");
            assert(items.GetProperty("minItems").GetInt32()==2&&items.GetProperty("maxItems").GetInt32()==2,"Missing exact batch count");
            assert(items.GetProperty("items").GetProperty("properties").GetProperty("id").GetProperty("enum").EnumerateArray().Select(x=>x.GetString()).SequenceEqual(new[]{"p7","p12"}),"Related identities leaked into requested set");
            return Task.CompletedTask;
        });
        await test("local_small_context_reserves_output_and_preserves_default_identity",async()=>{
            var choice=new StageModelChoice("LM Studio","stage-local-a",1);
            assert(!JsonSerializer.Serialize(choice).Contains("ContextTokens"),"Default cache identity changed");
            var profile=StageModels.Defaults();profile.Stages["writing"]=choice with{ContextTokens=16384,OutputTokens=4096};profile.Validate();
            using var handler=new LocalHandler();using var http=new HttpClient(handler);
            using var model=new KinshipModel(http,"LM Studio","stage-local-a","",1,16384,4096);
            var budget=await model.GetBudgetAsync(default);
            assert(handler.Context==16384&&budget.Capacity==16384&&budget.AnswerReserve==4096&&budget.InputLimit==11264,"Small context ignored or output not reserved");
            bool rejected=false;try{await model.FitBudgetAsync(11265,default);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Oversized request accepted");
        });
        await test("stage_profile_defaults_snapshot_and_roundtrip",()=>{
            var profile=StageModels.Defaults();profile.Validate();
            assert(profile.IsDefault&&profile.For("characters").Parallelism==3&&profile.For("understanding").Model==StageModels.Luna,"Wrong default routing");
            string path=Path.Combine(root,"stage-profile.json");ResultStore.Write(path,profile);
            var restored=ResultStore.Read<StageModelProfile>(path);restored.Validate();assert(restored.IsDefault,"Defaults did not roundtrip");
            string events=profile.Signature("events"),retelling=profile.Signature("retelling");
            restored.Stages["writing"]=new("GPT API","gpt-6.1-luna",3);
            assert(!restored.IsDefault&&restored.Signature("events")==events&&restored.Signature("retelling")!=retelling,"Changing writing invalidates unrelated stages");
            var copy=restored.Snapshot();restored.Stages["writing"]=new("Ollama","gpt-oss:20b",1);
            assert(copy.For("writing").Model=="gpt-6.1-luna","Operation snapshot mutable");
            return Task.CompletedTask;
        });
        await test("difficulty_groups_cover_all_stages_and_migrate_without_losing_customizations",()=>{
            var profile=StageModels.Defaults();
            assert(StageModels.DifficultyGroups.SelectMany(g=>StageModels.AtDifficulty(g.Difficulty)).Select(s=>s.Id).Order().SequenceEqual(StageModels.All.Select(s=>s.Id).Order()),"Groups overlap or omit stages");
            assert(!profile.Stages.Values.Any(c=>c.Provider=="Ollama")&&profile.For("writing").Model==StageModels.Luna&&profile.For("identities").Model==StageModels.Luna,"Luna not the main model");
            assert(StageModels.Presets.Count(p=>p.Choice.Provider=="LM Studio")==3&&StageModels.Presets.Any(p=>p.Key=="local26"),"Local choices not preconfigured");
            var legacy=profile.Snapshot() with{Version=1};
            foreach (var stage in StageModels.All.Where(s => s.Group != "nonfiction" && (s.Difficulty == 7 || s.Id == "identities"))) legacy.Stages[stage.Id]=new("GPT API",StageModels.Terra,2);
            foreach(string id in new[]{"events","event-identities","ratings","writing","literary-write","editing"})legacy.Stages[id]=new("Ollama","gemma4:31b",1);
            assert(StageModels.Upgrade(legacy).IsDefault,"Previous recommended profile not upgraded");
            var oldProfile=legacy.Snapshot();foreach(var stage in StageModels.ForGroup("nonfiction").Where(s=>s.Group=="nonfiction"))oldProfile.Stages.Remove(stage.Id);
            assert(StageModels.Upgrade(oldProfile).IsDefault,"Saved profile without nonfiction stages not upgraded");
            var oldCustom=oldProfile with{Version=2};oldCustom.Stages["writing"]=new("GPT API","custom-writing",1);
            var extended=StageModels.Upgrade(oldCustom);extended.Validate();assert(extended.For("writing").Model==StageModels.Luna&&extended.Stages.ContainsKey("nf-extract"),"New stages lost old custom settings");
            var settings=StageModels.UpgradeSettings(oldCustom);
            assert(settings.For("writing")==extended.For("writing")&&settings.For("events")==StageModels.Defaults().For("events")&&
                !settings.Stages.Values.Any(choice=>choice.Provider=="Ollama")&&oldCustom.For("events").Provider=="Ollama",
                "Settings migration retained an Ollama assignment or replaced a supported custom model");
            legacy.Stages["writing"]=new("GPT API","my-model",1);var upgraded=StageModels.Upgrade(legacy);
            assert(upgraded.For("writing").Model==StageModels.Luna&&upgraded.DifficultyChoice(6)==null,"Custom mixed profile silently replaced");
            upgraded.AssignDifficulty(6,StageModels.Presets.Single(p=>p.Key=="local26").Choice);
            assert(StageModels.AtDifficulty(6).All(s=>upgraded.For(s.Id).Model=="@gemma4:26b"),"Group assignment incomplete");
            return Task.CompletedTask;
        });
        await test("stage_routing_covers_actual_prompt_contracts",()=>{
            int prompts=0;var covered=new HashSet<string>();
            foreach(var type in typeof(StageModels).Assembly.GetTypes())foreach(var field in type.GetFields(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)){
                if(!field.IsLiteral||field.FieldType!=typeof(string))continue;
                string value=(string?)field.GetRawConstantValue()??"";
                if(!Regex.IsMatch(value,@"^\s*(BOOK_|STORY_)[A-Z_]+V\d+\r?\n"))continue;
                covered.Add(StageModels.Classify(value));prompts++;
            }
            assert(prompts>=28&&StageModels.All.All(s=>covered.Contains(s.Id)),"Actual prompt missing from routing: "+string.Join(",",StageModels.All.Where(s=>!covered.Contains(s.Id)).Select(s=>s.Id)));
            try{StageModels.Classify("UNKNOWN");throw new Exception("Unknown protocol silently routed");}catch(InvalidDataException){}
            return Task.CompletedTask;
        });
        await test("cloud_defaults_dispatch_only_luna",async()=>{
            using var http=new HttpClient(new NoNetwork());var calls=new List<string>();
            using var router=new StageModelRouter(http,StageModels.Defaults(),"",Path.Combine(root,"default-routing"),c=>new Fake(c.Model){OnCall=()=>calls.Add(c.Model)});
            await RequestExecutor.Execute(new("events",EventProtocol.Instructions,"{}",Path.Combine(root,"default-runs","events")),router,default);
            await RequestExecutor.Execute(new("verify",MaterialRetellingReview.Prompt,"{}",Path.Combine(root,"default-runs","verify")),router,default);
            assert(calls.SequenceEqual(new[]{StageModels.Luna,StageModels.Luna}),"Defaults dispatch to wrong providers/models");
        });
        await test("stage_local_alias_requires_unique_exact_family_and_size",()=>{
            ModelOption[] catalog=[new("lm/gemma-4-4b-q4","Gemma 4 4B"),new("lm/gemma-4-26b-a4b","Gemma 4 26B A4B"),new("lm/qwen3.8-9b-q4","Qwen 3.8 9B")];
            assert(StageModels.Resolve("@gemma4:4b",catalog)==catalog[0].Id,"Active parameters confused with model size");
            assert(StageModels.Resolve("@qwen3.8:9b",catalog)==catalog[2].Id,"Qwen alias unresolved");
            foreach(var selector in new[]{"@gemma4:12b","@broken"})try{StageModels.Resolve(selector,catalog);throw new Exception("Missing family silently substituted");}catch(InvalidDataException){}
            assert(StageModels.Resolve("@gemma4:4b",[new("gemma-4-e4b-it-qat","Gemma 4 E4B Instruct"),new("gemma-4-26b-a4b-it-qat","Gemma 4 26B A4B Instruct QAT")])=="gemma-4-e4b-it-qat","E4B not recognized or confused with active size of 26B");
            try{StageModels.Resolve("@gemma4:4b",catalog.Append(new("other/gemma-4-4b-q8","Gemma 4 4B")));throw new Exception("Ambiguous quantization chosen silently");}catch(InvalidDataException){}
            return Task.CompletedTask;
        });
        await test("stage_local_alias_repairs_missing_id_and_reuses_new_cache_offline", async () =>
        {
            const string selector = "@gemma4:12b", oldId = "google/gemma-4-12b-qat", newId = "gemma-4-12b-it-qat";
            string cache = Path.Combine(root, "stage-renamed-alias");
            string binding = Path.Combine(cache, "bindings", ResultStore.Hash("LM Studio|" + selector) + ".json");
            ResultStore.Write(binding, oldId);
            var profile = Profile();
            profile.Stages["characters"] = new("LM Studio", selector, 1);
            using var handler = new RenamedLocalCatalog(newId);
            using var http = new HttpClient(handler);
            using (var router = new StageModelRouter(http, profile, "", cache))
            {
                var budget = await router.GetBudgetAsync(StoryProtocol.Instructions, default);
                assert(budget.Capacity > 0 && handler.CatalogRequests == 3 && ResultStore.Read<string>(binding) == newId,
                    "Missing exact ID did not refresh the saved family binding and retry preparation");
            }

            var request = new GenerationRequest("characters", StoryProtocol.Instructions, "{}", Path.Combine(root, "renamed-model-run", "one"));
            string prefix = Path.Combine(cache, "characters", ResultStore.Hash("LM Studio\n" + newId),
                ResultStore.Hash(request.System.ReplaceLineEndings("\n") + "\n" + request.Input));
            ResultStore.Text(prefix + ".response.json", "{}");
            using var offline = new HttpClient(new NoNetwork());
            using var resumed = new StageModelRouter(offline, profile, "", cache);
            var answer = await RequestExecutor.Execute(request, resumed, default);
            assert(answer == "{}" && ResultStore.ReadText(request.Prefix + ".routing.json").Contains(newId, StringComparison.Ordinal),
                "Updated binding lost offline replay or reported the previous model");
        });
        await test("stage_executor_routes_and_reuses_other_profiles_without_http",async()=>{
            using var http=new HttpClient(new NoNetwork());var profile=Profile();var models=new Dictionary<string,Fake>();
            IKinshipModel Factory(StageModelChoice c)=>models.TryGetValue(c.Model,out var m)?m:models[c.Model]=new(c.Model);
            string cache=Path.Combine(root,"stage-cache");var request=new GenerationRequest("writing",RetellingProtocol.Write,"{}",Path.Combine(root,"stage-runs","first"),999999,1);
            using(var router=new StageModelRouter(http,profile,"",cache,Factory)){
                await RequestExecutor.Execute(request,router,default);
                await RequestExecutor.Execute(request with{System=EventProtocol.Instructions,Prefix=request.Prefix+"events"},router,default);
            }
            assert(models["writer"].Calls==1&&models["events"].Calls==1&&models.Count==2,"Incorrect or eager model selection");
            profile.Stages["verification"]=new("LM Studio","new-auditor",2);
            using(var router=new StageModelRouter(http,profile,"",cache,Factory))await RequestExecutor.Execute(request with{Prefix=request.Prefix+"changed"},router,default);
            assert(models["writer"].Calls==1,"Unrelated profile change repeated generation");
            profile.Stages["writing"]=new("LM Studio","new-writer",2);
            using(var router=new StageModelRouter(http,profile,"",cache,Factory))await RequestExecutor.Execute(request,router,default);
            assert(models["new-writer"].Calls==1,"Changed model used old raw answer");
            using var routing=JsonDocument.Parse(ResultStore.ReadText(request.Prefix+".routing.json"));
            assert(routing.RootElement.GetProperty("Model").GetString()=="new-writer","Actual model provenance missing");
        });
        await test("stage_three_streams_bounded_and_validation_releases_slot",async()=>{
            using var http=new HttpClient(new NoNetwork());var profile=Profile();var fake=new Fake("shared");
            profile.Stages["writing"]=new("LM Studio","small-local",3);
            using var router=new StageModelRouter(http,profile,"",Path.Combine(root,"stage-streams"),_=>fake);
            await Task.WhenAll(Enumerable.Range(0,9).Select(i=>RequestExecutor.Execute(new("write",RetellingProtocol.Write,i.ToString(),Path.Combine(root,"stream-run",i.ToString())),router,default)));
            assert(fake.Peak==3&&fake.Calls==9,"Three local streams not honored");
            var sequential=Profile();sequential.Stages["writing"]=new("LM Studio","serial",1);
            using var nested=new StageModelRouter(http,sequential,"",Path.Combine(root,"stage-nested"),_=>new Fake("serial"));
            await RequestExecutor.Execute(new("write",RetellingProtocol.Write,"outer",Path.Combine(root,"nested","outer")),nested,default,
                read:async raw=>await RequestExecutor.Execute(new("repair",RetellingProtocol.Write,"inner",Path.Combine(root,"nested","inner")),nested,default)).WaitAsync(TimeSpan.FromSeconds(5));
        });
        await test("stage_json_repair_uses_assigned_model",async()=>{
            using var http=new HttpClient(new NoNetwork());var profile=Profile();var calls=new List<string>();
            using var router=new StageModelRouter(http,profile,"",Path.Combine(root,"stage-repair"),c=>new Fake(c.Model){Response=c.Model=="repair"?"{\"events\":[],\"links\":[],\"identities\":[]}":"broken",OnCall=()=>calls.Add(c.Model)});
            string prefix=Path.Combine(root,"stage-repair-run","one");
            string raw=await RequestExecutor.Execute(new("events",EventProtocol.Instructions,"{}",prefix),router,default,
                read:r=>JsonResponseRecovery.Read(r,prefix,EventProtocol.Instructions,"{}",router,default));
            assert(calls.SequenceEqual(new[]{"events","repair"})&&raw.StartsWith('{'),"Repair used original model or lost validation");
        });
        await test("local_reasoning_is_disabled",()=>{
            assert(KinshipModel.LocalReasoningEffort(["on","off"])=="none","Local reasoning left enabled");
            assert(KinshipModel.LocalReasoningEffort([])=="none","Reasoning defaults leaked through missing metadata");
            bool blocked=false;
            try { KinshipModel.LocalReasoningEffort(["low","medium","high"]); }
            catch(InvalidDataException) { blocked=true; }
            assert(blocked,"Model with mandatory reasoning was allowed");
            return Task.CompletedTask;
        });
        await test("semantic_correction_routes_ordinary_and_responsible_work_separately",()=>{
            assert(StageModels.Classify(SignificanceProtocol.Edit)=="writing","Initial writing route changed");
            assert(StageModels.Classify(SignificanceProtocol.Edit+"\n"+MaterialRetellingReview.CorrectionGuidance)=="editing","Ordinary correction ignored its model assignment");
            assert(StageModels.Classify(SignificanceProtocol.Edit+"\n"+RetellingVolume.Guidance)=="editing","Volume correction ignored its model assignment");
            assert(StageModels.Classify(MaterialRetellingReview.CriticalCorrectionPrompt)=="verification","Responsible correction did not use the verification group");
            string input="{\"source\":[{\"id\":\"s1\"}],\"obligations\":[],\"paragraphCount\":1}";
            assert(JsonSerializer.Serialize(StoryProtocol.Schema(MaterialRetellingReview.CriticalCorrectionPrompt,input))==JsonSerializer.Serialize(StoryProtocol.Schema(SignificanceProtocol.Edit,input)),"Escalation changed output contract");
            return Task.CompletedTask;
        });
        await test("local_device_limits_shared_workers_and_assembles_in_source_order", async () =>
        {
            foreach (int slots in new[] { 2, 5 })
            {
                int active = 0, peak = 0;
                var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                object gate = new();
                var done = new List<int>();
                var inputs = Enumerable.Range(0, slots + 3).ToArray();
                var results = await ParallelWork.Map(inputs, inputs.Length, async index =>
                {
                    using var lease = await LocalDevice.Enter("test-book", slots, default);
                    lock (gate) { peak = Math.Max(peak, ++active); if (active == slots) full.TrySetResult(); }
                    await full.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    if (index == 0) await last.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    lock (gate) { done.Add(index); active--; }
                    if (index != 0) last.TrySetResult();
                    return index;
                }, default);
                assert(peak == slots && done[0] != 0 && inputs.SequenceEqual(results), "Wrong concurrency or source order");
            }
        });
        await test("local_stream_reports_provider_context_error",async()=>{
            using var http=new HttpClient();using var model=new KinshipModel(http,"LM Studio","fixture","");
            using var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("data: {\"error\":{\"message\":\"Context size has been exceeded.\"}}\n\ndata: [DONE]\n\n")};
            string trace=Path.Combine(root,"context-error","trace");Directory.CreateDirectory(Path.GetDirectoryName(trace)!);
            try{await model.ReadLocalStream(response,trace,CancellationToken.None);throw new Exception("Provider error ignored");}
            catch(GenerationInterruptedException e){assert(e.Reason=="context_exceeded"&&e.Message.Contains("Context size"),"Provider error disguised as connection closure");}
            using var saved=JsonDocument.Parse(File.ReadAllText(trace+".completion.json"));assert(saved.RootElement.GetProperty("FinishReason").GetString()=="context_exceeded","Wrong persistent failure reason");
        });
        await test("stage_lm_loads_three_slots_once_and_waits_before_switch",async()=>{
            using var handler=new LocalHandler();using var http=new HttpClient(handler);
            using var first=new KinshipModel(http,"LM Studio","stage-local-a","",3);using var second=new KinshipModel(http,"LM Studio","stage-local-b","",1);
            var lease=await LocalDevice.Enter(first.DeviceKey,first.Parallelism,default);
            try{
                await Task.WhenAll(Enumerable.Range(0,3).Select(_=>first.GetBudgetAsync(default)));
                assert(handler.Loads==1&&handler.Parallel==3,"Duplicate load or parallel=1");
                using var stop=new CancellationTokenSource(100);
                try{using var blocked=await LocalDevice.Enter(second.DeviceKey,second.Parallelism,stop.Token);throw new Exception("Switched while local request active");}catch(OperationCanceledException){}
                assert(handler.Unloads==0,"Unloaded active model");
            }finally{lease.Dispose();}
            await first.ReleaseOwnedAsync();
            using var next=await LocalDevice.Enter(second.DeviceKey,second.Parallelism,default);
            assert(handler.Unloads==1,"Idle owned model was not released");
        });
        await test("local_release_only_owned_idle_model",async()=>{
            using var handler=new LocalHandler();using var http=new HttpClient(handler);using var model=new KinshipModel(http,"LM Studio","stage-local-a","",3);
            var lease=await LocalDevice.Enter(model.DeviceKey,model.Parallelism,default);await model.GetBudgetAsync(default);
            await model.ReleaseOwnedAsync();assert(handler.Unloads==0,"Released model during active use");
            lease.Dispose();using var foreign=new KinshipModel(http,"LM Studio","unrelated","");await foreign.ReleaseOwnedAsync();assert(handler.Unloads==0,"Released a model owned by someone else");
            await model.ReleaseOwnedAsync();assert(handler.Unloads==1,"Idle operation retained GPU memory");
            await model.ReleaseOwnedAsync();assert(handler.Unloads==1,"Cleanup repeated after successful release");
        });
        await test("stage_settings_tab_edit_reset_and_operation_factory",()=>{
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{
                try{
                    using var catalogs=new CatalogHandler();using var catalogClient=new HttpClient(catalogs);using var form=new BookSettingsForm(false,catalogClient);
                    T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                    var tabs=Field<TabControl>("mainTabs");var grid=Field<DataGridView>("stageModelGrid");
                    assert(tabs.TabPages.Contains(Field<TabPage>("stageModelsPage"))&&grid.Rows.Cast<DataGridViewRow>().Count(r=>r.Tag is int)==4,"Stage settings not initialized");
                    foreach(var groupRow in grid.Rows.Cast<DataGridViewRow>().Where(r=>r.Tag is int)){
                        var options=(IEnumerable<StageModelPreset>)((DataGridViewComboBoxCell)groupRow.Cells[1]).DataSource!;
                        assert(options.All(p=>p.Key=="mixed"||p.Choice.Provider!="Ollama"&&StageModels.EligibleForDifficulty(p.Choice,(int)groupRow.Tag!)),"Ineligible model offered in GUI");
                    }
                    tabs.SelectedTab=Field<TabPage>("stageModelsPage");form.Show();Application.DoEvents();
                    Field<Button>("restoreStageDefaults").PerformClick();assert(form.StageProfile.IsDefault,"Reset did not enable defaults");
                    int row=grid.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag is int d&&d==6).Index;grid.Rows[row].Cells[1].Value="local26";
                    assert(StageModels.AtDifficulty(6).All(s=>form.StageProfile.For(s.Id).Model=="@gemma4:26b"&&!form.StageProfile.IsDefault),"Group choice did not change every stage");
                    assert(form.StageProfile.For("writing").Parallelism==1,"26B did not switch to one stream");
                    assert(form.StageProfile.For("writing").ContextTokens==16384&&form.StageProfile.For("writing").OutputTokens==4096,"GUI choice reset small-context budget");
                    Application.DoEvents();
                    assert(grid.Rows[row].Cells[2].ReadOnly && Convert.ToInt32(grid.Rows[row].Cells[2].Value)==LocalModelSettings.StreamsFor("@gemma4:26b"),"Stage editor overrides the local model settings");
                    using var client=new HttpClient(new NoNetwork());
                    var operation=typeof(BookSettingsForm).GetMethod("CreateOperationModel",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,[client])!;
                    using((IDisposable)operation)assert(operation.GetType().GetProperty("Model",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(operation) is StageModelRouter,"UI still uses single-model pipeline");
                    Field<Button>("restoreStageDefaults").PerformClick();assert(form.StageProfile.IsDefault,"Default restoration lost choices");
                    Field<TextBox>("apiKey").Text="synthetic-test";
                    var refresh=form.RefreshStageCatalogs();var timer=System.Diagnostics.Stopwatch.StartNew();while(!refresh.IsCompleted&&timer.Elapsed<TimeSpan.FromSeconds(5)){Application.DoEvents();Thread.Sleep(1);}refresh.GetAwaiter().GetResult();
                    assert(catalogs.Urls.Count==2&&catalogs.Urls.All(u=>!u.Contains("ollama"))&&form.EmbeddingModel=="embedding-fixture","Default catalogue refresh used Ollama or lost embedding selector");
                    Field<TextBox>("apiKey").Clear();
                    form.ClientSize=new(1500,900);Application.DoEvents();using var image=new Bitmap(form.Width,form.Height);form.DrawToBitmap(image,new(Point.Empty,form.Size));image.Save(Path.Combine(root,"stage-settings-preview.png"));
                    var work=Field<TabPage>("workPage");
                    foreach(string name in new[]{"provider","llmModel","embeddingModel","apiKey","chunkSize","leftWindow","rightWindow","cosineThreshold","releaseMemory"})assert(!work.Contains(Field<Control>(name)),"Setting still on book workspace: "+name);
                    var method=Field<ComboBox>("retellingMethod");
                    assert(work.Contains(method)&&!Field<TabPage>("parametersPage").Contains(method),"Retelling method is not in the fiction workspace");
                    assert(Field<DataGridView>("pipelineOrderGrid").Rows.Cast<DataGridViewRow>().Select(r=>(string)r.Tag!).Order().SequenceEqual(StageModels.All.Select(s=>s.Id).Order()),"Reference omits stages");
                    assert(work.Contains(Field<ComboBox>("retellingMode"))&&work.Contains(Field<Button>("createRetelling")),"Processing actions were removed with settings");
                    Field<TabControl>("settingsTabs").SelectedTab=Field<TabPage>("parametersPage");Application.DoEvents();form.DrawToBitmap(image,new(Point.Empty,form.Size));image.Save(Path.Combine(root,"stage-parameters-preview.png"));
                    Field<TabControl>("settingsTabs").SelectedTab=Field<TabPage>("pipelineReferencePage");Application.DoEvents();form.DrawToBitmap(image,new(Point.Empty,form.Size));image.Save(Path.Combine(root,"stage-order-preview.png"));
                    tabs.SelectedTab=work;Application.DoEvents();form.DrawToBitmap(image,new(Point.Empty,form.Size));image.Save(Path.Combine(root,"book-workspace-preview.png"));
                    assert(method.CanSelect,"Retelling method is hidden or disabled");
                    done.SetResult();
                }catch(Exception e){done.SetException(e);}
            });thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
        });
    }
    static StageModelProfile Profile(){var p=StageModels.Defaults();foreach(var stage in StageModels.All)p.Stages[stage.Id]=new("LM Studio",stage.Id=="writing"?"writer":stage.Id=="json-repair"?"repair":stage.Id,2);return p;}
    sealed class Fake(string model):IKinshipModel
    {
        public int Calls,Peak;int active;readonly object gate=new();public string? Response;public Action? OnCall;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(100);
        public async Task<string> ExtractAsync(string s,string i,CancellationToken t){lock(gate){Calls++;active++;Peak=Math.Max(Peak,active);OnCall?.Invoke();}try{await Task.Delay(35,t);return Response??JsonSerializer.Serialize(new{model});}finally{lock(gate)active--;}}
    }
    sealed class NoNetwork:HttpMessageHandler {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>throw new Exception("Unexpected network: "+r.RequestUri);}
    sealed class CatalogHandler:HttpMessageHandler {
        public List<string> Urls=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){
            string url=request.RequestUri!.ToString();Urls.Add(url);object body;
            if(url.Contains("1234"))body=new{models=new[]{new{key="embedding-fixture",type="embedding",display_name="Embedding fixture"}}};
            else if(url.Contains("api.openai.com"))body=new{data=new[]{new{id=StageModels.Luna},new{id=StageModels.Terra}}};
            else throw new Exception("Unexpected catalogue: "+url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(body))});
        }
    }
    sealed class RenamedLocalCatalog(string modelId) : HttpMessageHandler
    {
        public int CatalogRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != "/api/v1/models")
                throw new InvalidOperationException("A loaded model only needs catalog requests in this test");
            CatalogRequests++;
            var body = new { models = new[] { new
            {
                key = modelId, display_name = "Gemma 4 12B", type = "llm", max_context_length = 32768,
                loaded_instances = new[] { new { id = modelId, config = new { context_length = LocalModelSettings.For(modelId).ContextTokens, parallel = LocalModelSettings.For(modelId).Streams } } }
            } } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
    sealed class LocalHandler:HttpMessageHandler
    {
        public int Loads,Unloads,Parallel,Context;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){
            object body;
            if(r.Method==HttpMethod.Get)body=new{models=new[]{new{key="stage-local-a",max_context_length=32768,loaded_instances=Array.Empty<object>()}}};
            else if(r.RequestUri!.AbsolutePath.EndsWith("/unload")){Unloads++;body=new{};}
            else{Loads++;using var json=JsonDocument.Parse(await r.Content!.ReadAsStringAsync(t));Parallel=json.RootElement.GetProperty("parallel").GetInt32();Context=json.RootElement.GetProperty("context_length").GetInt32();body=new{instance_id="fixture-instance",load_config=new{context_length=Context,parallel=Parallel}};}
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(body))};
        }
    }
}
