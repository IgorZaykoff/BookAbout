// Проверяет назначения моделей и лимиты платных запросов по маршрутам. Отдельная проба проверяет
// локальный экземпляр модели.

using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BookForm;

internal static class WorkModelProfileChecks
{
    internal static async Task LocalProbe(string root)
    {
        using var http=NonfictionLocalModel.CreateClient();
        async Task<string> Resolve(string selector,CancellationToken token)
        {
            var catalog=await new ModelCatalog(http).LmStudio(token);
            return StageModels.Resolve(selector,catalog.Language);
        }
        using var run=new WorkModelRun(BookWorkRoute.FragmentDigest,new(WorkModelProfile.Economy,100),http,"",Resolve);
        await using var model=run.OpenTheses(4096);
        string answer=await model.Ask("fast-fragment-cards",
            "Верни один тезис о чёрном коте. source 1, claim и concept, остальные поля пусты.",
            "[{\"source\":1,\"text\":\"Чёрный кот спал на крыльце.\"}]",4096,root,default);
        using var doc=JsonDocument.Parse(answer);
        Assert(doc.RootElement.GetProperty("cards").GetArrayLength()>0 && run.Paid==0,"Проба LM Studio не вернула тезис.");
        Console.WriteLine("Профиль «Экономный» получил ответ Gemma 12B от LM Studio.");
    }

    internal static async Task Run(string root)
    {
        const BookWorkRoute graph = BookWorkRoute.FullGraph;
        var legacy = JsonSerializer.Deserialize<WorkModelSelection>("""{"Profile":2,"PaidLimit":1200,"LocalGigaChatGraph":true}""")!;
        Assert(legacy.Model(graph, "graph-local-0001") == WorkModelSelection.Large && legacy.RequestLimit(graph) == 1200,
            "Старый флаг эксперимента должен игнорироваться, а лимит сохраняться.");
        var economy = WorkModelSelection.Default(graph);
        var edited = economy.WithModel(graph, "graph", WorkModelSelection.Luna);
        Assert(edited.Model(graph, "graph-links-0002") == WorkModelSelection.Luna &&
            edited.Model(graph, "structure-0002") == WorkModelSelection.Small && edited.RequestLimit(graph) == economy.PaidLimit &&
            edited.Identity(graph) != economy.Identity(graph) &&
            edited.WithModel(graph, "graph", WorkModelSelection.Small).Identity(graph) == economy.Identity(graph),
            "Модель графа, бюджет или разделение сохранённых результатов настроены неверно.");
        Assert((edited with { Profile = WorkModelProfile.Balanced }).Model(graph, "graph-local-0001") == WorkModelSelection.Large,
            "Смена исходной модели затронула другой профиль.");
        var saved = JsonSerializer.Deserialize<WorkModelSelection>(JsonSerializer.Serialize(edited))!;
        Assert(saved.Model(graph, "graph-local-0001") == WorkModelSelection.Luna &&
            saved.Identity(graph) == edited.Identity(graph), "Настройка модели изменилась после чтения.");

        string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",root);
        var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() =>
        {
            using var wire=new LunaWire();
            using var http=new HttpClient(wire);
            using var form=new BookSettingsForm(true,http) { ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new(-20000,-20000) };
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,flags)!.GetValue(form)!;
            form.Shown+=async (_,_) =>
            {
                try
                {
                    Field<TextBox>("apiKey").Text="fixture";
                    var method=Field<ComboBox>("thesisMethod");
                    var speed=Field<CheckBox>("thesisRoute");
                    var thesis=Field<ComboBox>("thesisProfile");
                    var thesisLimit=Field<NumericUpDown>("thesisPaidLimit");
                    var fiction=Field<ComboBox>("fictionProfile");
                    var fictionLimit=Field<NumericUpDown>("fictionPaidLimit");
                    var fictionMethod=Field<ComboBox>("retellingMethod");
                    bool hasTab(string name)=>Field<TabControl>("mainTabs").TabPages.Cast<TabPage>().Any(page=>page.Text==name);
                    Assert(hasTab("Художественный пересказ") && hasTab("Научно-популярная книга"),"Рабочие вкладки.");
                    Assert(!thesis.Enabled && !speed.Enabled,"До выбора способа настройки активны.");
                    var samples=new (BookWorkRoute Route,string Operation)[]
                    {
                        (BookWorkRoute.CompactPlan,"scene-write"),(BookWorkRoute.Significance,"scene-review"),
                        (BookWorkRoute.FullGraph,"theses-write-0001"),(BookWorkRoute.FastGraph,"fast-graph-write"),
                        (BookWorkRoute.FullFragments,"thesis-fragment-review"),(BookWorkRoute.FragmentDigest,"fast-fragment-cards")
                    };
                    for(int i=0;i<samples.Length;i++)
                    {
                        var (route,operation)=samples[i];
                        ComboBox profile;
                        NumericUpDown limit;
                        if(i<2)
                        {
                            fictionMethod.SelectedIndex=i;
                            profile=fiction;
                            limit=fictionLimit;
                        }
                        else
                        {
                            bool fast=i%2==1;
                            method.SelectedIndex=i<4?1:0;
                            if(!fast)Assert(!thesis.Enabled && speed.CheckState==CheckState.Indeterminate,
                                "До выбора скорости профиль активен.");
                            speed.CheckState=fast?CheckState.Checked:CheckState.Unchecked;
                            profile=thesis;
                            limit=thesisLimit;
                        }
                        Assert(profile.Enabled && profile.Items.Count==3,"Профиль не доступен после выбора.");
                        profile.SelectedIndex=1;
                        Assert(!limit.Enabled,"В локальном профиле доступен бюджет Luna.");
                        profile.SelectedIndex=2;
                        limit.Value=1+(i%2);
                        Assert(limit.Enabled,"В профиле «Качество» недоступен лимит.");
                        var configured=ResultStore.Read<Dictionary<BookWorkRoute,WorkModelSelection>>(Path.Combine(root,"work-model-profiles.json"))[route];
                        Assert(configured.Profile==WorkModelProfile.Quality && configured.RequestLimit(route)==limit.Value,"Лимит выбранного маршрута не сохранён.");
                        var runtime=(WorkModelRun)typeof(BookSettingsForm).GetMethod("OpenWorkModels",flags)!.Invoke(form,[route])!;
                        using(runtime)
                        {
                            string folder=Path.Combine(root,route.ToString(),"test");
                            Directory.CreateDirectory(folder);
                            string prompt="Верни JSON. "+route;
                            int before=wire.Models.Count;
                            async Task Send(string input)
                            {
                                if(i<2)
                                    await runtime.AskScene(operation,prompt,input,new {type="array",items=new{type="string"}},
                                        folder,(_,_,_,_)=>throw new InvalidOperationException("Запущен LM Studio вместо Luna."),default);
                                else
                                {
                                    await using var model=runtime.OpenTheses(4096);
                                    await model.Ask(operation,prompt,input,1024,folder,default);
                                }
                            }
                            for(int request=0;request<configured.RequestLimit(route);request++)await Send(request.ToString());
                            await Send("0");
                            Assert(runtime.Paid==configured.RequestLimit(route),"Чтение кэша записало платный запрос.");
                            int after=wire.Models.Count;
                            try
                            {
                                await runtime.Cloud(operation,prompt,"сверх лимита",1024,folder,null,default);
                                throw new Exception("Следующий платный запрос разрешён.");
                            }
                            catch(InvalidOperationException e) when(e.Message.Contains("Достигнут лимит")) { }
                            Assert(after-before==configured.RequestLimit(route) && wire.Models.Count==after,"Число HTTP-запросов превысило лимит.");
                        }
                        foreach(var expected in new[]{(WorkModelProfile.Economy,WorkModelSelection.Small),(WorkModelProfile.Balanced,WorkModelSelection.Large)})
                        {
                            string? modelId=null;
                            using var localRun=new WorkModelRun(route,new(expected.Item1,99),http,"fixture",(id,_) =>
                            {
                                modelId=id;
                                throw new InvalidDataException("Контроль назначения локальной модели.");
                            });
                            await using var model=localRun.OpenTheses(4096);
                            try { await model.Ask(operation,"Задание","{}",1024,root,default); }
                            catch(InvalidDataException e) when(e.Message.StartsWith("Контроль назначения")) { }
                            Assert(modelId==expected.Item2 && localRun.Paid==0,"Локальный профиль передал другой ID.");
                        }
                        var stage = WorkModelSelection.Stages(route).Single(item =>
                            item.Key == (route == BookWorkRoute.FullFragments ? "review" :
                                route == BookWorkRoute.FragmentDigest ? "cards" :
                                route == BookWorkRoute.Significance ? "review" : "writing"));
                        const string customLocal = "test-local-model";
                        var custom = configured.WithModel(route, stage.Key, customLocal);
                        string? resolved = null;
                        using var customRuntime = new WorkModelRun(route, custom, http, "fixture", (id, _) =>
                        {
                            resolved = id;
                            throw new InvalidDataException("Локальная проверка");
                        });
                        if (i < 2)
                            await customRuntime.AskScene(operation, "Задание", "{}", new { }, root,
                                (_, _, _, _) => Task.FromResult<string?>("[]"), default);
                        else
                        {
                            await using var model = customRuntime.OpenTheses(1024);
                            try { await model.Ask(operation, "Задание", "{}", 1024, root, default); }
                            catch (InvalidDataException error) when (error.Message == "Локальная проверка") { }
                            Assert(resolved == customLocal, "ID из списка не передан локальному исполнителю.");
                        }
                        Assert(custom.Model(route, operation) == customLocal && customRuntime.Paid == 0,
                            "Переопределённый этап выбрал Luna вместо локальной модели.");
                    }
                    Assert(wire.Models.All(model=>model==StageModels.Luna),"Обнаружена другая облачная модель.");
                    Console.WriteLine($"Шесть маршрутов, три профиля, флажок, локальные назначения, {wire.Models.Count} тестовых HTTP-запросов Luna и лимиты проверены.");
                    completed.TrySetResult();
                }
                catch(Exception e){ completed.TrySetException(e); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(60)); }
        finally { Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous); }
    }

    private static void Assert(bool condition,string message)
    {
        if(!condition)throw new InvalidDataException(message);
    }

    private sealed class LunaWire : HttpMessageHandler
    {
        internal readonly List<string> Models=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(request.RequestUri?.Host!="api.openai.com" || request.Content==null)
                return new(HttpStatusCode.NotFound) { Content=new StringContent("{}") };
            using var body=JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            Models.Add(body.RootElement.GetProperty("model").GetString()!);
            static string Packet(object value)=>"data: "+JsonSerializer.Serialize(value)+"\n\n";
            string sse=Packet(new{choices=new[]{new{index=0,delta=new{content="{\"rows\":[]}"},finish_reason="stop"}}})+
                Packet(new{choices=Array.Empty<object>(),usage=new{prompt_tokens=31,completion_tokens=17}})+"data: [DONE]\n\n";
            return new(HttpStatusCode.OK) { Content=new StringContent(sse,Encoding.UTF8,"text/event-stream") };
        }
    }
}
