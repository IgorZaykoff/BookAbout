// Предоставляет модельные ответы для этапов графа научпопа. Контрольные примеры проверяют состав и
// связь материала при повторном открытии.

using BookForm;
using System.Text.Json;

static class NonfictionGraphChecks
{
    private static BookDocument Book() => new("graph.txt", "Измерения", "Пример",
        "В опыте участвовали 12 растений. У окна было светлее и теплее. У окна растения росли быстрее. Поэтому опыт не позволяет отделить вклад света от вклада температуры.\nТолько при одинаковой температуре этот способ сравнения отделяет вклад освещения.", "");

    internal static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("nonfiction_parts_without_reader_retains_source_but_does_not_publish_unverified_theses", async () =>
        {
            var book = new BookDocument("roles.txt", "Опыт", "Автор",
                "Глава 1. Вода\nГоворит мужчина:\n— Ой!\nГлава 2. Лёд\nПри охлаждении вода образует лёд.", "");
            var result = await NonfictionGraphPipeline.Run(Path.Combine(root, "parts-no-reader"), book,
                NonfictionGraphPipeline.Original, 0, null, default);
            var d = result.Nonfiction!;
            assert(!result.Complete && !Nonfiction.Ready(result) && d.Claims.Length == 0,
                "Source-only processing issued unverified theses");
            assert(d.SemanticParts is { Length: 2 } && d.SemanticParts[0].LastParagraph == 3 &&
                d.SemanticParts.SelectMany(p => p.Sources).SequenceEqual(d.Sources.Select(s => s.Id)),
                "Author sections or source ownership were lost");
        });

        await test("nonfiction_parts_accepts_synthesis_of_interviews_and_barter_with_context", async () =>
        {
            var book = new BookDocument("two-parts.txt", "Примеры из научпопа", "Авторы", """
                Глава 1. Интервью
                Путешествуя, я задавал различным людям в разных странах один и тот же вопрос: «Сколько лет вы хотите прожить и почему»?
                Вот некоторые ответы из более 100 моих коротких интервью.
                Явно, студент. Спешит. На ходу говорит:
                – Не знаю – быстро удаляясь – у меня дед дожил до 90 лет, я тоже доживу…
                Пожилая пара, кажется, туристы. Говорит мужчина:
                – Нам, т.е. человеку не дано знать время своей жизни – женщина добавляет – я умру первой.
                – Ой! Мы об этом совсем не думаем. Но, хочется до ста лет дожить.
                Ответы были разными, но, почти во всех ответах звучали цифры возраста до 90 лет. Редко звучала цифра 100. Ни один человек не назвал цифру больше 100.
                Глава 2. Бартер
                Понятно, что для высокоорганизованного общества бартер не удобен.
                Вырастив яблоки, нуждающийся в обуви садовник должен найти сапожника, охочего именно до этих фруктов.
                Джевонс приводит историю Зели в качестве доказательства крайней непрактичности бартера.
                И бог с ней, с Зели, ее случай все же анекдотичен, результат столкновения разных культур и эпох.
                Иногда потребуется тройной или четверной обмен.
                """, "");
            string data = Path.Combine(root, "parts-real-fragments");
            var local = new SemanticFixture((prompt, input) =>
            {
                assert(prompt == NonfictionPartReading.ReadPrompt, "Unexpected local request");
                var rows = input.GetProperty("core").EnumerateArray().ToArray();
                int[] Find(string text) => rows.Where(r => r.GetProperty("text").GetString()!.Contains(text))
                    .Select(r => r.GetProperty("id").GetInt32()).ToArray();
                int[] Refs(params string[] pieces) => pieces.SelectMany(Find).Distinct().ToArray();
                var interview = Find("коротких интервью").Length > 0;
                var thesis = interview ? new NonfictionPartReading.Thesis(
                    "По словам автора, почти все опрошенные называли желаемый возраст до 90 лет. Сто лет называли редко, а больше ста не назвал никто.",
                    "observation", "Автор книги", "author", "Короткие интервью автора.",
                    Refs("один и тот же вопрос", "коротких интервью", "почти во всех", "Редко звучала", "больше 100")) :
                    new("В сложном обществе прямой бартер неудобен. При несовпадении потребностей иногда нужны несколько обменов.",
                        "conclusion", "Автор книги", "author", "Натуральный обмен.",
                        Refs("бартер не удобен", "именно до этих фруктов", "тройной или четверной"));
                var details = interview ? new List<NonfictionPartReading.Detail>
                {
                    new("example", "Студент ориентируется на возраст своего деда.", "Студент",
                        Refs("явно", "Явно", "Спешит", "На ходу", "дед дожил"), 1, "Пример ответа."),
                    new("example", "Другая собеседница упоминает сто лет.", "Собеседница",
                        Refs("Ой!", "хочется до ста"), 1, "Редкое пожелание.")
                } :
                [
                    new("example", "Садовник ищет сапожника, которому нужны яблоки.", "Автор книги",
                        Refs("яблоки"), 1, "Показывает механизм."),
                    new("caveat", "Джевонс видел в истории Зели доказательство. Остальский считал случай анекдотичным.",
                        Refs("Джевонс", "анекдотичен").Length > 0 ? "Джевонс и Остальский" : "Автор",
                        Refs("Джевонс", "анекдотичен"), 1, "Ограничивает силу отдельного примера.")
                ];
                var missing = rows.Select(r => r.GetProperty("id").GetInt32()).Except(thesis.Sources.Concat(details.SelectMany(t => t.Sources))).ToArray();
                if (missing.Length != 0) details.Add(new("context", "Представление собеседника или раздела.", "Рассказчик", missing, 0, "Контекст."));
                return new NonfictionPartReading.Reading(interview ? "Что показали ответы?" : "Почему неудобен бартер?", [thesis], details.ToArray(), []);
            });
            var submissions = new List<string>();
            var staged = new List<RetellingResult>();
            Task<string> Generate(string model, string prompt, string input, int output, int attempts, string trace, CancellationToken token)
            {
                assert(staged.Any(r => r.Nonfiction?.SemanticParts?.Length == 2 && !r.Complete),
                    "The map was not saved before the semantic review");
                submissions.Add(model);
                assert(prompt == NonfictionPartReading.ReviewPrompt && model == StageModels.Luna,
                    "Cloud was used for work covered by the local reader");
                return Task.FromResult(JsonSerializer.Serialize(new NonfictionPartReading.Review(true, "Оговорка верно передаёт разницу позиций.")));
            }

            var result = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, 1m, Generate, default,
                updated: staged.Add, preparation: Preparation(new SemanticFixture((prompt, input) =>
                    prompt == NonfictionPartReading.ReviewPrompt ? new NonfictionPartReading.Review(true, "Итог относится к ответам опрошенных.") :
                    local.Respond(prompt, input))));
            var d = result.Nonfiction!;
            assert(Nonfiction.Ready(result) && d.SemanticParts is { Length: 2 } && d.Claims.Length == 2 &&
                d.Claims[0].Evidence.Select(id => d.Sources.Single(s => s.Id == id).Paragraph).Distinct().Count() == 3,
                "Separate source spans did not assemble the author's synthesis");
            assert(d.Claims.All(c => !c.Text.StartsWith("Ой") && !c.Text.StartsWith("Говорит")) &&
                d.Passages.SelectMany(p => p.Blocks).Any(b => b.Kind == "caveat") &&
                NonfictionReadingRoute.Blocks(d).Count() == 2 && submissions.SequenceEqual([StageModels.Luna]),
                "A detail leaked into the short route or the caveat bypassed review");
            var replay = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, 1m, Generate, default,
                preparation: Preparation(local));
            assert(Nonfiction.Ready(replay) && replay.Text == result.Text && submissions.Count == 1, "Completed edition was reprocessed");
        });

        await test("nonfiction_parts_preserves_confirmed_long_dialogue_even_on_semantic_and_vector_seams", async () =>
        {
            var book = new BookDocument("dialogue.txt", "Диалог", "",
                "Глава 1. Обмен\n— " + new string('а', 4500) + "\n— Ответ продолжается.\n— Я уточняю вопрос.\nГлава 2. Итог\nИзмерение завершилось.", "");
            string data = Path.Combine(root, "parts-long-dialogue");
            string folder = ResultStore.SaveBook(data, book);
            var choices = LogicalBlocks.Candidates(book).Select(p => new DialogueDecision(p, "join", "Один обмен."));
            ResultStore.Write(Path.Combine(folder, LogicalBlocks.FileName), LogicalBlocks.Build(book, choices));
            var (source, _) = NonfictionSourceIndex.Build(book);
            var declared = NonfictionParts.Assemble(book, folder, source);
            var inside = TextIndex.For(book).Paragraphs[2].Start;
            var parts = await NonfictionParts.Divide(declared, new Dictionary<int, double> { [inside] = -1 }, new(1000), [], default);
            assert(parts.Length == 2 && parts[0].Part.LastParagraph == 4 &&
                parts[0].Rows.Select(s => s.Paragraph).Distinct().SequenceEqual([1, 2, 3, 4]), "Long dialogue was broken");
        });

        await test("nonfiction_parts_keeps_unresolved_on_transport_failure_within_budget", async () =>
        {
            string data = Path.Combine(root, "parts-budget");
            int calls = 0;
            Task<string> Fail(string model, string prompt, string input, int output, int sendAttempts, string path, CancellationToken token)
            {
                calls++;
                assert(Directory.EnumerateFiles(path, "*.reserve.json", SearchOption.AllDirectories).Any(),
                    "Request reached transport before a reservation was saved");
                throw new System.Net.Http.HttpRequestException("Synthetic unavailable service");
            }
            var book = Book();
            var first = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, .10m, Fail, default);
            assert(!Nonfiction.Ready(first) && first.Nonfiction?.GraphRun is { Status: "unavailable", ReservedUsd: > 0 } && calls == 1,
                "API failure did not preserve the unverified state");
            var second = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, .000001m, Fail, default);
            assert(calls == 1 && second.Nonfiction?.GraphRun?.ReservedUsd == first.Nonfiction?.GraphRun?.ReservedUsd,
                "Restart allowed a second spend above the cap");
        });

        await test("nonfiction_parts_reuses_embedding_windows_without_breaking_on_similarity", async () =>
        {
            var book = new BookDocument("windows.txt", "Опыты", "", string.Join("\n", Enumerable.Range(1, 15)
                .Select(i => $"В наблюдении {i} исследователь описывает опыт и промежуточные результаты работы.")), "");
            string data = Path.Combine(root, "parts-vectors");
            var settings = new ChunkSettings(160, 50, 50);
            const string model = "fixture-embeddings";
            var embedding = new WindowFixture();
            var chunks = await Chunking.Run(book, settings, model, data, embedding, null, null, default);
            var source = NonfictionSourceIndex.Build(book).Sources;
            var sections = NonfictionParts.Assemble(book, LogicalBlocks.BookFolder(data, book), source);
            embedding.Requested = 0;
            var cached = await NonfictionParts.Scores(data, book, model, settings, sections, null, default);
            var expanded = await NonfictionParts.Scores(data, book, model, settings, sections, embedding, default);
            assert(chunks.Complete && cached.Count > 0 && expanded.Count == 14 &&
                embedding.Requested == (expanded.Count - cached.Count) * 2, "Previously evaluated windows were recomputed.");
            var same = await NonfictionParts.Divide(sections, expanded, settings, [], default);
            assert(same.Select(p => p.Rows[0].Start).SequenceEqual(chunks.Chunks.Select(c => c.Start)),
                "With no semantic break, nonfiction and fiction chose different admissible seams.");
            int nearby = sections[0].Units[2].Rows[0].Start;
            var moved = await NonfictionParts.Divide(sections, new Dictionary<int, double> { [nearby] = -1 },
                settings with { Target = nearby + 10 }, [], default);
            assert(moved[1].Rows[0].Start == nearby && moved[1].Part.BoundaryReason.Contains("cos <"),
                "A strong admissible semantic boundary was ignored.");
        });

        await test("nonfiction_parts_reuses_reviewed_parts_after_cancellation", async () =>
        {
            var book = new BookDocument("resume.txt", "Сверка", "Автор",
                "Глава 1. Давление\nДавление измеряют в паскалях.\nГлава 2. Теплота\nЭнергию измеряют в джоулях.", "");
            string data = Path.Combine(root, "parts-resume");
            using var cancellation = new CancellationTokenSource();
            bool interrupt = true;
            int readsFirst = 0;
            var local = new SemanticFixture((prompt, input) =>
            {
                if (prompt == NonfictionPartReading.ReviewPrompt)
                    return new NonfictionPartReading.Review(true, "Проверено название единицы.");
                var rows = input.GetProperty("core").EnumerateArray().ToArray();
                var text = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                bool first = text.GetProperty("text").GetString()!.Contains("паскалях");
                if (first) readsFirst++;
                if (!first && interrupt)
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                return new NonfictionPartReading.Reading("Какая единица измерения?",
                    [new(text.GetProperty("text").GetString()!.Trim(), "definition", "Автор", "author", "",
                        [text.GetProperty("id").GetInt32()])],
                    [new("omit", "", "Автор", rows.Where(r => r.GetProperty("heading").GetBoolean())
                        .Select(r => r.GetProperty("id").GetInt32()).ToArray(), 0, "Заголовок.")], []);
            });
            string path = Path.Combine(Nonfiction.Folder(data, book, NonfictionGraphPipeline.Original), Nonfiction.Mode, "result.json");
            try
            {
                await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Original, 0, null,
                    cancellation.Token, preparation: Preparation(local));
                throw new Exception("Cancellation was lost.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            var interrupted = LibraryCatalog.ReadResult(path);
            assert(interrupted.Nonfiction?.Claims.Length == 1 && interrupted.Integrity?.Complete == false,
                "Cancellation did not publish the already reviewed part as a draft.");
            interrupt = false;
            var resumed = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Original, 0, null,
                default, preparation: Preparation(local));
            assert(resumed.Nonfiction?.Claims.Length == 2 && Nonfiction.Ready(resumed) && readsFirst == 1,
                "Resuming lost or reprocessed the reviewed part.");
        });

        await test("nonfiction_parts_transport_enforces_semantic_response_schemas", () =>
        {
            foreach (var (prompt, field) in new[]
            {
                (NonfictionParts.BoundaryReviewPrompt, "decisions"),
                (NonfictionLiteraryPass.Prompt, "blocks"),
                (NonfictionLiteraryPass.Prompt + "\nИсправь предыдущий ответ.", "blocks"),
                (NonfictionPartReading.ReadPrompt, "theses"),
                (NonfictionPartReading.CombinePrompt, "theses"),
                (NonfictionPartReading.MissingRowsInstruction, "details"),
                (NonfictionPartReading.ReviewPrompt, "accepted")
            })
            {
                var shape = JsonSerializer.SerializeToElement(StoryProtocol.Schema(prompt));
                assert(shape.GetProperty("properties").TryGetProperty(field, out _) &&
                    !shape.GetProperty("properties").TryGetProperty("characters", out _), "LM Studio received the fiction schema.");
            }
            return Task.CompletedTask;
        });

        await test("nonfiction_graph_settles_verified_cost_and_keeps_an_unknown_attempt", async () =>
        {
            string data = Path.Combine(root, "graph-charge-reconciliation");
            using var accounting = RetellingAccounting.Begin(data);
            decimal known = RetellingAccounting.Price(StageModels.Luna, 1200, 0, 300, "default", out _, out _, out _)!.Value;
            int calls = 0;
            Task<string> Generate(string model, string system, string input, int output, int attempts, string trace, CancellationToken token)
            {
                calls++;
                RetellingAccounting.StartCharge(model);
                RetellingAccounting.CompleteCharge(RetellingAccounting.StartCharge(model), 1200, 0, 300, "default");
                assert(attempts >= 2, "Unknown and billed attempts exceed reserved attempts");
                return Task.FromResult("{\"accepted\":[1]}");
            }
            var models = new NonfictionGraphModels(data, .1m, Generate);
            var result = await models.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { probe = 1 },
                2000, "nf-links", default);
            decimal unknown = RetellingAccounting.Price(StageModels.Luna, "test".Length + "{\"probe\":1}".Length + 512, 0, 2000, "default", out _, out _, out _)!.Value;
            assert(result?.Accepted is [1] && models.Reserved == known + unknown, "Settled status lost an unknown charge or held unused attempts");
            var replay = new NonfictionGraphModels(data, .1m, Generate);
            replay.Restore();
            await replay.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { probe = 1 },
                2000, "nf-links", default);
            assert(calls == 1 && replay.Reserved == models.Reserved, "Reopening charged an already reconciled request");
        });

        await test("nonfiction_graph_rejects_foreign_and_unquoted_edges", () =>
        {
            var book = Book();
            var (rows, limits) = NonfictionSourceIndex.Build(book);
            var d = NonfictionGraphAnalysis.Read(book, rows, limits, default);
            var reply = new NonfictionGraphEditorial.Analysis([], [
                new([777], 2, "causes", 2, rows[1].Text.Trim()),
                new([1], 2, "causes", 2, "такого текста в оригинале нет")
            ]);
            var accepted = NonfictionGraphEditorial.Admit(reply, d.Claims, rows, d.Claims.Select(c => c.Id).ToHashSet());
            assert(accepted.Steps.Length == 0, "Unanchored graph edge reached edition");
            return Task.CompletedTask;
        });
    }

    internal static NonfictionGraphPipeline.Preparation Preparation(IKinshipModel reader) =>
        new("", new ChunkSettings(), (_, _) => Task.FromResult(new Dictionary<int, double>()), reader, "test-reader");

    private sealed class WindowFixture : IWindowEmbeddings
    {
        public int Requested { get; set; }
        public Task<float[][]> GetAsync(string[] texts, CancellationToken token)
        {
            Requested += texts.Length;
            return Task.FromResult(texts.Select(_ => new float[] { 1, 0 }).ToArray());
        }
    }

    internal sealed class SemanticFixture(Func<string, JsonElement, object> respond) : IKinshipModel
    {
        public int Parallelism => 1;
        public Task<int> CountAsync(string s, string i, CancellationToken t) => Task.FromResult(i.Length);
        public Task<ContextBudget> GetBudgetAsync(CancellationToken t) => Task.FromResult(new ContextBudget(65_000, 4000, 512, true));
        public Task<string> ExtractAsync(string s, string i, CancellationToken t)
        {
            using var document = JsonDocument.Parse(i);
            return Task.FromResult(JsonSerializer.Serialize(Respond(s, document.RootElement), NonfictionGraphModels.Json));
        }
        internal object Respond(string s, JsonElement i) => respond(s, i);
    }
}
