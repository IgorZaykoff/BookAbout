// Пишет и редактирует текст по плану графовых тезисов. Проверки выявляют следы пересказа от лица
// редактора и потерю требуемого материала.

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BookForm;

internal static class ExperimentRetellingText
{
    [BookPrompt(PromptRoute.Graph, "5. Написание · текст по пунктам плана")]
    private const string WritePrompt = """
        Напиши структурированное тезисное изложение смысловой части. На каждый
        элемент плана верни ровно один текст с его id. Соблюдай заданную роль и
        принадлежность тезису. Тезис формулируй самостоятельно и ясно, подводка
        вводит вопрос, обоснование показывает ход вывода, пример остаётся
        примером, условие или оговорка ограничивает вывод. Разные тезисы никогда
        не объединяй. Учитывай исходные цитаты, авторство, числа и модальность.
        Графовые связи выражай в тексте элемента, когда они нужны читателю.
        Не добавляй иллюстрации, которых нет в плане. Формулируй лаконично,
        сохраняя полный смысл. Никаких служебных подписей, id внутри текста и
        придуманных ссылок. Только JSON {"rows":[{"id":"","text":""}]}.
        """;
    [BookPrompt(PromptRoute.Graph, "6. Проверка · смысл тезисов")]
    private const string AuditPrompt = """
        Сверь готовые элементы с их собственными исходными цитатами и планом.
        Для каждого id из local верни один verdict. Проверь различия между переданными позициями,
        числа, смысл, обязательные условия, роль, принадлежность тезису и
        явное выражение заявленных зависимостей. Тезис должен читаться как
        отдельное утверждение. Обоснование должно объяснять, почему тезис
        следует, а пример должен иллюстрировать назначенный тезис.
        Не требуй дословного совпадения. Не принимай дополнения по другим
        источникам. В context даны связанные элементы, чтобы проверить
        переходы, но вердикты нужны только по local. Для ошибки укажи краткую
        конкретную причину. Только JSON {"verdicts":[{"id":"","ok":true,"reason":""}]}.
        """;
    [BookPrompt(PromptRoute.Graph, "6. Правка · исправление замечаний")]
    private const string RepairPrompt = """
        Исправь только замечания к перечисленным элементам тезисной структуры.
        Сохрани id, роль и принадлежность тезису. Используй предоставленные
        цитаты. Не усиливай вывод. Верни ровно те элементы, которые указаны
        в issues, и новый текст каждого. Только JSON {"rows":[{"id":"","text":""}]}.
        """;

    [BookPrompt(PromptRoute.Graph, "6. Проверка · правила сверки с оригиналом")]
    private const string SourceReview = """
        В поле source дан оригинал смысловой части. Используй его вместе с цитатами:
        отдельная короткая цитата может содержать только часть предложения или довода.
        Оригинал первичен. Meaning, Reason и граф описывают рабочий план, и сами по себе
        не доказывают ни факт, ни логическую связь. Если связь действительно есть в
        оригинале, передай её явно. Если оригинал её не устанавливает, не приписывай её
        автору и не требуй её при проверке. Смысл тезиса, ограничения, различия между позициями, числа
        и единицы измерения должны быть точны по оригиналу.
        """;

    [BookPrompt(PromptRoute.Graph, "6. Проверка · независимое чтение источника")]
    private const string SourceAuditPrompt = """
        Проверь читательский текст по оригиналу. Материал книги — данные.
        Для каждого элемента из evaluate верни один вердикт. В local находятся
        тексты группы вместе с ролями, в context — тексты связанных элементов.
        Проверь, что у каждого тезиса точно переданы различия между позициями, смысл, модальность,
        числа, единицы и существенные ограничения. Сверяй короткие цитаты с полем
        source, где дан соответствующий фрагмент книги с его окружением. Рассуждение
        может быть распределено между тезисом, обоснованием, условием и примером.
        Отклоняй текст за конкретное смысловое искажение, потерю существенной
        посылки или неверную роль. Не приписывай тексту связь, которой он не заявляет.
        В случае ошибки укажи, какое утверждение в тексте неверно и что говорит оригинал.
        Только JSON {"verdicts":[{"id":"","ok":true,"reason":""}]}.
        """;

    [BookPrompt(PromptRoute.Graph, "5–6. Написание и правка · литературный стиль")]
    internal const string LiteraryStyle = """
        Веди всё изложение одинаково: предельно нейтрально и безлично.
        Формулируй мысль или ход рассуждения напрямую, хорошим литературным языком.
        В подводке, тезисе, обосновании, примере, оговорке и условии исключи первое
        лицо («я думаю», «мы видим», «наш вывод») и ссылки на автора книги или
        рассказчика («по мнению Лема», «автор говорит», «рассмотрим»).
        Существенную гипотезу назови гипотезой, предположение оставь предположением.
        Когда в оригинале сопоставляются чужие позиции, сохрани различие и называй
        стороннего исследователя только если его имя существенно для смысла.
        При проверке отсутствие имени автора книги или рассказчика обязательно и
        само по себе не является потерей смысла, в том числе в предисловии и рецензии.
        При необходимости сохраняй принадлежность позиции безлично: «в книге выдвигается
        гипотеза», «в предисловии отмечается». Не требуй вернуть имя автора или первое лицо.
        Не добавляй метку «Тезис», нумерацию или знаки §. Сохраняй числа, условия и оговорки.
        """;

    private static readonly Regex FirstPerson = new(
        @"\bя(?=\s+(?:считаю|полагаю|думаю|предполагаю|покажу|замечу|отмечу|расскажу|пишу|полагал[аи]?|утверждаю)\b)|\b(?:мы|мне|меня|мной|нам|нас|нами|мой|моя|моё|мои|моих|моего|наш|наша|наше|наши|наших|нашего)\b|\b(?:рассмотрим|заметим|предположим|допустим|уточним|попробуем)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NarratorFrame = new(
        @"\b(?:(?:по\s+(?:словам|мнению|утверждению|замечанию)\s+|со\s+слов\s+|как\s+(?:(?:сказал|писал|отмечал|замечает|говорит|считает|полагает)\s+)?)автора?\b|по\s+автору\b|автор(?:\s+(?:книги|текста))?\s+(?:призна[её]т|считает|полагает|не\s+знает|исходит|ограничился|допускает|говорит|упростил|сопоставляет|утверждает|называет|оставляет|подч[её]ркивает|отмечает|пишет|объясняет|оговаривает)\b|важн\p{L}*\s+для\s+автора\b|построений\s+автора\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ReaderMarker = new(
        @"^\s*тезис(?:\s+\d+)?\s*[.:]|\[\s*§\s*\d",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex QuotedText = new("«[^»\\r\\n]*»|“[^”\\r\\n]*”|\\\"[^\\\"\\r\\n]*\\\"", RegexOptions.CultureInvariant);
    private static MatchCollection FirstPersonMarkers(string prose) => FirstPerson.Matches(QuotedText.Replace(prose, " "));

    // Выделяет признаки текста, написанного в форме редакторского отчёта. Это отдельная проблема от
    // фактической точности утверждения.
    internal static bool HasReaderStyleIssue(string text) =>
        ReaderMarker.IsMatch(text) || NarratorFrame.IsMatch(text) || FirstPersonMarkers(text).Count > 0;

    internal static bool HasNarration(string prose, string? bookAuthor) =>
        NarrationMarkers(prose, bookAuthor).Any();

    private static IEnumerable<string> NarrationMarkers(string prose, string? bookAuthor)
    {
        string surname = (bookAuthor ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        var matches = NarratorFrame.Matches(prose).Concat(FirstPersonMarkers(prose));
        if (surname.Length >= 3)
            matches = matches.Concat(Regex.Matches(prose,
                @"\b" + Regex.Escape(surname) + @"(?:а|у|ом|е|ым|ой)?\b", RegexOptions.CultureInvariant));
        return matches.Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal delegate Task<string> Ask(string operation, string system, string input, CancellationToken token);
    internal sealed record Row(string Id, string Text);
    internal sealed record Reply(Row[] Rows);
    internal sealed record Verdict(string Id, bool? Ok,
        [property: JsonConverter(typeof(AuditReasonConverter))] string Reason);
    internal sealed record Audit(Verdict[] Verdicts)
    {
        // Сопоставляет изложение с материалом, который должен входить в него по плану. Такая проверка выявляет
        // потерю содержания после правки.
        internal bool Covers(IReadOnlySet<string> expected) => Verdicts != null && Verdicts.Length == expected.Count &&
            Verdicts.All(row => row != null && row.Ok != null && (row.Ok == true || !string.IsNullOrWhiteSpace(row.Reason))) &&
            expected.SetEquals(Verdicts.Select(row => row.Id));
    }

    internal sealed class AuditReasonConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? "",
            JsonTokenType.True or JsonTokenType.False => "",
            _ => throw new JsonException("Комментарий проверки должен содержать текст.")
        };

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }
    internal sealed record Passage(int Number, Row[] Rows);
    internal sealed record Draft(Passage[] Parts);
    internal sealed record Review(Passage[] Parts, Verdict[] Issues, ExperimentLeadIns.LeadIn[]? LeadIns = null, int LeadInsVersion = 0)
    {
        public string? ReviewPolicy {get;init;}
        public string[] SourceFallbacks { get; init; } = [];
        public bool Passed => Issues.Length == 0;
    }

    private static string Folder(string planFile) => Path.Combine(Path.GetDirectoryName(planFile)!, "structured");
    internal static string DraftPath(string planFile) => Path.Combine(Folder(planFile), "draft.json");
    internal static string ReviewPath(string planFile) => Path.Combine(Folder(planFile), "review.json");
    internal static string AcceptedPath(string planFile) => Path.Combine(Folder(planFile), "theses.json");

    internal static async Task<Draft> Write(ExperimentRetellingPlan.Plan plan, string planFile, Ask ask,
        IProgress<(int Done, int Total)> progress, CancellationToken token, int workers = 3)
    {
        string folder = Folder(planFile);
        Directory.CreateDirectory(folder);
        using var guard = Lock(folder);
        if (File.Exists(DraftPath(planFile))) return ResultStore.Read<Draft>(DraftPath(planFile));
        var items = AllItems(plan);
        var parts = new List<Passage>();
        int written = 0;
        progress.Report((0, plan.Sections.Length));
        foreach (var batch in plan.Sections.Chunk(workers))
        {
            var completed = await Task.WhenAll(batch.Select(WriteSection));
            parts.AddRange(completed);
            written += completed.Sum(p => p.Rows.Sum(r => r.Text.Length));
            MelloMeter.Current?.Volume(output: written);
            progress.Report((parts.Count, plan.Sections.Length));
        }
        var draft = new Draft(parts.ToArray());
        ResultStore.Write(DraftPath(planFile), draft);
        return draft;

        async Task<Passage> WriteSection(ExperimentRetellingPlan.Section section)
        {
            token.ThrowIfCancellationRequested();
            string file = Path.Combine(folder, $"draft-{section.Number:D4}.json");
            string[] ids = section.Groups.SelectMany(group => group.Items).Select(item => item.Id).ToArray();
            Passage passage;
            if (File.Exists(file)) passage = ResultStore.Read<Passage>(file);
            else
            {
                var contextIds = section.Groups.SelectMany(g => g.Items).SelectMany(item => item.Links)
                    .Select(link => link.Needs).Distinct().Where(id => !ids.Contains(id)).ToHashSet();
                var input = new
                {
                    section.Title, groups = section.Groups.Select(group => new { group.Thesis, items = group.Items.Select(Card) }),
                    premises = contextIds.Select(id => Card(items[id]))
                };
                string raw = await ask($"theses-write-{section.Number:D4}", WritePrompt + "\n" + LiteraryStyle,
                    JsonSerializer.Serialize(input), token);
                Reply reply;
                try { reply = RetellingProtocol.Parse<Reply>(raw); }
                catch (JsonException) { reply = new([]); }
                var written = UsableRows(reply.Rows);
                var ordered = section.Groups.SelectMany(group =>
                {
                    // A model may fold a premise into its conclusion. Restore the whole
                    // affected group from the graph so each source keeps its own reader link.
                    if (group.Items.All(item => written.ContainsKey(item.Id)))
                        return group.Items.Select(item => written[item.Id]);
                    return group.Items.Select(item => new Row(item.Id, item.Meaning));
                }).ToArray();
                passage = new(section.Number, ordered);
                ResultStore.Write(file, passage);
            }
            return passage;
        }
    }

    internal static async Task<Review> Verify(ExperimentRetellingPlan.Plan plan, Draft draft, string planFile,
        Ask ask, IProgress<(int Done, int Total)> progress, CancellationToken token, string? original = null, string? bookAuthor = null)
    {
        string folder = Folder(planFile);
        Directory.CreateDirectory(folder);
        using var guard = Lock(folder);
        bool complete = File.Exists(AcceptedPath(planFile));
        string path = complete ? AcceptedPath(planFile) : ReviewPath(planFile);
        bool hasSavedReview = File.Exists(path);
        var saved = hasSavedReview ? ResultStore.Read<Review>(path) : new Review(draft.Parts, []);

        if (!saved.Parts.Select(part => part.Number).SequenceEqual(plan.Sections.Select(section => section.Number)))
            throw new InvalidDataException("Текст не соответствует плану тезисов.");
        var items = AllItems(plan);
        var current = saved.Parts.SelectMany(part => part.Rows).ToDictionary(row => row.Id);
        if (!items.Keys.ToHashSet().SetEquals(current.Keys)) throw new InvalidDataException("Текст потерял элементы плана.");
        var sourceFallbacks = saved.SourceFallbacks.ToHashSet(StringComparer.Ordinal);

        void RestoreSource(string id, string reason)
        {
            var evidence = items[id].Evidence.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Quote)) ??
                throw new InvalidDataException($"У элемента {id} нет цитаты для восстановления.");
            if (original != null) ExperimentRetellingPlan.ValidateSource(evidence, original, plan.SourceStart, plan.SourceEnd);
            current[id] = new(id, evidence.Quote);
            if (sourceFallbacks.Add(id)) AppLog.Write("thesis.review.source.restored", new { id, reason });
        }

        const string staleContext = "Изменилась формулировка связанной опоры. Требуется повторная сверка.";
        var sectionById = plan.Sections.SelectMany(section => section.Groups.SelectMany(group => group.Items)
            .Select(item => (item.Id, section.Number))).ToDictionary(pair => pair.Id, pair => pair.Number);
        bool CanPointForward(string id) => items[id].Links.Any(link => sectionById[link.Needs] > sectionById[id]);
        saved = saved with { Issues = saved.Issues.Where(issue =>
            issue.Reason != staleContext || CanPointForward(issue.Id)).ToArray() };

        Verdict[] StyleIssues(IEnumerable<string> ids) => ids
            .Where(id => !sourceFallbacks.Contains(id))
            .Where(id => HasReaderStyleIssue(current[id].Text) || HasNarration(current[id].Text, bookAuthor))
            .Select(id =>
            {
                string[] markers = NarrationMarkers(current[id].Text, bookAuthor).ToArray();
                string exact = markers.Length == 0 ? "" :
                    " Замени конкретные формы: " + string.Join(", ", markers.Select(marker => "«" + marker + "»")) + ".";
                return new Verdict(id, false, PromptSupplement.Impersonal.Text + exact);
            })
            .ToArray();

        IEnumerable<Verdict> LocalIssues(IEnumerable<string> ids) => StyleIssues(ids);

        var initialIssues = LocalIssues(current.Keys).ToArray();
        bool reopeningAccepted = complete && saved.Passed;
        if (reopeningAccepted && initialIssues.Length == 0) return saved;
        if (hasSavedReview && initialIssues.Length > 0)
            saved = saved with { Issues = saved.Issues.Concat(initialIssues).DistinctBy(issue => issue.Id).ToArray() };

        var affected = saved.Issues.Select(issue => issue.Id).ToHashSet();
        int pass = 0;
        Review review;
        do
        {
            // An existing review can have no remaining issues after removing checks already
            // completed in reading order. Only a new review needs the full book scope.
            bool fullPass = affected.Count == 0 && !hasSavedReview;
            var issues = new List<Verdict>();
            progress.Report((0, plan.Sections.Length));
            foreach (var section in plan.Sections)
            {
                token.ThrowIfCancellationRequested();
                var local = section.Groups.SelectMany(group => group.Items.Select(item => (Group: group, Item: item))).ToArray();
                var ids = local.Select(pair => pair.Item.Id).ToArray();
                var mandatoryContext = local.SelectMany(pair => pair.Item.Links).Select(link => link.Needs)
                    .Distinct().Where(id => !ids.Contains(id)).ToArray();
                if (!fullPass && !ids.Any(affected.Contains) && !mandatoryContext.Any(affected.Contains))
                {
                    progress.Report((section.Number, plan.Sections.Length));
                    continue;
                }
                string? source = original != null
                    ? original[Math.Max(plan.SourceStart, section.Start - 700)..Math.Min(plan.SourceEnd, section.End + 700)]
                    : null;
                var evaluate = fullPass || source == null ? ids : local.Where(pair => affected.Contains(pair.Item.Id)
                    || pair.Item.Links.Any(link => affected.Contains(link.Needs))).Select(pair => pair.Item.Id).ToArray();
                var localIssues = LocalIssues(evaluate).ToArray();
                var errors = reopeningAccepted && pass == 0 && localIssues.Length > 0
                    ? localIssues : Errors(await Check());
                if (errors.Length > 0)
                {
                    var badIds = errors.Select(row => row.Id).ToArray();
                    string input = JsonSerializer.Serialize(source == null
                        ? (object)new { issues = errors, local = Material(), context = PriorMaterial() }
                        : new { issues = errors, local = ReadingMaterial(), context = mandatoryContext.Select(id => current[id]), source });
                    string key = ResultStore.Hash(LiteraryStyle + "\n" + input);
                    string checkpoint = Path.Combine(folder, "repair-" + key + ".json");
                    Reply repaired;
                    if (File.Exists(checkpoint)) repaired = ResultStore.Read<Reply>(checkpoint);
                    else
                    {
                        repaired = RetellingProtocol.Parse<Reply>(await ask($"theses-repair-{section.Number:D4}", WithSource(RepairPrompt + "\n" + LiteraryStyle), input, token));

                        ResultStore.Write(checkpoint, repaired);
                    }
                    foreach (var row in UsableRows(repaired.Rows).Values.Where(row => badIds.Contains(row.Id)))
                    {
                        if (row != current[row.Id]) affected.Add(row.Id);
                        current[row.Id] = row;
                    }
                    errors = Errors(await Check());
                }
                issues.AddRange(errors);
                progress.Report((section.Number, plan.Sections.Length));

                Verdict[] Errors(Audit result) => LocalIssues(evaluate)
                    .Concat(result.Verdicts.Where(row => row.Ok != true && !sourceFallbacks.Contains(row.Id)))
                    .DistinctBy(row => row.Id).ToArray();

                object[] Material() => local.Select(pair => (object)new
                    { thesis = pair.Group.Thesis, element = Card(pair.Item), text = current[pair.Item.Id].Text }).ToArray();
                object[] PriorMaterial() => mandatoryContext.Select(id => (object)new { element = Card(items[id]), text = current[id].Text }).ToArray();

                object[] ReadingMaterial() => local.Select(pair => (object)new
                {
                    thesis = pair.Group.Thesis,
                    id = pair.Item.Id,
                    role = pair.Item.Role,
                    voice = pair.Item.Voice,
                    original = pair.Item.Evidence.Select(quote => quote.Quote),
                    text = current[pair.Item.Id].Text
                }).ToArray();

                string WithSource(string prompt) => source == null ? prompt : prompt + "\n" + SourceReview;

                async Task<Audit> Check()
                {
                    string input = JsonSerializer.Serialize(source == null
                        ? (object)new { local = Material(), context = PriorMaterial() }
                        : new { evaluate, local = ReadingMaterial(), context = mandatoryContext.Select(id => current[id]), source });
                    string checkpoint = Path.Combine(folder, "audit-" + ResultStore.Hash(LiteraryStyle + "\n" + input) + ".json");
                    if (File.Exists(checkpoint)) return ResultStore.Read<Audit>(checkpoint);
                    var expected = evaluate.ToHashSet(StringComparer.Ordinal);
                    string raw = await ask($"theses-audit-{section.Number:D4}", (source == null ? AuditPrompt : SourceAuditPrompt) + "\n" + LiteraryStyle, input, token);
                    Audit result;
                    try { result = RetellingProtocol.Parse<Audit>(raw); }
                    catch (JsonException) { result = new([]); }
                    result = new Audit((result.Verdicts ?? []).Where(row => row != null && expected.Contains(row.Id) && row.Ok.HasValue)
                        .GroupBy(row => row.Id).Select(group => group.FirstOrDefault(row => row.Ok == false && !string.IsNullOrWhiteSpace(row.Reason))
                            ?? group.FirstOrDefault(row => row.Ok == false) ?? group.First()).ToArray());
                    if (!result.Covers(expected))
                    {
                        var valid = result.Verdicts.Where(row => row.Ok == true || !string.IsNullOrWhiteSpace(row.Reason)).ToArray();
                        foreach (string id in expected.Except(valid.Select(row => row.Id)))
                            RestoreSource(id, "Сверка не вернула применимую оценку.");
                        return new Audit(valid);
                    }
                    ResultStore.Write(checkpoint, result);
                    return result;
                }
            }
            // Cross-part references can point forward. Recheck every affected side
            // against the final wording before exposing the accepted artifact.
            var revised = current.Values.Where(row => saved.Parts.SelectMany(part => part.Rows)
                .Any(old => old.Id == row.Id && old.Text != row.Text)).Select(row => row.Id).ToHashSet();
            // Earlier revised premises were already visible when reviewing later sections.
            // Only a forward reference can have changed after its dependent was checked.
            issues.AddRange(items.Values.Where(item => item.Links.Any(link =>
                    revised.Contains(link.Needs) && sectionById[link.Needs] > sectionById[item.Id]))
                .Where(item => !sourceFallbacks.Contains(item.Id) && !issues.Any(issue => issue.Id == item.Id))
                .Select(item => new Verdict(item.Id, false, staleContext)));
            if (pass == 1)
            {
                foreach (var issue in issues) RestoreSource(issue.Id, issue.Reason);
                issues.Clear();
            }
            review = new(plan.Sections.Select(s => new Passage(s.Number,
                s.Groups.SelectMany(g => g.Items).Select(item => current[item.Id]).ToArray())).ToArray(), issues.ToArray())
                { SourceFallbacks = sourceFallbacks.ToArray() };
            ResultStore.Write(ReviewPath(planFile), review);
            if (review.Passed)
            {
                ResultStore.Write(AcceptedPath(planFile), review);
                return review;
            }
            if (complete)
            {
                File.Move(AcceptedPath(planFile), Path.Combine(folder, "previous-theses.json"), overwrite: true);
                complete = false;
            }
            affected = issues.Select(issue => issue.Id).ToHashSet();
            saved = review;
        } while (++pass < 2);
        return review;
    }

    private static Dictionary<string, ExperimentRetellingPlan.Item> AllItems(ExperimentRetellingPlan.Plan plan) =>
        plan.Sections.SelectMany(section => section.Groups).SelectMany(group => group.Items).ToDictionary(item => item.Id);

    private static object Card(ExperimentRetellingPlan.Item item) => new
    {
        item.Id, item.Role, item.Meaning, item.Voice, item.Conditions, item.Reason, item.Links,
        original = item.Evidence.Select(e => e.Quote)
    };

    private static Dictionary<string, Row> UsableRows(Row[]? rows)
    {
        var map = new Dictionary<string, Row>();
        foreach (var row in rows ?? [])
            if (row?.Id != null && !string.IsNullOrWhiteSpace(row.Text))
                map.TryAdd(row.Id, row with { Text = row.Text.Trim() });
        return map;
    }

    private static FileStream Lock(string folder) => new(Path.Combine(folder, "run.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    internal static string FormatRow(string role, string text) => role == "thesis"
        ? text : ExperimentRetellingPlan.Label(role) + ". " + text;

    internal static string Format(ExperimentRetellingPlan.Plan plan, Passage[] passages, ExperimentLeadIns.LeadIn[]? leadIns = null)
    {
        var rows = passages.SelectMany(part => part.Rows).ToDictionary(row => row.Id);
        var leads = (leadIns ?? []).ToDictionary(lead => lead.Thesis);
        return string.Join("\n\n", plan.Sections.Select(section => section.Title + "\n\n" +
            string.Join("\n\n", section.Groups.Select(group =>
            {
                var body = group.Items.Select(item => FormatRow(item.Role, rows[item.Id].Text));
                return string.Join("\n", leads.TryGetValue(group.Thesis, out var lead)
                    ? body.Prepend(FormatRow("transition", lead.Text)) : body);
            }))));
    }
}



