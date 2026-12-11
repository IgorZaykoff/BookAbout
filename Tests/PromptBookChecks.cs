// Проверяет подстановку отредактированного промпта и возврат к исходному. Автономные сценарии отделены
// от прогонов на реальных книгах и моделях.

using System.Diagnostics;
using System.Text.Json;
using BookForm;
using BookForm.Providers;

internal static class PromptBookChecks
{
    internal static async Task Live(string root, string modelId, string route, string[] files)
    {
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", root);
        using var http = NonfictionLocalModel.CreateClient();
        foreach (string path in files)
        {
            var full = ResultStore.Read<BookDocument>(path);
            var body = BookStructure.For(full).Paragraphs.Where(p => !p.Heading).ToArray();
            if (body.Length == 0) throw new InvalidDataException("Пустой текст книги " + full.Title);
            int start = (body.FirstOrDefault(p => p.Start >= full.Text.Length / 3) ?? body[0]).Start;
            int end = (body.FirstOrDefault(p => p.End >= start + 5200) ?? body[^1]).End;
            var book = new BookDocument("sample.txt", full.Title, full.Author, full.Text[start..end], "");
            string data = Path.Combine(root, ResultStore.BookId(book));
            Directory.CreateDirectory(data);
            AppLog.Folder = Path.Combine(data, "logs");
            var watch = Stopwatch.StartNew();
            int calls = 0;
            if (route is "fiction" or "fiction75")
            {
                string? actorExperiment=Environment.GetEnvironmentVariable("BOOKABOUT_BENCH_ACTOR");
                await using var local = new NonfictionLocalModel(actorExperiment??modelId);
                var generate=SceneRetelling.Local(local, () => Interlocked.Increment(ref calls));
                Task<string?> Ask(string prompt,string input,object schema,CancellationToken token)
                {
                    if(actorExperiment!=null && SceneRetelling.Operation(schema)!="scene-actors")
                        throw new InvalidDataException("Для сравнения проверяющих нужен уже написанный и проверенный по сюжету черновик.");
                    return generate(prompt,input,schema,token);
                }
                var result = await SceneRetelling.Run(data,book,route=="fiction75"?"75":"50",false,modelId,1,
                    Ask,null,default,compact:true,auditActors:true,
                    embedding:Environment.GetEnvironmentVariable("BOOKABOUT_BENCH_EMBEDDING"));
                var checks = result.Integrity!.Checks;
                var actors = checks.Single(c => c.Kind == "actor-attribution");
                var plot = checks.Single(c => c.Kind == "model-sample");
                var paragraphs = result.Parts.SelectMany(p => p.Paragraphs).ToArray();
                if (!actors.Summary.Contains(actorExperiment??modelId) || !plot.Summary.Contains(modelId) ||
                    paragraphs.Any(p => RetellingPlanning.Evidence(result,p.Sources).Length == 0))
                    throw new InvalidDataException("Проверка источников, отчёта или готовности не пройдена: " + full.Title);
                SaveTexts(result.Text);
                Report(new { full.Title, route, start,end, Model=modelId, Output=result.Actual, Target=result.Target,
                    Ready=ResultReadiness.Ready(result), Findings=result.Integrity.Issues.Select(i=>i.Message).ToArray(),
                    Paragraphs=paragraphs.Length, ActorScenes=actors.Paragraphs.Length, ActorSummary=actors.Summary,PlotScenes=plot.Paragraphs.Length, Calls=calls, Seconds=watch.Elapsed.TotalSeconds });
                if (!ResultReadiness.Ready(result)) throw new InvalidDataException(full.Title + " — " +
                    string.Join(" ",result.Integrity.Issues.Select(issue=>issue.Message)));
            }
            else if (route == "theses")
            {
                ResultStore.SaveBook(data,book);
                var options = new GraphThesisWorkflow.Options(data,book,book.Text,100,2000,
                    Environment.GetEnvironmentVariable("BOOKABOUT_BENCH_EMBEDDING")??"",modelId,false,100);
                var flow = FastGraphTheses.ForFragments(options,(s,_)=>Task.FromResult(s),
                    (id,n)=>new ThesisModelClient(http,"",id,StageModels.Defaults(),n,null));
                var package = await flow.Fragments(new NonfictionWork.Progress<GraphThesisWorkflow.Update>(_=>{}),default);
                await Fb2ReaderChecks.CheckRoundTrip(package);
                var links = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath).Links;
                var fb2 = System.Xml.Linq.XDocument.Load(package.RetellingPath);
                var ns = fb2.Root!.Name.Namespace;
                SaveTexts(string.Join("\n\n",fb2.Root.Elements(ns+"body").First().Descendants(ns+"p").Select(p=>p.Value)));
                int localCalls = Directory.GetFiles(data,"*.request.json",SearchOption.AllDirectories)
                    .Count(file => { using var doc = JsonDocument.Parse(ResultStore.ReadText(file)); return doc.RootElement.TryGetProperty("messages",out _); });
                Report(new {full.Title,route,start,end,Model=modelId,Links=links.Length,Calls=localCalls,Seconds=watch.Elapsed.TotalSeconds});
            }
            else throw new ArgumentException("Укажите fiction или theses.");
            void SaveTexts(string summary)
            {
                ResultStore.Text(Path.Combine(data,"quality-original.txt"),book.Text);
                ResultStore.Text(Path.Combine(data,"quality-edition.txt"),summary);
            }
            void Report(object value)
            {
                ResultStore.Write(Path.Combine(data,"quality-sample.json"),value);
                Console.WriteLine(JsonSerializer.Serialize(value,new JsonSerializerOptions {Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
            }
        }
    }

    internal static async Task Offline(string root)
    {
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",root);
        var all = PromptCatalog.Entries;
        if (all.Select(p=>p.Id).Distinct().Count()!=all.Count || all.Any(p=>p.Stage.Length==0 || p.Paths.Length==0 || p.Original.Length==0))
            throw new InvalidDataException("Неполный каталог промптов.");
        var overview = all.Single(p=>p.Id=="QuickAbout.Prompt");
        var plotting = all.Single(p=>p.Id=="PromptSupplement.PlotReview");
        var read = all.Single(p=>p.Id=="PromptSupplement.MeasureDraft");
        string original = overview.Original;
        PromptCatalog.SaveChanges(new Dictionary<BookPrompt,string>{{overview,"Пользовательский обзор"},{plotting,"Проверка сюжета для теста"}});
        if(PromptCatalog.Render(original+"\nКонец")!="Пользовательский обзор\nКонец" ||
            PromptCatalog.Revision(PromptRoute.Overview)=="" || PromptCatalog.Revision(PromptRoute.Graph)!="" ||
            PromptCatalog.Value(plotting.Id,plotting.Original)!="Проверка сюжета для теста")
            throw new InvalidDataException("Правки не подключены к маршруту.");
        try
        {
            PromptCatalog.SaveChanges(new Dictionary<BookPrompt,string>{{overview,"Другое"},{read,"Без подстановок"}});
            throw new Exception("Потерян параметр шаблона.");
        }
        catch(InvalidDataException) { }
        if(PromptCatalog.Current(overview)!="Пользовательский обзор") throw new InvalidDataException("Сохранена часть отвергнутой редакции.");
        using (var http = new HttpClient(new InspectWire(original)))
        using (var client = new CloudModelClient(http) { OpenAiKey = "fixture" })
        {
            var reply = await client.Complete(CloudModelClient.OpenAiModel(StageModels.Luna),original,original,400,"overview",
                Path.Combine(root,"wire"),null,default,false,null,false);
            if (reply.ReportedModel != "luna-test-snapshot") throw new InvalidDataException("Потерян ID из потока ответа.");
        }
        PromptCatalog.SaveChanges(new Dictionary<BookPrompt,string>{{overview,original},{plotting,plotting.Original}});
        if (PromptCatalog.Render(original)!=original || PromptCatalog.Revision(PromptRoute.Plan)!="")
            throw new InvalidDataException("Исходная версия не восстановлена.");
        await CheckEditor(overview);
        foreach (var story in new[]{("Письмо","Нина вернула письмо Вере."),("Переправа","Капитан передал руль Анне.")})
        {
            var book=new BookDocument("sample.txt",story.Item1,"", string.Join("\n\n",Enumerable.Range(1,100).Select(i=>
                $"{story.Item2} Это произошло в начале встречи. К её завершению свидетели уже вспоминали случай {i}.")),"");
            string revised = story.Item2 + " Свидетели запомнили её решение.";
            var stages=new[]{new LibraryStage("scene-review","Сюжет","LM Studio","assigned"),new LibraryStage("scene-actors","Роли","LM Studio","assigned")};
            Task<string?> Ask(string prompt,string input,object schema,CancellationToken token)
            {
                using var doc=JsonDocument.Parse(input);
                var rows=doc.RootElement.EnumerateArray().ToArray();
                ModelAttribution.Confirm(SceneRetelling.Operation(schema)=="scene-review" ? "plot-test" : "actor-test");
                object reply=SceneRetelling.Operation(schema) switch
                {
                    "scene-review" => new[]{new {id=rows[0].GetProperty("id").GetInt32(),problem="Исполнитель",correction=revised}},
                    "scene-actors" => rows.Select(r=>new {id=r.GetProperty("id").GetInt32(),edits=Array.Empty<object>()}),
                    "scene-map-write" => rows.Select(r=>new {id=r.GetProperty("id").GetInt32(),text=r.GetProperty("original").GetString(),@event=story.Item2,actors=new[]{"Свидетель"},thread="",consequence="",weight=2,causeId=0,aliases=Array.Empty<string>()}),
                    _ => throw new InvalidOperationException(prompt)
                };
                return Task.FromResult<string?>(JsonSerializer.Serialize(reply));
            }
            var result=await SceneRetelling.Run(root,book,"50",false,"writer",1,Ask,null,default,true,"",stages,true);
            if(!result.Parts[0].Paragraphs[0].Text.Equals(revised) || result.ReviewShortening <= 0 || !ResultReadiness.Ready(result) ||
                !result.Integrity!.Checks.Single(c=>c.Kind=="model-sample").Summary.Contains("plot-test") ||
                !result.Integrity.Checks.Single(c=>c.Kind=="actor-attribution").Summary.Contains("actor-test"))
                throw new InvalidDataException("Потеряна смысловая правка или перепутана модель: "+story.Item1);
            if (story.Item1 == "Переправа")
            {
                var actors = all.Single(p => p.Id == "SceneRetelling.ActorAuditPrompt");
                PromptCatalog.SaveChanges(new Dictionary<BookPrompt,string> { [actors] = "Тест новой сверки реплик" });
                int actorRequests = 0;
                Task<string?> OnlyActors(string prompt,string input,object schema,CancellationToken token)
                {
                    if (SceneRetelling.Operation(schema) != "scene-actors" || !PromptCatalog.Render(prompt).Contains("Тест новой сверки реплик"))
                        throw new InvalidDataException("Изменение промпта сверки повторило другой этап.");
                    actorRequests++;
                    return Ask(prompt,input,schema,token);
                }
                await SceneRetelling.Run(root,book,"50",false,"writer",1,OnlyActors,null,default,true,"",stages,true);
                PromptCatalog.SaveChanges(new Dictionary<BookPrompt,string> { [actors] = actors.Original });
                var reopened = await SceneRetelling.Run(root,book,"50",false,"writer",1,
                    (_,_,_,_)=>throw new InvalidDataException("Сброс промпта повторил готовый запрос."),null,default,true,"",stages,true);
                if (actorRequests == 0 || reopened.Text != result.Text) throw new InvalidDataException("Не восстановлена исходная редакция.");
            }
            else
            {
                string bookFolder = Path.Combine(root,"books",ResultStore.BookId(book));
                string edition = Path.Combine(SceneRetelling.Folder(bookFolder,false,"writer",true),"50");
                ResultStore.Write(Path.Combine(edition,"review.json"),new[] {new SceneRetelling.Finding(1,"Исполнитель",revised)});
                File.Delete(Path.Combine(edition,"plot-assessment.json"));
                var legacy = result with { PlotCorrectionsApplied = false };
                ResultStore.Write(Path.Combine(edition,"result.json"),legacy);
                if (SceneRunSelection.CanReuse(legacy,true,edition)) throw new InvalidDataException("Пропущена старая короткая правка.");
                var migrated = await SceneRetelling.Run(root,book,"50",false,"writer",1,
                    (_,_,_,_)=>throw new InvalidDataException("Сохранённая правка повторно запрошена."),null,default,true,"",stages,true);
                if (!migrated.PlotCorrectionsApplied || migrated.Text!=result.Text ||
                    !migrated.Integrity!.Checks.Single(c=>c.Kind=="model-sample").Summary.Contains("модель не записана"))
                    throw new InvalidDataException("Восстановление прежней проверки.");
            }
        }
        Console.WriteLine($"Проверено записей каталога: {all.Count}. Две книги: короткая правка, модели и сохранение исходных вариантов.");
    }

    private sealed class InspectWire(string source) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var payload = doc.RootElement;
            var messages = payload.GetProperty("messages");
            if (messages[0].GetProperty("content").GetString() != "Пользовательский обзор" ||
                messages[1].GetProperty("content").GetString() != source || payload.GetProperty("reasoning_effort").GetString()!="none")
                throw new InvalidDataException("Подмена инструкции изменила источник или режим Luna.");
            return new(System.Net.HttpStatusCode.OK) {Content=new StringContent(
                "data: {\"model\":\"luna-test-snapshot\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"{}\"},\"finish_reason\":\"stop\"}]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}\n\ndata: [DONE]\n\n",
                System.Text.Encoding.UTF8,"text/event-stream")};
        }
    }

    // Открывает редактор и проверяет доступ к вариантам промпта. После возврата к умолчанию снова должен
    // применяться встроенный текст.
    private static Task CheckEditor(BookPrompt overview)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var editor = new PromptEditor {ShowInTaskbar=false, ShowActivated=false, Left=-16000, Top=-16000,
                    WindowStartupLocation=System.Windows.WindowStartupLocation.Manual};
                editor.Show();
                editor.Search.Text = overview.Id;
                editor.EntriesList.SelectedItem = overview;
                editor.Editor.Text = "Редакция из окна";
                editor.Save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                if(PromptCatalog.Render(overview.Original)!="Редакция из окна") throw new InvalidDataException("Сохранение из окна.");
                editor.Close();
                var reopened = new PromptEditor();
                reopened.Search.Text = overview.Id;
                reopened.EntriesList.SelectedItem = overview;
                if(reopened.Editor.Text!="Редакция из окна" || reopened.Original.Text.ReplaceLineEndings() != overview.Original.ReplaceLineEndings() ||
                    !reopened.Paths.Text.Contains("О чём книга")) throw new InvalidDataException("Исходный текст или маршрут в редакторе.");
                reopened.Reset.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                reopened.Save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                reopened.Close();
                if(PromptCatalog.Render(overview.Original)!=overview.Original) throw new InvalidDataException("Возврат исходной версии из окна.");
                completed.SetResult();
            }
            catch(Exception e) { completed.TrySetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }
}
