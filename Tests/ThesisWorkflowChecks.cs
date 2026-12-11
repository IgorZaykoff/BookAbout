// Проверяет оба семейства тезисных маршрутов, включая повторяющиеся фрагменты модельного потока. Через
// рабочие стадии проходят также сохранённые карточки и расчёт расходов.

using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using BookForm;
using BookForm.Providers;

internal static class ThesisWorkflowChecks
{
    private sealed record Sample(string Id, string Title, string Condition, string Context, string Caveat, string Example)
    {
        internal string Text => string.Join("\n", Condition, Context, Caveat, Example);
    }

    private static readonly Sample[] Samples =
    [
        new("ice", "Вода и лёд", "При замерзании вода расширяется только при переходе в лёд.",
            "Такое изменение наблюдают при сравнении объёмов равной массы воды и льда в лабораторной ёмкости с делениями.",
            "Повреждение возможно лишь в заполненном жёстком сосуде без свободного объёма.",
            "Открытая ёмкость в том же опыте позволяет льду занять дополнительный объём, поэтому повреждение не является обязательным."),
        new("temperature", "Показания датчика", "Датчик измеряет температуру с погрешностью до 2 градусов.",
            "Указанная погрешность относится к лабораторному измерению в обычном режиме при неподвижном воздухе около измеряемого объекта.",
            "При быстром нагреве датчик не успевает показать истинную температуру.",
            "Показание прибора отстаёт до выравнивания температуры чувствительного элемента со средой, даже если дисплей обновляется часто.")
    ];

    internal static async Task Run(string root)
    {
        CheckLocalSchemas();
        int attempts = 0;
        string recovered = await GraphThesisWorkflow.WithFragmentRetry("graph-local-0024", () =>
            ++attempts == 1 ? throw new IncompleteResponseException("loop", "repetition") : Task.FromResult("ok"), _ => {}, default);
        Require(recovered == "ok" && attempts == 2, "Оборванный ответ фрагмента не восстановлен.");
        attempts = 0;
        try {
            await GraphThesisWorkflow.WithFragmentRetry("graph-local-0024", () => {
                attempts++;
                throw new IncompleteResponseException("loop", "repetition");
            }, _ => {}, default);
            throw new InvalidOperationException("Исчерпанный лимит повторов скрыт.");
        } catch (IncompleteResponseException) { Require(attempts == 3, "Неверный предел повторов."); }
        await CheckSavedEntityForms(Path.Combine(root, "entity-forms", Guid.NewGuid().ToString("N")));
        await CheckSplitEntityWindow(Path.Combine(root, "entity-split", Guid.NewGuid().ToString("N")));
        await CheckRepeatedGraphStream(Path.Combine(root, "graph-loop", Guid.NewGuid().ToString("N")));
        var budget = new ContextBudget(15040, 4000, 1024, true);
        Require(budget.ForLocalRequest(1154).AnswerReserve == 12862 &&
            budget.ForLocalRequest(13280).AnswerReserve == 736, "Бюджет ответа должен учитывать окно и вход.");
        CheckLiveStageCost(Path.Combine(root, "live-cost", Guid.NewGuid().ToString("N")));
        CheckGraphExampleGrouping();
        await CheckGraphStructureForeignMembers(Path.Combine(root, "foreign-structure"));
        CheckPlanWithUncertainty(root);
        var rejectedAudit = RetellingProtocol.Parse<ExperimentRetellingText.Audit>(
            """{"verdicts":[{"id":"item","ok":false,"reason":false}]}""");
        Require(!rejectedAudit.Covers(new HashSet<string> { "item" }), "Проверка приняла отклонение без причины.");
        Require(!ExperimentRetellingText.HasReaderStyleIssue("Организатора воспринимают как Я.") &&
            !ExperimentRetellingText.HasNarration("Осознанное «я» возникает из переживаний.", null) &&
            ExperimentRetellingText.HasReaderStyleIssue("Я считаю это важным.") &&
            !ExperimentRetellingText.HasReaderStyleIssue("Уоррен Баффет считает накопление золота атавизмом.") &&
            ExperimentRetellingText.HasNarration("Андрей Остальский считает это важным.", "Андрей Остальский") &&
            ExperimentRetellingText.HasReaderStyleIssue("Мы видим общую закономерность."),
            "Проверка стиля смешивает имя участника обсуждения со ссылкой на автора книги.");
        var results = new List<Comparison>();
        foreach (var sample in Samples)
        {
            foreach (bool graph in new[] { false, true })
            {
                var result = await Check(Path.Combine(root, sample.Id), sample, graph);
                results.Add(result);
                Console.WriteLine($"PASS {result.Sample}/{result.Route} · {result.RetellingCharacters} знаков · {result.Links} ссылок · {result.ModelRequests} ответов · повтор 0");
            }
        }
        ResultStore.Write(Path.Combine(root, "thesis-route-comparison.json"), results);
    }

    // Ответ содержит повторяющиеся сущности с изменяющимися ID. Проверяется поведение потока и сохранение
    // уникальной части результата.
    private static async Task CheckRepeatedGraphStream(string folder)
    {
        Directory.CreateDirectory(folder);
        const string first = "Добыча требует вложений", second = "Риски зависят от цены";
        string source = first + ". " + second + ".";
        ExperimentDependencyGraph.DraftNode Node(string id, string text) =>
            new(id, "вывод", text, "", "", [], text);
        var nodes = new[] { Node("n1", first), Node("n2", second), Node("n3", first),
            Node("n4", first), Node("n5", first), Node("n6", "Последний пакет не должен читаться") };
        var edge = new ExperimentDependencyGraph.DraftEdge("n3", "n2", "условие", "Следует из цены", second);
        string prefix = "{\"edges\":[" + JsonSerializer.Serialize(edge, Store.Json) + "],\"nodes\":[";
        string stream = string.Join("", (prefix + string.Join(",", nodes.Select(node => JsonSerializer.Serialize(node, Store.Json))))
            .Chunk(17).Select(chars => "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = new string(chars) } } }
            }) + "\n\n"));
        stream += "data: invalid-json-after-the-loop\n\n";
        using var http = new System.Net.Http.HttpClient();
        using var model = new KinshipModel(http, "LM Studio", "fixture-graph", "");
        var registry = new ExperimentEntities.Result(ExperimentEntities.Policy, "fixture", 100, source.Length, []);
        string trace = Path.Combine(folder, "stream");
        int asks = 0;
        async Task<string> Ask(string operation, string system, string input, CancellationToken token)
        {
            asks++;
            using var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(stream)
            };
            return await model.ReadLocalStream(response, trace, token, graphNodes: true);
        }
        var progress = new NonfictionWork.Progress<(int, int)>(_ => {});
        var graph = await ExperimentDependencyGraph.Run(source, registry, folder, Ask, progress, default);
        var replay = await ExperimentDependencyGraph.Run(source, registry, folder, Ask, progress, default);
        Require(asks == 1 && graph.Nodes.Select(node => node.Id).SequenceEqual(["0001:n1", "0001:n2"]) &&
            graph.Edges is [{ From: "0001:n1", Needs: "0001:n2" }] && replay.Nodes.Length == 2 &&
            ResultStore.ReadText(trace + ".completion.json").Contains("repetition"),
            "Повторы с новыми ID не остановлены или сохранённые узлы и связи были запрошены заново.");
    }

    // На контролируемом окне проверяет продолжение извлечения после разделения материала. При сборке части
    // должны относиться к своим исходным диапазонам.
    private static async Task CheckSplitEntityWindow(string folder)
    {
        const string left = "Нефть", right = "Газ";
        string text = left + " " + new string('а', 860) + "\n" + right + " " + new string('б', 860);
        var calls = new List<string>();
        var progress = new NonfictionWork.Progress<(int, int)>(_ => {});
        Task<string> Ask(string operation, string system, string input, CancellationToken token)
        {
            calls.Add(operation);
            if (calls.Count == 1)
                throw new GenerationInterruptedException("length", "", "Лимит ответа") { IsLocalLimit = true };
            if (calls.Count == 3) throw new IOException("Пауза после левой части");
            string entity = operation.EndsWith("-a", StringComparison.Ordinal) ? left : right;
            return Task.FromResult(JsonSerializer.Serialize(new ExperimentEntities.Reply(
                [new(entity, "объект", entity, [], 9, [entity])])));
        }
        try { await ExperimentEntities.Run(text, 100, "fixture", folder, Ask, progress, default); }
        catch (IOException error) when (error.Message == "Пауза после левой части") { }
        var result = await ExperimentEntities.Run(text, 100, "fixture", folder, Ask, progress, default);
        Require(calls.SequenceEqual(["experiment-entities-1", "experiment-entities-1-a", "experiment-entities-1-b", "experiment-entities-1-b"]) &&
            result.Entities.Select(entity => entity.Name).ToHashSet().SetEquals([left, right]) &&
            result.Entities.SelectMany(entity => entity.Mentions).All(mention => text[mention.Start..mention.End] == mention.Quote),
            "При продолжении должны читаться только недостающие части с точными ссылками на исходник.");
    }

    private static async Task CheckSavedEntityForms(string folder)
    {
        const string first = "наш мозг научился обрабатывать лишь полезные аспекты внешнего мира";
        const string second = "развитие человеческой речи";
        const string third = "образуя внутреннюю сеть — место, где происходит вся «работа ума».";
        string text = first + ". Возьмем " + second + ". " + third;
        ExperimentEntities.Candidate Card(string name, string quote) =>
            new(name, "понятие", name, [], 8, [quote]);
        ResultStore.Write(Path.Combine(folder, "fragment-0001.json"), new ExperimentEntities.Reply(
            [Card("Внешний мир", first), Card("Человеческая речь", second),
             Card("Внутренняя сеть мозга", third) with { Aliases = ["внутренняя сеть"] },
             Card("Социальная сеть", third), Card("Цитата", "Вымышленная цитата")]));
        Task<string> Repair(string operation, string system, string input, CancellationToken token) =>
            throw new InvalidOperationException("Лишний запрос для уточнения падежа.");
        for (int run = 0; run < 2; run++)
        {
            var result = await ExperimentEntities.Run(text, 100, "fixture", folder, Repair,
                new NonfictionWork.Progress<(int, int)>(_ => {}), default);
            Require(result.Entities.Length == 3 && result.Rejected.Length == 2 &&
                result.Entities.Any(e => e.Name == "Внутренняя сеть мозга" && e.Aliases.Contains("внутреннюю сеть")) &&
                result.Entities.Any(e => e.Name == "Внешний мир" && e.Aliases.Contains("внешнего мира")) &&
                result.Entities.Any(e => e.Name == "Человеческая речь" && e.Aliases.Contains("человеческой речи")) &&
                result.Entities.SelectMany(e => e.Mentions).All(m => text[m.Start..m.End] == m.Quote),
                "Словоформа или привязка к оригиналу потеряна.");
        }
    }

    private static void CheckLiveStageCost(string folder)
    {
        string ledger = ExperimentCost.LedgerPath(folder, "openai/" + StageModels.Luna);
        using (RetellingAccounting.Begin(ledger))
        using (RetellingAccounting.Route("experiment-entities", "entities", StageModels.Luna, "first"))
            RetellingAccounting.CompleteCharge(RetellingAccounting.StartCharge(StageModels.Luna), 1000, 0, 0, "default");

        var live = ExperimentCost.ReadStageTotals(folder);
        using (RetellingAccounting.Begin(ledger, live.Include))
        using (RetellingAccounting.Route("experiment-review", "review", StageModels.Luna, "second"))
        {
            RetellingAccounting.CompleteCharge(RetellingAccounting.StartCharge(StageModels.Luna), 2000, 0, 0, "default");
            string display = live.Format();
            Require(display.Contains("этап 1 $0.000100") && display.Contains("этап 6 $0.000200") &&
                display.Contains("всего $0.000300") && display == ExperimentCost.ReadStageTotals(folder).Format(),
                "Суммы под прогрессбаром должны обновляться до окончания этапа и совпадать с журналом.");
        }
    }

    // В граф включается материал с неопределённостью. План проверяется на сохранение этой оговорки при
    // переходе от карточек к изложению.
    private static void CheckPlanWithUncertainty(string root)
    {
        string graph = Path.Combine(root, "uncertain-structure", "graph.json");
        var evidence = new ExperimentEntities.Mention(0, 1, "А");
        var thesis = new ExperimentRetellingPlan.Item("thesis", "thesis", false, "Тезис", "", "", "Основа", null, [evidence], []);
        var example = thesis with { Id = "example", Role = "example", Additional = true, Uncertainty = "Возможно, это посылка." };
        var structure = new ExperimentRetellingPlan.Structure(0, 1, [new(1, "Часть", 0, 1, [new(thesis.Id, [thesis, example])])]);
        string structureFile = ExperimentRetellingPlan.StructurePath(graph);
        ResultStore.Write(structureFile, structure);
        Require(GraphThesisWorkflow.PlanAvailable(structureFile), "Сохранённая структура со спорной ролью блокирует этап 4.");
        var plan = ExperimentRetellingPlan.Select(structure, 0, graph);
        Require(plan.Sections.Single().Groups.Single().Items.Last().Uncertainty == example.Uncertainty,
            "Спорный элемент исчез из плана при нулевой доле иллюстраций.");
    }

    private static void CheckGraphExampleGrouping()
    {
        var result = new ExperimentRetellingPlan.Reply("Условия", [
            new([new("first", "thesis", false, "Первый вывод.", "")]),
            new([new("second", "thesis", false, "Второй вывод.", "")]),
            new([new("example", "example", true, "Пример.", "")])
        ]);
        var quote = new ExperimentEntities.Mention(0, 1, "А");
        var link = new ExperimentDependencyGraph.Edge("example", "first", "пример", "Связь с первым выводом.", quote);
        var repaired = ExperimentRetellingPlan.AttachSupportingGroups(result, [link]);
        Require(repaired.Groups.Length == 2 && repaired.Groups[0].Items.Last().Id == "example",
            "Пример не присоединён по однозначной связи.");
        Require(ExperimentRetellingPlan.AttachSupportingGroups(result, [link, link with { Needs = "second" }]).Groups.Length == 3,
            "Неоднозначный пример присоединён без основания.");
    }

    internal static async Task CheckGraphStructureForeignMembers(string root)
    {
        const string thesis = "Микроскоп позволяет различить мелкие детали.";
        const string premise = "Для наблюдения нужна оптика.";
        const string first = thesis + " " + premise;
        const string second = "Промышленность поставляет приборы лабораториям.";
        string text = first + "\n\n" + second;
        int split = first.Length + 2;
        var a = new ExperimentEntities.Mention(0, thesis.Length, thesis);
        var c = new ExperimentEntities.Mention(thesis.Length + 1, first.Length, premise);
        var b = new ExperimentEntities.Mention(split, text.Length, second);
        var registry = new ExperimentEntities.Result("fixture", "fixture", 100, text.Length, [])
        {
            Fragments = [new(1, 2, 0, split), new(2, 3, split, text.Length)]
        };
        var graph = new ExperimentDependencyGraph.Graph("fixture",
            [new("local", "утверждение", thesis, "", "", [], a), new("premise", "утверждение", premise, "", "", [], c),
             new("external", "утверждение", second, "", "", [], b)],
            [new("local", "premise", "посылка", "Тезис опирается на условие.", a),
             new("premise", "external", "посылка", "Прибор поставлен лаборатории.", c)], 0);
        string graphFile = Path.Combine(root, Guid.NewGuid().ToString("N"), "graph.json");
        string sectionFolder = Path.GetDirectoryName(ExperimentRetellingPlan.StructurePath(graphFile))!;
        ResultStore.Write(Path.Combine(sectionFolder, "structure-0002.json"), new ExperimentRetellingPlan.Reply("Снабжение",
            [new([new("external", "thesis", false, "Опорное утверждение.", "")])]));
        int calls = 0;
        Task<string> Ask(string operation, string system, string input, CancellationToken token)
        {
            Require(operation == "structure-0001", "Лишний запрос исправления или повтор сохранённой части.");
            calls++;
            return Task.FromResult(JsonSerializer.Serialize(new ExperimentRetellingPlan.Reply("Приборы",
                [new([new("external", "thesis", false, "Соседний тезис.", ""),
                    new("premise", "evidence", false, "Повторная привязка.", "")]),
                 new([new("local", "thesis", false, "Основной тезис.", ""),
                    new("premise", "condition", false, "Условие.", ""),
                    new("entity-id", "example", false, "Идентификатор сущности.", "")]),
                 new([new("another-entity", "thesis", false, "Группа без местных узлов.", "")])])));
        }
        var structure = await ExperimentRetellingPlan.Form(text, registry, graph, graphFile, Ask,
            new NonfictionWork.Progress<(int, int)>(_ => { }), default, clarifyRoles: false, workers: 1);
        var cleaned = structure.Sections[0].Groups.Single().Items;
        Require(calls == 1 && cleaned.Select(item => item.Id).SequenceEqual(new[] { "local", "premise" }) &&
            cleaned[0].Links.Single().Needs == "premise" &&
            cleaned[1].Role == "condition" && cleaned[1].Links.Single().Needs == "external" &&
            structure.Sections[1].Groups.Single().Items.Single().Id == "external",
            "Посторонняя запись или дубль попали в структуру, либо одна из зависимостей потерялась.");
        var saved = ResultStore.Read<ExperimentRetellingPlan.Reply>(Path.Combine(sectionFolder, "structure-0001.json"));
        Require(saved.Groups.Single().Items.Select(item => item.Id).SequenceEqual(new[] { "local", "premise" }),
            "Контрольная точка содержит посторонние или повторные узлы.");

        string fallbackFile = Path.Combine(Path.GetDirectoryName(graphFile)!, "fallback", "graph.json");
        var fallback = await ExperimentRetellingPlan.Form(text, registry, graph, fallbackFile,
            (_, _, _, _) => Task.FromResult("""{"title":"","groups":[{"items":[{"Id":"local","Role":"thesis","Additional":true}]}]}"""),
            new NonfictionWork.Progress<(int, int)>(_ => {}), default, clarifyRoles: false, workers: 1);
        var recovered = fallback.Sections.SelectMany(s => s.Groups).SelectMany(g => g.Items).ToArray();
        Require(fallback.Sections.Length == 2 && recovered.Select(item => item.Id).SequenceEqual(new[] { "local", "premise", "external" }) &&
            recovered.All(item => !item.Additional),
            "Неполная разметка потеряла узлы графа или сохранила ошибочный необязательный тезис.");

        var plan = ExperimentRetellingPlan.Select(structure, 100, graphFile);
        string planFile = ExperimentRetellingPlan.PlanPath(graphFile, 100);
        var progress = new NonfictionWork.Progress<(int, int)>(_ => {});
        var draft = await ExperimentRetellingText.Write(plan, planFile, (_, _, _, _) => Task.FromResult("не JSON"),
            progress, default);
        var parts = draft.Parts.Select(part => new ExperimentRetellingText.Passage(part.Number, part.Rows.Select(row =>
            row.Id == "premise" ? row with { Text = "Переформулировка, которую модель не проверила." } : row).ToArray())).ToArray();
        int audits = 0;
        Task<string> Audit(string operation, string system, string input, CancellationToken token)
        {
            Require(operation is "theses-audit-0001" or "theses-audit-0002", "Неполная сверка породила лишний запрос.");
            audits++;
            var id = operation.EndsWith("0001", StringComparison.Ordinal) ? "local" : "external";
            return Task.FromResult(JsonSerializer.Serialize(new ExperimentRetellingText.Audit([new(id, true, "")])));
        }
        var review = await ExperimentRetellingText.Verify(plan, new(parts), planFile, Audit, progress, default, text);
        Require(audits == 2 && review.Passed && review.SourceFallbacks.SequenceEqual(new[] { "premise" }) &&
            review.Parts.SelectMany(part => part.Rows).Single(row => row.Id == "premise").Text == premise,
            "Недостающая оценка не восстановлена по точной цитате.");
        Console.WriteLine("Удалён дубль из группы без тезиса, обе зависимости сохранены. Неполная разметка восстанавливается из графа.");
    }

    private static void CheckLocalSchemas()
    {
        foreach (var (operation, expected) in new[] {
            ("experiment-entities-1", "entities"), ("graph-local-0001", "nodes"), ("graph-links-0002", "edges"),
            ("structure-0001", "groups"), ("structure-0001-resolve-roles", "items"),
            ("theses-write-0001", "rows"), ("theses-audit-0001", "verdicts"),
            ("theses-repair-0001", "rows"), ("theses-lead-v2-0001", "rows"),
            ("theses-lead-v2-check-0001", "verdicts"), ("theses-lead-read-check-0001", "rows")
        })
        {
            var schema = JsonSerializer.SerializeToElement(GraphThesisSchema.ForOperation(operation));
            Require(schema.GetProperty("properties").TryGetProperty(expected, out _), "Неверный контракт LM Studio: " + operation);
        }
        Require(GraphThesisSchema.ForOperation("thesis-fragment-draft") == null, "Схема графа затронула фрагменты.");
    }

    internal static async Task<bool> RunLocal(string root, int minimumReduction, int target, bool fragmentsOnly, bool graphOnly)
    {
        if (minimumReduction is < 0 or > 70) throw new ArgumentOutOfRangeException(nameof(minimumReduction));
        if (target is < 100 or > 1000000) throw new ArgumentOutOfRangeException(nameof(target));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var http = NonfictionLocalModel.CreateClient();
        var catalog = new ModelCatalog(http);
        var models = await catalog.LmStudio(timeout.Token);
        string writer = StageModels.Resolve("@gemma4:12b", models.Language);
        string embedding = models.Embedding.First(model => model.Id.Contains("nomic", StringComparison.OrdinalIgnoreCase)).Id;
        var sample = Samples[0] with
        {
            Context = Samples[0].Context + " Объёмы сравнивают по делениям, чтобы заметить разницу при неизменной массе образца.",
            Example = Samples[0].Example + " Пример показывает роль свободного объёма: сила, способная повредить стенки, появляется при ограничении расширения."
        };
        var report = new List<object>();
        bool allPassed = true;
        if (fragmentsOnly && graphOnly) throw new ArgumentException("Выберите только один маршрут.");
        foreach (bool graph in fragmentsOnly ? new[] { false } : graphOnly ? new[] { true } : new[] { false, true })
        {
            string route = graph ? "graph" : "fragments";
            string data = Path.Combine(root, route);
            Directory.CreateDirectory(data);
            string source = Path.Combine(data, sample.Title + ".txt");
            File.WriteAllText(source, sample.Text);
            var (book, bookFolder) = BookImport.Load(data, source, false, timeout.Token);
            var limits = new FragmentTextLimits(minimumReduction);
            var writerInfo = new LibraryStage("writing", "Тезисы", "LM Studio", writer);
            var attempt = ThesisAttemptStorage.Begin(data, book, graph, writerInfo, 100, target, graph ? 50 : null, graph ? null : limits);
            string status = "";
            Func<ReaderPackage?>? package = null;
            bool passed = false;
            try
            {
                if (graph)
                {
                    var options = new GraphThesisWorkflow.Options(data, book, book.Text, 100, target, embedding, writer, false, 50);
                    var workflow = new GraphThesisWorkflow(options, Resolve, (model, output) => Open(model, output, null), catalog.LmStudio);
                    passed = await workflow.Run(new NonfictionWork.Progress<GraphThesisWorkflow.Update>(update => Print(update.Message)),
                        new NonfictionWork.Progress<GraphThesisWorkflow.Result>(result => Print(result.Message)), timeout.Token);
                    if (passed) package = GraphThesisWorkflow.CapturePackage(options);
                }
                else
                {
                    var options = new FragmentThesisWorkflow.Options(data, Path.Combine(bookFolder, "preparation"), book, book.Text,
                        new FragmentSession(100, target, "", ""), embedding, writer, limits);
                    FragmentThesisWorkflow.DraftState? drafts = null;
                    bool literaryStarted = false;
                    var workflow = new FragmentThesisWorkflow(Resolve, Open);
                    passed = await workflow.Run(options, catalog.LmStudio, NoProgress<FragmentThesisWorkflow.BoundaryUpdate>(),
                        new NonfictionWork.Progress<FragmentThesisWorkflow.DraftUpdate>(update =>
                        {
                            if (update.State != null) drafts = update.State;
                            Print(update.Message);
                        }), new NonfictionWork.Progress<FragmentThesisWorkflow.Update>(update =>
                        {
                            if (update.Message != null) Print(update.Message);
                        }), () => literaryStarted = true, timeout.Token);
                    if (literaryStarted && drafts != null)
                        package = () => FragmentThesisWorkflow.BuildLiteraryPackage(bookFolder, book, book.Text,
                            drafts.Writer, drafts.Work, default, limits).Package;
                }
            }
            catch (Exception error)
            {
                Print(AppLog.Redact(error.Message));
            }
            await ThesisAttemptStorage.Record(data, attempt, writerInfo, passed ? "Готов" : "Не завершена", status, package);
            var saved = LibraryCatalog.LoadIndex(data).Variants.Single(entry => entry.Id == attempt.Id);
            string? text = null;
            int links = 0;
            if (saved.ResultFile.Length > 0)
            {
                var reading = LibraryCatalog.OpenThesisAttempt(data, saved);
                var map = ResultStore.Read<ReaderTraceManifest>(reading.ManifestPath);
                var original = Anchors(reading.OriginalPath);
                var retelling = Anchors(reading.RetellingPath);
                Require(map.Links.All(link => retelling.ContainsKey(link.ThesisId) &&
                    link.SourceIds.Length > 0 && link.SourceIds.All(original.ContainsKey)), "Пакет содержит неверную ссылку.");
                links = map.Links.Length;
                text = string.Join("\n\n", map.Links.Select(link => retelling[link.ThesisId]));
            }
            report.Add(new { Route = route, saved.Status, Message = status, Writer = writer, Links = links, Text = text,
                Target = target, MinimumReduction = graph ? (int?)null : minimumReduction });
            allPassed &= saved.Status == "Готов";
            void Print(string message)
            {
                if (status == message) return;
                status = message;
                Console.WriteLine(route + " · " + message);
            }
        }
        ResultStore.Write(Path.Combine(root, "thesis-routes-local.json"), report);
        return allPassed;

        Task<string> Resolve(string model, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(model);
        }

        IThesisModel Open(string model, int output, int? parallelism) =>
            new ThesisModelClient(http, "", model, StageModels.Defaults() with { Enabled = false }, output, parallelism);
    }

    private static async Task<Comparison> Check(string root, Sample sample, bool graph)
    {
        string route = graph ? "graph" : "fragments";
        string data = Path.Combine(root, route);
        Directory.CreateDirectory(data);
        string path = Path.Combine(data, sample.Title + ".txt");
        File.WriteAllText(path, sample.Text);
        var (book, bookFolder) = BookImport.Load(data, path, false, default);
        string preparation = Path.Combine(bookFolder, "preparation");
        var paragraphs = FragmentBoundaries.Scope(book.Text, 100);
        Require(paragraphs.Length == 4, "Неверный контрольный текст.");
        FragmentBoundaries.Fragment[] parts =
        [new(1, 3, paragraphs[0].Start, paragraphs[1].End), new(3, 5, paragraphs[2].Start, paragraphs[3].End)];
        var plan = new FragmentBoundaries.Plan(parts, parts, ["", "Граница исходного абзаца"], [0, 0, 0, 0]);
        const string embedding = "embedding-fixture", reviewer = "gemma-fixture", writer = "writer-fixture";
        const int target = 500;
        var cache = FragmentBoundaries.Location(book.Text, paragraphs[^1].End, target, data, embedding, reviewer);
        ResultStore.Write(cache.Final, plan);
        ResultStore.Write(FragmentBoundaries.GraphSelectionPath(data, embedding),
            new FragmentBoundaries.GraphBoundaryModels(embedding, reviewer));
        var session = new FragmentSession(100, target, embedding, reviewer);
        session.Save(preparation);
        var limits = new FragmentTextLimits(20, 5, 80);
        var fake = new ModelFixture(sample);
        var writerInfo = new LibraryStage("writing", "Тезисы", "LM Studio", writer);
        var attempt = ThesisAttemptStorage.Begin(data, book, graph, writerInfo, 100, target,
            graph ? 50 : null, graph ? null : limits);

        Task<LocalModels> NoCatalog(CancellationToken _) => throw new InvalidOperationException("Разметка должна работать без LM Studio.");
        Task<string> Resolve(string model, CancellationToken _) => Task.FromResult(model);
        var graphStages = new List<GraphThesisWorkflow.Stage>();
        FragmentThesisWorkflow.DraftState? drafts = null;
        var fragments = new FragmentThesisWorkflow(Resolve, (_, _, _) => fake);
        var options = new FragmentThesisWorkflow.Options(data, preparation, book, book.Text, session, embedding, writer, limits);
        var graphOptions = new GraphThesisWorkflow.Options(data, book, book.Text, 100, target, embedding, writer, false, 50);
        var graphed = new GraphThesisWorkflow(graphOptions, Resolve, (_, _) => fake, NoCatalog);

        Task<bool> Run(CancellationToken token) => graph
            ? graphed.Run(NoProgress<GraphThesisWorkflow.Update>(), new NonfictionWork.Progress<GraphThesisWorkflow.Result>(
                outcome => graphStages.Add(outcome.Stage)), token)
            : fragments.Run(options, NoCatalog, NoProgress<FragmentThesisWorkflow.BoundaryUpdate>(),
                new NonfictionWork.Progress<FragmentThesisWorkflow.DraftUpdate>(update =>
                {
                    if (update.State != null) drafts = update.State;
                }), NoProgress<FragmentThesisWorkflow.Update>(), () => { }, token);

        using (var stop = new CancellationTokenSource())
        {
            fake.InterruptAt = graph ? "theses-audit-" : "thesis-fragment-review";
            fake.Stop = stop.Cancel;
            try
            {
                await Run(stop.Token);
                throw new InvalidOperationException("Ожидалась остановка перед проверкой.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var early = fake.Operations.Where(operation => IsDraft(operation)).ToArray();
        Require(early.Length == 2, "Обе части должны быть написаны до остановки.");
        await ThesisAttemptStorage.Record(data, attempt, writerInfo, "Остановлена", "Проверка", null);
        Require(LibraryCatalog.LoadIndex(data).Variants.Single(LibraryCatalog.IsThesisAttempt).Status == "Остановлена",
            "Остановка потерялась в библиотеке.");

        fake.InterruptAt = null;
        Require(await Run(default), "Не удалось завершить " + route);
        Require(fake.Operations.Count(IsDraft) == early.Length, "Возобновление перезаписало принятые черновики.");
        if (!graph && sample.Id == "ice")
            Require(fake.Operations.Count(operation => operation == "thesis-fragment-literary-acceptance") == 2 &&
                fake.Operations.Count(operation => operation == "thesis-fragment-meaning") == 5,
                "Литературная редактура не восстановила проверенный текст после нарушений объёма и смысла.");
        if (graph)
        {
            Require(graphStages.SequenceEqual(Enum.GetValues<GraphThesisWorkflow.Stage>()), "Граф выполнил этапы не по порядку.");
            string graphPath = GraphThesisWorkflow.SavedGraph(GraphThesisWorkflow.Folder(graphOptions))!;
            var storedGraph = ResultStore.Read<ExperimentDependencyGraph.Graph>(graphPath);
            Require(storedGraph.Edges.Length == 1 && storedGraph.Edges[0].Evidence.Quote == sample.Condition,
                "Граф потерял межфрагментную зависимость и её точную цитату.");
        }

        Func<ReaderPackage?> capture = graph ? GraphThesisWorkflow.CapturePackage(graphOptions)!
            : () => FragmentThesisWorkflow.BuildLiteraryPackage(bookFolder, book, book.Text, writer, drafts!.Work, default, limits).Package;
        await ThesisAttemptStorage.Record(data, attempt, writerInfo, "Готов", "Проверено", capture);
        var saved = LibraryCatalog.LoadIndex(data).Variants.Single(LibraryCatalog.IsThesisAttempt);
        Require(saved.Status == "Готов" && saved.Characters > 0, "Принятый результат не опубликован.");
        var package = LibraryCatalog.OpenThesisAttempt(data, saved);
        var map = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
        var original = Anchors(package.OriginalPath);
        var retelling = Anchors(package.RetellingPath);
        Require(map.Links.Length == 2 && map.Links.All(link => retelling.ContainsKey(link.ThesisId) &&
            link.SourceIds.Length > 0 && link.SourceIds.All(original.ContainsKey)), "В пакете есть неверный адрес исходного текста.");
        foreach (string meaning in new[] { sample.Condition, sample.Caveat })
        {
            var link = map.Links.Single(link => retelling[link.ThesisId].Contains(meaning, StringComparison.Ordinal));
            Require(link.SourceIds.Any(id => original[id].Contains(meaning, StringComparison.Ordinal)),
                "Условие сохранено, но указывает на другой абзац.");
        }
        int requestCount = fake.Operations.Count;
        Require(await Run(default) && fake.Operations.Count == requestCount, "Повтор отправил запросы для сохранённой книги.");
        if (sample.Id == "ice") await CheckDesktop(data, path, book.Text, writer, embedding, target, saved.Id, graph);
        return new(sample.Id, route, book.Text.Length, saved.Characters, map.Links.Length, requestCount, 2);

        static bool IsDraft(string operation) => operation == "thesis-fragment-draft" ||
            operation.StartsWith("theses-write-", StringComparison.Ordinal);
    }

    private static async Task CheckDesktop(string root, string path, string text, string writer,
        string embedding, int target, string earlierAttempt, bool graph)
    {
        string? previous = Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", root);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var http = new HttpClient(new NoNetwork());
            using var form = new BookSettingsForm(false, http)
            {
                ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000)
            };
            T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            form.Shown += async (_, _) =>
            {
                try
                {
                    await form.LoadBookAsync(path);
                    var editor = Field<RichTextBox>("preparationText");
                    if (editor.Text != text)
                    {
                        editor.Text = text;
                        Field<Button>("saveEdition").PerformClick();
                    }
                    var embeddingBox = Field<ComboBox>("embeddingModel");
                    embeddingBox.SelectedIndex = embeddingBox.Items.Add(new ModelOption(embedding, embedding));
                    Field<TabControl>("mainTabs").SelectedTab = Field<TabPage>("boundaryPage");
                    Field<ComboBox>("thesisMethod").SelectedIndex = graph ? 1 : 0;
                    var route=Field<CheckBox>("thesisRoute");
                    Require(route.Text=="Ускоренный вариант","Флажок ускоренного маршрута.");
                    if(!graph)
                    {
                        route.Checked=true;
                        Require(Field<Label>("digestStatus").Visible && !Field<Panel>("classicThesisPanel").Visible,"Конспект не переключил рабочую область.");
                        route.Checked=false;
                    }
                    if (graph)
                    {
                        Field<ComboBox>("thesisProvider").SelectedIndex = 0;
                        Field<CheckBox>("thesisRoute").Checked = false; // Restore the classic graph revision prepared above.
                        Field<NumericUpDown>("graphFragmentSize").Value = target;
                        Field<ComboBox>("thesisModel").Text = writer;
                    }
                    var process = Field<Button>("thesisProcess");
                    Require(process.CanSelect, "Кнопка запуска тезисов недоступна.");
                    process.PerformClick();
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    while (Field<CancellationTokenSource?>("thesisBatchRun") != null)
                        await Task.Delay(20, deadline.Token);
                    var saved = LibraryCatalog.LoadIndex(root).Variants
                        .Where(LibraryCatalog.IsThesisAttempt).Single(entry => entry.Id != earlierAttempt);
                    Require(saved.Status == "Готов", "Настольный запуск не восстановил результат: " + saved.Status + " · " + saved.AttemptStep);
                    await form.RefreshLibraryAsync();
                    var library = LibraryCatalog.LoadIndex(root);
                    await form.OpenReaderAsync(library.Books.Single(), saved);
                    var readers = Field<IList<RetellsMello.Fb2Reader.TwoPages.MainWindow>>("readerWindows");
                    Require(readers.Count == 1, "Сохранённая попытка не открылась в ридере.");
                    readers[0].Close();
                    done.TrySetResult();
                }
                catch (Exception error) { done.TrySetException(error); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", previous); }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Повтор в интерфейсе не должен запрашивать модель.");
    }

    private static Dictionary<string, string> Anchors(string path) => XDocument.Load(path).Descendants()
        .Where(element => element.Attribute("id") != null).ToDictionary(element => element.Attribute("id")!.Value, element => element.Value);

    private static IProgress<T> NoProgress<T>() => new NonfictionWork.Progress<T>(_ => { });

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Comparison(string Sample, string Route, int OriginalCharacters, int RetellingCharacters, int Links,
        int ModelRequests, int PreservedMeanings);

    private sealed class ModelFixture(Sample sample) : IThesisModel
    {
        public int Parallelism => 1;
        internal List<string> Operations { get; } = [];
        internal string? InterruptAt { get; set; }
        internal Action? Stop { get; set; }

        public Task<string> Ask(string operation, string system, string input, int output, string folder,
            CancellationToken token, IProgress<ProgressInfo>? progress = null, string? legacyUser = null)
        {
            token.ThrowIfCancellationRequested();
            if (InterruptAt != null && operation.StartsWith(InterruptAt, StringComparison.Ordinal))
            {
                Stop!();
                token.ThrowIfCancellationRequested();
            }
            Operations.Add(operation);
            using var json = JsonDocument.Parse(input);
            var payload = json.RootElement;
            object reply = operation switch
            {
                "thesis-fragment-draft" => Reading(payload),
                "thesis-fragment-review" => new { reading = Reading(payload.GetProperty("fragment")), doubts = Array.Empty<object>() },
                "thesis-fragment-literary" => new { blocks = payload.GetProperty("blocks").EnumerateArray()
                    .Select(block => new { id = Field(block, "id"), text = LiteraryText(Field(block, "text")) }).ToArray() },
                "thesis-fragment-literary-acceptance" => new { accepted = true, reason = "Изложение ясное.", blockIds = Array.Empty<string>() },
                "thesis-fragment-meaning" => payload.GetProperty("candidate").EnumerateArray()
                    .Any(block => block.GetString()!.Contains("Повреждение неизбежно", StringComparison.Ordinal))
                    ? new { accepted = false, reason = "Сверка условий.", issues = new[] { "Возможность повреждения сформулирована как неизбежность." } }
                    : new { accepted = true, reason = "Смысл сохранён.", issues = Array.Empty<string>() },
                var op when op.StartsWith("experiment-entities-", StringComparison.Ordinal) =>
                    new { entities = Array.Empty<object>() },
                var op when op.StartsWith("graph-local-", StringComparison.Ordinal) => Node(payload),
                var op when op.StartsWith("graph-links-", StringComparison.Ordinal) => new
                {
                    edges = new[] { new { from = Field(payload.GetProperty("current")[0], "Id"),
                        needs = Field(payload.GetProperty("earlier")[0], "Id"), kind = "оговорка",
                        reason = "Второй фрагмент уточняет условия из первого.", quote = sample.Condition } }
                },
                var op when op.StartsWith("structure-", StringComparison.Ordinal) => Structure(payload),
                var op when op.StartsWith("theses-write-", StringComparison.Ordinal) => new { rows = payload.GetProperty("groups").EnumerateArray()
                    .SelectMany(group => group.GetProperty("items").EnumerateArray()).Select(item =>
                        new { id = Field(item, "Id"), text = Field(item, "Meaning") }).Append(new { id = "extra", text = "Лишняя строка" }).ToArray() },
                var op when op.StartsWith("theses-audit-", StringComparison.Ordinal) => new { verdicts = payload.GetProperty("evaluate").EnumerateArray()
                    .SelectMany(id => Enumerable.Repeat(new { id = id.GetString(), ok = true, reason = false }, 2)).ToArray() },
                var op when op.StartsWith("theses-lead-", StringComparison.Ordinal) => new { rows = Array.Empty<object>() },
                _ => throw new InvalidOperationException("Незапланированный запрос теста: " + operation)
            };
            return Task.FromResult(JsonSerializer.Serialize(reply, NonfictionGraphModels.Json));
        }

        private string LiteraryText(string text) => sample.Id != "ice" ? text : text == sample.Condition
            ? string.Join(" ", Enumerable.Repeat(text, 4))
            : text.Replace("Повреждение возможно", "Повреждение неизбежно", StringComparison.Ordinal);

        private object Node(JsonElement payload)
        {
            string source = Field(payload, "source");
            string statement = source.Contains(sample.Condition, StringComparison.Ordinal) ? sample.Condition : sample.Caveat;
            return new { nodes = new[] { new { id = "n1", kind = "вывод", text = statement,
                voice = "Автор", conditions = "", entities = new[] { 9999 }, quote = statement } } };
        }

        private static object Structure(JsonElement payload)
        {
            var items = payload.GetProperty("local").EnumerateArray().Select(node =>
                new { id = Field(node, "Id"), role = "thesis", additional = false, reason = "Самостоятельное условие.", uncertainty = "" });
            return new { title = "Условия наблюдения", groups = items.Select(item => new { items = new[] { item } }).ToArray() };
        }

        private NonfictionPartReading.Reading Reading(JsonElement payload)
        {
            var rows = payload.GetProperty("core").EnumerateArray().ToArray();
            var first = rows.First(row => Field(row, "text").Contains(sample.Condition, StringComparison.Ordinal) ||
                Field(row, "text").Contains(sample.Caveat, StringComparison.Ordinal));
            string text = Field(first, "text").Contains(sample.Condition, StringComparison.Ordinal) ? sample.Condition : sample.Caveat;
            return new("Условия наблюдения", [new(text, "conclusion", "Автор", "author", "", [first.GetProperty("id").GetInt32()])], [], []);
        }

        private static string Field(JsonElement row, string field) => row.GetProperty(field).GetString()!;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
