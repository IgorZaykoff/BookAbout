// Проверяет выборку по всей книге и публикацию быстрого обзора. В интерфейсе результат должен
// открываться на вкладке обзора.

using System.Diagnostics;
using System.Reflection;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using BookForm;
using BookForm.Providers;

internal static class QuickAboutChecks
{
    public static async Task Verify(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        string text = string.Join("\n\n", Enumerable.Range(0, 150).Select(i => $"Абзац {i}. " + new string('я', 180)));
        var book = new BookDocument("test.txt", "Тест", "Автор", text, "");
        await test("quick_samples_cover_whole_book_and_unbroken_text", () =>
        {
            foreach (string source in new[] { text, new string('я', 20000), "Короткий рассказ." })
            {
                var samples = QuickAbout.Samples(source);
                assert(samples.Sum(sample => sample.Text.Length) <= QuickAbout.SampleLimit, "В модель ушло слишком много текста.");
                assert(samples[0].Start == 0 && samples[^1].End == source.Length &&
                    samples.All(sample => source[sample.Start..sample.End] == sample.Text), "Потеряно начало, окончание или точность выборки.");
                assert(samples.Length == (source.Length <= QuickAbout.SampleLimit ? 1 : 6), "Неверное число окон.");
            }
            return Task.CompletedTask;
        });

        await test("quick_publishes_one_request_and_opens_in_own_tab", async () =>
        {
            const string identity = QuickAbout.LocalIdentity;
            string data = Path.Combine(root, "quick");
            const string originalMove = "Две сюжетные линии сходятся так, что поступки героев меняют смысл развязки.";
            var fake = new Fake(Reply(1800, 1750, 1740) with { PlotOriginality = [originalMove] });
            int opens = 0;
            Task<IThesisModel> Open(CancellationToken _)
            {
                opens++;
                return Task.FromResult<IThesisModel>(fake);
            }
            var updates = new List<QuickAbout.Meter>();
            var result = await QuickAbout.Run(data, book, identity, Open, default, meter: new NonfictionWork.Progress<QuickAbout.Meter>(updates.Add));
            var repeat = await QuickAbout.Run(data, book, identity, Open, default);
            var entry = LibraryCatalog.LoadIndex(data).Variants.Single(variant => variant.Mode == QuickAbout.Mode);
            assert(opens == 1 && fake.Inputs.Count == 1 && ResultReadiness.Ready(result) &&
                repeat.Text == result.Text && entry.Status == "Готов" && entry.Cost != null, "Обзор не сохранился или повторно вызвал модель.");
            assert(result.Actual is >= QuickAbout.MinimumCharacters and <= QuickAbout.MaximumCharacters &&
                result.Citations.Length == 0 && result.Parts[0].Paragraphs.Where(p => p.Heading).Select(p => p.Text)
                    .SequenceEqual(["Фабула", "Оригинальность сюжета", "Качество письма", "Жанр и близкие произведения"]) &&
                result.Parts[0].Paragraphs[3].Text == originalMove,
                "Неверный объём с пробелами, состав разделов или лишние ссылки.");
            assert(!File.Exists(Path.Combine(data, "books", result.BookId, "people.json")), "Обзор создал граф как предварительное условие.");
            var writer = entry.Stages.Single(stage => stage.Key == "writing");
            assert(writer.Provider == "LM Studio" && writer.Model == "Gemma 4 E4B", "Сохранена неверная модель.");
            assert(updates.First().Percent == 0 && updates.Any(step => step.Percent is > 0 and < 100) &&
                updates.Last().Percent == 100 && updates.All(step => step.Usd == null), "Локальный индикатор не получил ход ответа.");
            var package = Fb2Export.Ensure(data, entry);
            var fb2 = XDocument.Load(package.RetellingPath);
            var subtitles = fb2.Descendants().Where(node => node.Name.LocalName == "subtitle").Select(node => node.Value).ToArray();
            assert(subtitles.Length == 4 && subtitles[1] == "Оригинальность сюжета", "FB2 потерял заголовки обзора.");
            await CheckTab(data, book, result, assert);
        });

        await test("quick_luna_counts_both_requests_and_reopens_for_free", async () =>
        {
            string data = Path.Combine(root, "luna");
            var extra = Reply(1000, 900, 0) with { PlotOriginality = [], GenreAndRelated = [] };
            using var handler = new LunaFixture(Reply(820, 770, 500), extra);
            using var http = new HttpClient(handler);
            var updates = new List<QuickAbout.Meter>();
            var meter = new NonfictionWork.Progress<QuickAbout.Meter>(updates.Add);
            var bookUpdates = new List<BookLunaSpend>();
            var bookMeter = new NonfictionWork.Progress<BookLunaSpend>(bookUpdates.Add);
            string bookFolder = Path.Combine(data, "books", ResultStore.BookId(book));
            Task<IThesisModel> Open(CancellationToken _) => Task.FromResult<IThesisModel>(
                new ThesisModelClient(http, "fixture", "openai/" + StageModels.Luna, StageModels.Defaults(), QuickAbout.AnswerTokens, null));
            RetellingResult result;
            using (new BookLunaAccounting(bookFolder, bookMeter, true))
                result = await QuickAbout.Run(data, book, QuickAbout.CloudIdentity, Open, default, meter: meter);
            var settled = updates.Where(update => !update.Estimated).Select(update => update.Usd).ToArray();
            assert(handler.Requests == 2 && handler.Reasoning.All(effort => effort == "none") &&
                updates.Count(update => update.Estimated && update.Usd > 0) >= 2 &&
                settled.SequenceEqual(new decimal?[] { .00164m, .00328m }) && updates.All(update => update.Percent == null),
                "Индикатор Luna не разделяет оценку и фактическую сумму двух запросов.");
            var restored = QuickAbout.Restore(data, book, QuickAbout.CloudIdentity);
            assert(restored?.Cost is { KnownUsd: .00328m, Complete: true }, "Сумма сохранённого обзора не восстановилась.");
            assert(bookUpdates.Last() == new BookLunaSpend(new(.00328m, 0, 0), new(.00328m, 0, 0)),
                "Счётчики книги и запуска не получили начисления от облачного клиента.");
            var receipts = Directory.GetFiles(data,"inference-receipts.jsonl",SearchOption.AllDirectories)
                .SelectMany(File.ReadLines).Select(line=>JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            assert(receipts.Length == 2 && receipts.All(row=>row.GetProperty("status").GetString()=="stop" &&
                row.GetProperty("usd").GetDecimal() > 0 && row.GetProperty("inputTokens").GetInt32() > 0) &&
                Directory.GetFiles(data,"*.events.txt",SearchOption.AllDirectories).Length == 0,
                "Квитанции Luna неполны или подробный поток успешного запроса оставлен на диске.");
            updates.Clear();
            bookUpdates.Clear();
            RetellingResult cached;
            using (new BookLunaAccounting(bookFolder, bookMeter, true))
                cached = await QuickAbout.Run(data, book, QuickAbout.CloudIdentity, Open, default, meter: meter);
            assert(handler.Requests == 2 && cached.Text == result.Text && updates.Single().Usd == 0,
                "Повторное открытие вызвало запрос или показало расход.");
            assert(bookUpdates.Single() == new BookLunaSpend(LunaSpend.Empty, new(.00328m, 0, 0)),
                "Повторное открытие начислило расход или потеряло сумму по книге.");
        });

        await test("quick_short_result_gets_only_one_volume_correction", async () =>
        {
            var extra = Reply(1000, 900, 0) with { PlotOriginality = [], GenreAndRelated = [] };
            var fake = new Fake(Reply(820, 770, 500), extra);
            var result = await QuickAbout.Run(Path.Combine(root, "correction"), book, QuickAbout.LocalIdentity,
                _ => Task.FromResult<IThesisModel>(fake), default);
            using var payload = JsonDocument.Parse(fake.Inputs.Last());
            assert(fake.Inputs.Count == 2 && fake.Prompts.Last() == QuickAbout.SupplementPrompt && ResultReadiness.Ready(result) &&
                payload.RootElement.GetProperty("correction").GetProperty("Feedback").GetString()!.Contains("с пробелами"),
                "Повтор не получил измеренное отклонение объёма.");
        });

        await test("quick_accepts_both_ends_of_wide_volume_tolerance", async () =>
        {
            int[] sizes = [QuickAbout.MinimumCharacters, QuickAbout.MaximumCharacters];
            int framing = "Фабула".Length + "Оригинальность сюжета".Length + "Качество письма".Length + "Жанр и близкие произведения".Length + 14;
            foreach (int size in sizes)
            {
                string paragraph = new string('а', 649) + ".";
                var answer = new QuickAbout.Reply([paragraph], [paragraph], [paragraph], [new string('а', size - framing - 1951) + "."]);
                var fake = new Fake(answer);
                var result = await QuickAbout.Run(Path.Combine(root, $"wide-{size}"), book, QuickAbout.LocalIdentity,
                    _ => Task.FromResult<IThesisModel>(fake), default);
                assert(result.Actual == size && fake.Inputs.Count == 1 && ResultReadiness.Ready(result),
                    "Граница допуска вызвала повторный запрос.");
            }
        });

        await test("quick_length_error_keeps_only_completed_paragraphs", async () =>
        {
            var reply = Reply(1300, 1250, 750);
            string partial = JsonSerializer.Serialize(reply)[..^2] + ",\"Незаконченный абзац";
            var fake = new Interrupted(partial, Reply(1800, 1750, 1740));
            var result = await QuickAbout.Run(Path.Combine(root, "partial"), book, QuickAbout.LocalIdentity,
                _ => Task.FromResult<IThesisModel>(fake), default);
            assert(fake.Requests == 1 && ResultReadiness.Ready(result) && !result.Text.Contains("Незаконченный абзац"),
                "Готовые абзацы были отброшены или принят обрезанный абзац.");
        });

        await test("quick_length_error_without_originality_retries_once", async () =>
        {
            var fake = new Interrupted("""{"plot":["Завязка."],"writing":["Письмо."],"genreAndRelated":["Аналоги."],"plotOriginality":["Незаконченная оценка""",
                Reply(1300, 1250, 750));
            var result = await QuickAbout.Run(Path.Combine(root, "length-retry"), book, QuickAbout.LocalIdentity,
                _ => Task.FromResult<IThesisModel>(fake), default);
            assert(fake.Requests == 2 && fake.LastInput.Contains("Достигнут лимит ответа") && ResultReadiness.Ready(result),
                "Оборванный ответ без оценки оригинальности не получил короткого повтора.");
        });

        await test("quick_keeps_completed_paragraphs_and_drops_model_notes", async () =>
        {
            var examples = Reply(330, 350, 340);
            var sample = Reply(2250, 2050, 0) with
            {
                GenreAndRelated = [string.Join("\n\n", examples.Plot.Concat(examples.Writing).Concat(examples.GenreAndRelated)),
                    "Note: " + new string('x', 900), "Wait, I will count again."]
            };
            var fake = new Fake(sample);
            var result = await QuickAbout.Run(Path.Combine(root, "notes"), book, QuickAbout.LocalModelIdentity(QuickAbout.DefaultLocalModel),
                _ => Task.FromResult<IThesisModel>(fake), default);
            assert(fake.Inputs.Count == 1 && ResultReadiness.Ready(result) && result.Parts[0].Paragraphs.Length == 10 &&
                !result.Text.Contains("Note:"), "Заметки модели попали в обзор или вызвали лишний запрос.");
        });

        await test("quick_restores_previous_overview_and_generates_originality_on_request", async () =>
        {
            const string version = "quick-about-v3";
            const string identity = QuickAbout.LocalIdentity;
            string data = Path.Combine(root, "previous-overview");
            string bookId = ResultStore.BookId(book), fingerprint = ResultStore.Hash(book.Text);
            string path = Path.Combine(data, "books", bookId, "chunks", ResultStore.Hash(version + "|" + fingerprint),
                "retelling", ResultStore.Hash(version + "|" + identity), QuickAbout.Mode, "result.json");
            RetellingParagraph[] paragraphs = new[] { "Фабула", "Качество письма", "Жанр и близкие произведения" }
                .SelectMany(title => new[] { new RetellingParagraph(title, []) { Heading = true },
                    new RetellingParagraph(string.Concat(Enumerable.Repeat("Рассказ. ", 150)).TrimEnd(), []) }).ToArray();
            var part = new RetellingPart(QuickAbout.Mode, "", QuickAbout.Target, paragraphs, [], false);
            var previous = new RetellingResult(version, bookId, fingerprint, QuickAbout.Mode, book.Text.Length,
                QuickAbout.Target, 1, 1, true, [part], [], [], []) { IntegrityPolicy = version };
            ResultStore.Write(path, previous);
            assert(QuickAbout.Restore(data, book, identity)?.Result.Text == previous.Text &&
                QuickAbout.Volume(previous).Contains("с пробелами"), "Прежний обзор потерялся или изменил свою меру.");

            var fake = new Fake(Reply(1800, 1600, 800));
            var updated = await QuickAbout.Run(data, book, identity, _ => Task.FromResult<IThesisModel>(fake), default);
            assert(updated.Version == QuickAbout.Version && updated.Text.Contains("Оригинальность сюжета") && fake.Inputs.Count == 1 &&
                QuickAbout.Restore(data, book, identity)?.Result.Text == updated.Text &&
                ResultStore.Read<RetellingResult>(path).Text == previous.Text,
                "Обновление не создало новый обзор или перезаписало прежний.");
        });

        await test("quick_legacy_overview_stays_readable", () =>
        {
            var citation = new KinshipCitation("book", 0, 1, 1, 1, 0, 3, "abc", QuickAbout.Mode);
            var paragraph = new RetellingParagraph(string.Concat(Enumerable.Repeat("а ", 5300)).Trim(), ["s:1:0:3"]);
            var part = new RetellingPart(QuickAbout.Mode, "", 5500, [paragraph], [], false);
            var legacy = new RetellingResult("quick-about-v2", "book", "source", QuickAbout.Mode, 24000, 5500,
                1, 1, true, [part], [], [citation], []) { IntegrityPolicy = "quick-about-v2" };
            assert(ResultReadiness.Ready(legacy) && QuickAbout.Volume(legacy).Contains("без пробелов"), "Прежний обзор потерял свою меру.");
            return Task.CompletedTask;
        });
    }

    private static async Task CheckTab(string data, BookDocument book, RetellingResult result, Action<bool, string> assert)
    {
        string? old = Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", data);
        try
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    using var form = new BookSettingsForm(false);
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name, flags)!.GetValue(form)!;
                    typeof(BookSettingsForm).GetField("<LoadedBook>k__BackingField", flags)!.SetValue(form, book);
                    var tabs = Field<TabControl>("mainTabs");
                    var page = Field<TabPage>("quickAboutPage");
                    assert(tabs.TabPages.Contains(page), "В главном окне нет самостоятельной вкладки обзора.");
                    var picker = Field<ComboBox>("quickAboutProvider");
                    assert(picker.SelectedItem?.ToString()?.Contains("12B") == true && picker.Items.Count > 2,
                        "По умолчанию не выбрана локальная 12B или нет выбора моделей.");
                    picker.SelectedItem = picker.Items.Cast<object>().Single(item => item.ToString()!.Contains("E4B"));
                    tabs.SelectedTab = page;
                    var restore = (Task)typeof(BookSettingsForm).GetMethod("RestoreQuickAboutPage", flags)!.Invoke(form, null)!;
                    while (!restore.IsCompleted) { Application.DoEvents(); Thread.Sleep(5); }
                    restore.GetAwaiter().GetResult();
                    assert(Field<Button>("quickAboutStart").Enabled && Field<RichTextBox>("quickAboutText").Text == result.Text,
                        "На отдельной вкладке не открылся сохранённый обзор.");
                    var showMeter = typeof(BookSettingsForm).GetMethod("ShowQuickAboutMeter", flags)!;
                    showMeter.Invoke(form, [new QuickAbout.Meter(Percent: 0)]);
                    assert(Field<ProgressBar>("quickAboutProgress").Style == ProgressBarStyle.Marquee, "Нет индикатора ожидания.");
                    showMeter.Invoke(form, [new QuickAbout.Meter(Percent: 38)]);
                    assert(Field<ProgressBar>("quickAboutProgress").Value == 38, "Прогресс не обновлён.");
                    picker.SelectedItem = picker.Items.Cast<object>().Single(item => item.ToString()!.Contains("Luna"));
                    showMeter.Invoke(form, [new QuickAbout.Meter(Usd: .00328m)]);
                    assert(!Field<ProgressBar>("quickAboutProgress").Visible && Field<Label>("quickAboutMeter").Text.Contains("$0.003280"),
                        "На Luna неверно переключился счётчик.");
                    done.SetResult();
                }
                catch (Exception error) { done.SetException(error); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", old); }
    }

    private static QuickAbout.Reply Reply(int plot, int writing, int related, int originality = 320)
    {
        static string Text(int length) => length == 0 ? "" :
            string.Concat(Enumerable.Repeat("слово ", length / 6 + 2))[..(length - 1)].TrimEnd() + ".";
        return new([Text(plot)], [Text(originality)], [Text(writing)], [Text(related)]);
    }

    private sealed class Fake(params QuickAbout.Reply[] replies) : IThesisModel
    {
        public int Parallelism => 1;
        public List<string> Inputs { get; } = [];
        public List<string> Prompts { get; } = [];
        public Task<string> Ask(string operation, string system, string input, int output, string folder, CancellationToken token,
            IProgress<ProgressInfo>? progress = null, string? legacyUser = null)
        {
            token.ThrowIfCancellationRequested();
            var reply = replies[Inputs.Count];
            Inputs.Add(input);
            Prompts.Add(system);
            progress?.Report(new(operation, "") { OutputCharacters = 2400 });
            return Task.FromResult(JsonSerializer.Serialize(reply));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Interrupted(string partial, QuickAbout.Reply recovery) : IThesisModel
    {
        public int Parallelism => 1;
        public int Requests { get; private set; }
        public string LastInput { get; private set; } = "";

        public Task<string> Ask(string operation, string system, string input, int output, string folder, CancellationToken token,
            IProgress<ProgressInfo>? progress = null, string? legacyUser = null)
        {
            token.ThrowIfCancellationRequested();
            LastInput = input;
            if (++Requests > 1) return Task.FromResult(JsonSerializer.Serialize(recovery));
            string trace = Path.Combine(folder, "interrupted");
            ResultStore.Text(trace + ".content.txt", partial);
            throw new GenerationInterruptedException("length", trace, "Достигнут лимит ответа.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LunaFixture(params QuickAbout.Reply[] replies) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public List<string?> Reasoning { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Method == HttpMethod.Get)
                throw new InvalidOperationException("Быстрый обзор Luna не должен запрашивать каталог моделей.");
            using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Reasoning.Add(sent.RootElement.GetProperty("reasoning_effort").GetString());
            string body = JsonSerializer.Serialize(replies[Requests++]);
            string packet = JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, finish_reason = "stop", delta = new { content = body } } },
                usage = new { prompt_tokens = 10000, completion_tokens = 2000, prompt_tokens_details = new { cached_tokens = 4000 } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + packet + "\n\ndata: [DONE]\n\n")
            };
        }
    }

    public static async Task LiveLocal(string output, string source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var http = NonfictionLocalModel.CreateClient();
        string data = Path.Combine(output, "data");
        var (book, _) = BookImport.Load(data, source, false, timeout.Token);
        var catalog = await new ModelCatalog(http).LmStudio(timeout.Token);
        string model = StageModels.Resolve("@gemma4:12b", catalog.Language);
        var report = await PrintRun(output, data, book, QuickAbout.LocalModelIdentity(model),
            _ => Task.FromResult<IThesisModel>(new ThesisModelClient(http, "", model, StageModels.Defaults(), QuickAbout.AnswerTokens, null)),
            timeout.Token);
        ResultStore.Write(Path.Combine(output, "results.json"), new[] { report });
    }

    public static async Task Live(string output, string data, string key)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        string secret = File.ReadAllText(key).Trim();
        string[] ids = ["9ff1be92f82104b67fc9a3652a60ad1c66f84b62544695e7713dfe621b6b9527","9cbe17799bc8c75fc3635fa65e15c630b97f40fdcd1cb5eba3df02b91d84b35c","55e0a14d34f28c6bde314f92401039b4a71168007f4bdbb1ee4f3f773b617946","5a4d723bca37b0b5deed96b1f9945cf430cdc217c19d2234b217823063c004f6"];
        var selected = LibraryCatalog.LoadIndex(data).Books.Where(book => ids.Contains(book.Id)).OrderBy(book => book.Characters).ToArray();
        if (selected.Length != ids.Length) throw new InvalidDataException("Не найдены четыре книги эксперимента.");
        var report = new List<object>();
        foreach (var b in selected)
        {
            var book = ResultStore.Read<BookDocument>(Path.Combine(data, "books", b.Id, "book.json"));
            try
            {
                report.Add(await PrintRun(output, data, book, QuickAbout.CloudIdentity, _ => Task.FromResult<IThesisModel>(new ThesisModelClient(
                    http, secret, "openai/" + StageModels.Luna, StageModels.Defaults(), QuickAbout.AnswerTokens, null)), default));
            }
            catch (Exception error)
            {
                string message = AppLog.Redact(error.Message);
                report.Add(new { book.Title, Error = message });
                Console.WriteLine($"«{book.Title}» · {message}");
            }
            ResultStore.Write(Path.Combine(output, "results.json"), report);
        }
    }

    private static async Task<object> PrintRun(string output, string data, BookDocument book, string identity,
        Func<CancellationToken, Task<IThesisModel>> open, CancellationToken token)
    {
        int requests = 0;
        var elapsed = Stopwatch.StartNew();
        var progress = new List<int>();
        var result = await QuickAbout.Run(data, book, identity, open, token, new NonfictionWork.Progress<string>(message =>
        {
            if (message is "Пишу обзор…" or "Уточняю объём и формат…") requests++;
            Console.WriteLine(message);
        }), new NonfictionWork.Progress<QuickAbout.Meter>(update =>
        {
            if (update.Percent is int percent) progress.Add(percent);
        }));
        elapsed.Stop();
        ResultStore.Text(Path.Combine(output, result.BookId + ".txt"), result.Text);
        Console.WriteLine($"«{book.Title}» · {QuickAbout.Volume(result)} · {elapsed.Elapsed.TotalSeconds:F1} с · запросов {requests}.");
        if (progress.Count > 0) Console.WriteLine("Прогресс · " + string.Join(" → ", progress.DistinctBy(value => value / 10)) + " %.");
        var entry = LibraryCatalog.LoadIndex(data).Variants.Single(variant => variant.BookId == result.BookId &&
            variant.Mode == result.Mode && variant.Version == result.Version && variant.Stages.Any(stage =>
                $"{stage.Provider}/{stage.Model}" == identity));
        return new
        {
            book.Title, result.BookId, Seconds = elapsed.Elapsed.TotalSeconds, Characters = result.Actual, Requests = requests,
            Usd = entry.Cost?.KnownUsd, Unknown = entry.Cost?.UnknownResponses, Progress = progress,
            Result = LibraryCatalog.Resolve(data, entry.ResultFile), Package = Fb2Export.Ensure(data, entry)
        };
    }
}
