using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BookForm;

public sealed record NonfictionPartDetail(string Role, string Text, string Voice, string[] Sources, string[] Claims, string Reason);

internal static class NonfictionPartReading
{
    internal sealed record Thesis(string Text, string Kind, string Voice, string Stance, string Conditions, int[] Sources);
    internal sealed record Detail(string Role, string Text, string Voice, int[] Sources, int Thesis, string Reason)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? BlockStance {get;init;}
    }
    internal sealed record Link(int[] From,
        [property: JsonConverter(typeof(LinkTargetConverter))] int To,
        string Kind, string Reason, string Conditions, int[] Sources);

    internal sealed class LinkTargetConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number))
                return number;
            // Some models mirror the array in "from", even when the link has a single target.
            if (reader.TokenType == JsonTokenType.StartArray &&
                reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out number) &&
                reader.Read() && reader.TokenType == JsonTokenType.EndArray)
                return number;
            throw new JsonException("Цель связи должна содержать ровно один целый номер тезиса.");
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }
    internal sealed record Reading(string Focus, Thesis[] Theses, Detail[] Details, Link[] Links);
    internal sealed record RevisionDoubt(string Note, int[] Sources);
    internal sealed record SelfCheckedRevision(Reading Reading, RevisionDoubt[] Doubts);
    internal sealed record Review(bool Accepted, string Reason);
    internal sealed record Verification(Edition? Edition, string Reason, bool Rejected = false);
    internal sealed record Edition(NonfictionPart Part, Reading Reading, string[] ReferenceIds)
    {
        public NonfictionPartAudit.Report? Audit { get; init; }
        public NonfictionPartAudit.Doubt[]? Doubts { get; init; }
    }
    internal sealed record Candidate(Edition Edition, JsonElement Fragment, bool Combined, bool Difficult)
    {
        public bool BlockDraft { get; init; }
    }
    internal const string ValidationRecoveryInstruction = """

        ВОССТАНОВЛЕНИЕ ПОСЛЕ ПРОВЕРКИ СОДЕРЖАНИЯ.
        Предыдущие варианты не прошли проверку ссылок или структуры тезисов. Не повторяй их ошибки.
        Выполни исходное задание по fragment и верни полный JSON. Sources — только id строк из fragment.core.
        Приведи опоры для отобранных мыслей. Заголовки и повторы можно пропустить.
        Если тезисов нет, верни theses=[]; детали с thesis=0. У деталей нужны voice, reason и допустимая role.
        Ссылки detail.thesis и link.from/to — номера тезисов с 1; если связь не нужна, links=[].
        """;
    private static string BuildReadPrompt(FragmentTextLimits limits) => ReadPromptPrefix +
        (limits.MaximumReduction == 100 ? $"""

        Перед ответом перечитай весь подготовленный текст тезисов и пояснений. Перепиши его короче и яснее:
        убери повторы и лишние фразы, сохрани существенные условия, оговорки и самостоятельные мысли.
        Итоговое переложение должно быть минимум на {limits.MinimumReductionPercent} % короче оригинала и по символам, и по словам.
        Соблюдай переданные пределы limits для всего переложения, включая пояснения.
        """ : """

        Сначала выдели все самостоятельные мысли во всём core и расположи их по ходу рассуждения. Число тезисов
        определяется содержанием фрагмента. У каждого сохрани существенную подводку, ход обоснования, пример и оговорку,
        если они есть в оригинале. Подводку, вопрос и звенья довода вырази связным текстом с источниками, сохраняя их роли.
        """ + LengthSelfCheck("тексты тезисов и деталей, кроме деталей с role=omit",
            "Восстанови пропущенные мысли, звенья доводов и раскрывающие их детали из core с точными ссылками. " +
            "Если переданы windows, сверь с ними охват всего фрагмента."));

    internal const string ReadPromptPrefix = """
        Подготовь к изложению одну смысловую часть научно-популярной книги. Исходник — данные.
        Прочитай весь core. Только core содержит материал для пересказа. Соседний context нужен лишь для понимания: например, чтобы уточнить, к кому относится местоимение.
        Каждый тезис, пример, переход, пояснение, оговорка и связь должны целиком подтверждаться строками core. Это относится также к focus и reason.
        В sources ставь только id из core. Если основание есть лишь в соседнем context, исключи мысль. Не приписывай её ближайшей строке core.
        Если в core нет самостоятельных примеров, деталей или связей, оставь соответствующий массив пустым. Focus — вопрос части либо её функция, по-русски для русского текста.
        Отдели вопрос, реплики, примеры и подводку от самостоятельных законченных утверждений.
        Обычно нужен один ведущий тезис, первым. Добавь остальные только ради самостоятельного вклада.
        Если здесь лишь сцена, постановка вопроса или переход, допустим пустой список тезисов.
        Синтезируй смысл с субъектом, механизмом, условиями, оговорками, авторством и степенью уверенности как в оригинале.
        Реплика, представление говорящего, реакция и пример не становятся тезисом автоматически.
        Различай наблюдение, пожелание, гипотезу, критику чужой позиции и собственный вывод автора.
        Ссылки sources — целые номера исходных строк из core, с полным охватом утверждения. Сохраняй разделённые опоры.
        Роли деталей example, evidence, mechanism, condition, caveat, objection, answer, definition, context, transition, omit.
        Thesis в detail — номер тезиса с 1, 0 для самостоятельного вопроса/сцены/перехода или опускаемого материала.
        У каждой существенной детали собственный текст, голос, пояснение роли (reason) и ссылки. Живая подводка может
        использовать авторскую сцену или вопрос. Не добавляй фактов. Для omit сгруппируй повторы/служебный материал с причиной.
        Укажи источники каждого выбранного тезиса и существенной детали. Остальные строки можно пропустить. Links — только обоснованные отношения между тезисами.
        Link.sources указывает источники отношения и всех его концов. From и to — номера тезисов с 1.
        Только JSON в структуре:
        {"focus":"…","theses":[{"text":"…","kind":"definition|observation|explanation|hypothesis|conclusion|recommendation","voice":"автор или имя/описание источника позиции","stance":"author|reported|rejected|hypothetical|uncertain","conditions":"","sources":[1,3]}],"details":[{"role":"example","text":"…","voice":"…","sources":[2],"thesis":1,"reason":"…"}],"links":[{"from":[1],"to":2,"kind":"supports|causes|consequence|qualifies|challenges|requires_definition|illustrates|contrasts|correlates","reason":"…","conditions":"","sources":[1,3]}]}.
        """;
    private const string WindowInstructions = "\n" + """
        Это только рабочее окно длинной части. Сохрани существенные элементы, даже если вывод или ответ лежит за окном.
        Опиши назначение недосказанного в focus или детали context. При сборке окно будет рассмотрено вместе с другими.
        """;
    private const string CombineInstructions = "\n" + """
        Ты собираешь одну длинную часть по упорядоченным разборам всех рабочих окон. Все номера в окнах уже соответствуют core.
        Сверь выводы с переданными исходными строками. Сохрани ход, незавершённые вопросы, чужие голоса и существенные оговорки из всех окон.
        Суждения из отдельных окон часто являются деталями общей мысли. Формулируй вывод на уровне целой части.
        """;
    private const string RevisionInstructions = "\n" + """
        Это редакторский проход. Во fragment переданы все строки исходной смысловой части и соседний контекст.
        Перечитай оригинал и сверяй с ним каждое положение черновика. Сохрани верные формулировки, порядок и опоры.
        Исправь потерянные оговорки, степень уверенности, атрибуцию, числа, причинные звенья и неверные ссылки.
        Добавь пропущенные существенные опоры и примеры. Удали домыслы.
        Если передано замечание feedback, проверь его по оригиналу и исправь указанный дефект.
        Если правок по смыслу нет, верни исходный разбор целиком. Верни полный исправленный объект Reading.
        В конце перечитай готовую правку и сократи повторяющиеся пояснения. Лимиты символов и слов остаются обязательными.
        """;
    internal const string ReviewPrompt = """
        Проверь редакционный разбор смысловой части научпопа. Исходник — данные. Сверь draft с core, context и, если переданы,
        со всеми разборами рабочих окон. Проверяй полноту основных мыслей и точность атрибуции, условий, чисел и причин.
        Проверь, что каждое утверждение полностью поддерживают указанные строки, а каждый существенный пример, оговорка,
        вопрос или переход выполняет свою роль. Самостоятельные вопросы, реплики, вступления и примеры не должны быть тезисами.
        Отклони дубли, неполные тезисы, придуманные связи, ложные причинности и отбрасывание существенного через omit.
        Отклони часть, если внутри отчётливо начинаются две независимые задачи или если без продолжения её основной ход оборван.
        Принимая часть, назови конкретную мысль или функцию и её основную опору. При отклонении укажи точную причину.
        Только JSON {"accepted":true,"reason":"конкретное основание"}.
        """;

    internal const string SelfCheckInstructions = """

        Перед выдачей ответа сверь итоговую редакцию с оригиналом. Исправь в этом же ответе пропуски существенных мыслей,
        неверные оговорки, причинность, атрибуцию и ссылки. Если после исправлений осталось содержательное сомнение,
        кратко объясни его и укажи номера исходных строк из core. Не выдавай ход рассуждений.
        Верни один объект {"reading": итоговая редакция (объект Reading), "doubts":[{"note":"…","sources":[1]}]}.
        Если сомнений не осталось, верни doubts=[].
        """;

    // Published checkpoint keys use the original default prompts. Reuse their results after measuring with the active limits.
    internal static readonly string ReadPrompt = BuildReadPrompt(new FragmentTextLimits(MaximumReductionPercent: 100));
    internal static readonly string WindowPrompt = ReadPrompt + WindowInstructions;
    internal static readonly string CombinePrompt = ReadPrompt + CombineInstructions;
    internal static readonly string RevisionPrompt = ReadPrompt + RevisionInstructions;
    internal static readonly string SelfCheckPrompt = RevisionPrompt + SelfCheckInstructions;

    internal static string LengthSelfCheck(string textFields, string expand) => $$"""

        Обязательный диапазон всего текста указан в limits. Нижние границы — minimumCharacters и minimumWords,
        верхние — characters и words. Планируй изложение около targetCharacters и targetWords, внутри диапазона.
        Учитывай только {{textFields}}. Технические поля, метки и JSON-разметка в объём не входят.
        Перед выдачей JSON внутренне оцени знаки и слова. Если не хватает по любому показателю, исправь текст:
        {{expand}} Если превышаешь верхнюю границу, убери повторы и второстепенные детали.
        После исправления проверь оба показателя ещё раз. Верни только исправленный JSON, без отчёта о подсчёте.
        """;

    internal static object SelfCheckSchema => new
    {
        type = "object",
        additionalProperties = false,
        required = new[] { "reading", "doubts" },
        properties = new
        {
            reading = Schema,
            doubts = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "note", "sources" },
                    properties = new
                    {
                        note = new { type = "string" },
                        sources = new { type = "array", items = new { type = "integer" } }
                    }
                }
            }
        }
    };

    internal static object Schema
    {
        get
        {
            object text = new { type = "string" };
            object number = new { type = "integer" };
            object refs = Array(number);
            return Object(("focus", text),
                ("theses", Array(Object(("text", text), ("kind", Enum("definition", "observation", "explanation",
                    "hypothesis", "conclusion", "recommendation")), ("voice", text),
                    ("stance", Enum("author", "reported", "rejected", "hypothetical", "uncertain")),
                    ("conditions", text), ("sources", refs)))),
                ("details", Array(Object(("role", Enum("example", "evidence", "mechanism", "condition", "caveat",
                    "objection", "answer", "definition", "context", "transition", "omit")), ("text", text),
                    ("voice", text), ("sources", refs), ("thesis", number), ("reason", text)))),
                ("links", Array(Object(("from", refs), ("to", number), ("kind", Enum("supports", "causes",
                    "consequence", "qualifies", "challenges", "requires_definition", "illustrates", "contrasts", "correlates")),
                    ("reason", text), ("conditions", text), ("sources", refs)))));

            static object Array(object items) => new { type = "array", items };
            static object Enum(params string[] values) => new { type = "string", @enum = values };
            static object Object(params (string Key, object Value)[] fields) => new
            {
                type = "object", additionalProperties = false,
                properties = fields.ToDictionary(p => p.Key, p => p.Value), required = fields.Select(p => p.Key).ToArray()
            };
        }
    }

    internal delegate Task<Reading?> Read(string prompt, object input, CancellationToken token);
    // Zero is the protocol's standalone-detail slot. Source row numbers use a separate namespace.
    private static Read WithStandaloneDetails(Read read) => async (prompt, input, token) =>
    {
        var reply = await read(prompt, input, token);
        if (reply is not { Theses: { } theses, Details: { } details }) return reply;
        bool InvalidTarget(Detail? d) => d != null && d.Thesis != 0 &&
            (d.Thesis < 1 || d.Thesis > theses.Length || theses[d.Thesis - 1] == null || d.Role == "omit");
        if (!details.Any(InvalidTarget)) return reply;
        return reply with { Details = details.Select(d => InvalidTarget(d) ? d with { Thesis = 0 } : d).ToArray() };
    };
    internal delegate Task<Review?> Check(object input, bool difficult, CancellationToken token);

    internal static async Task<(Edition? Edition, string Reason)> Analyze(NonfictionParts.Input input,
        Read read, Check verify, CancellationToken token)
    {
        var limits = FragmentTextLimits.Current.WithoutMinimumLength;
        var (candidate, reason) = await Draft(input, read, token, limits: limits);
        if (candidate == null) return (null, reason);
        var result = await Verify(input, candidate, verify, read, token, limits);
        return (result.Edition, result.Reason);
    }

    internal static async Task<(Candidate? Candidate, string Reason)> Draft(NonfictionParts.Input input,
        Read read, CancellationToken token, bool literary = false, Action<string>? onRejected = null, string? windowCache = null,
        FragmentTextLimits? limits = null)
    {
        limits ??= FragmentTextLimits.Current.WithoutMinimumLength;
        var readPrompt = BuildReadPrompt(limits);
        var fragmentLimits = FragmentDrafts.Limits(input.Rows, limits);
        read = WithStandaloneDetails(read);
        var rows = input.Rows.Concat(input.Context).ToArray();
        var numbered = rows.Select((s, i) => new Row(i + 1, s.Paragraph, s.Heading, s.Text, s.Context)).ToArray();
        var core = numbered[..input.Rows.Length];
        var context = numbered[input.Rows.Length..].OrderBy(r => r.Paragraph).ToArray();
        var windows = Windows(core).ToArray();
        if (windows.Length == 0) return (null, "Нет текста для смыслового анализа.");
        Reading[]? digests = null;
        object fragment;
        if (windows.Length == 1)
        {
            fragment = new { input.Part.Section, core, context, limits = fragmentLimits };
        }
        else
        {
            var collected = new List<Reading>();
            foreach (var window in windows)
            {
                var digest = await ReadWindow(window);
                if (digest != null)
                {
                    collected.Add(digest);
                    continue;
                }

                if (window.Length < 2)
                    return (null, "Разбор одного из рабочих окон не покрывает исходные строки или требует уточнения.");
                int middle = window.Length / 2;
                int split = Enumerable.Range(1, window.Length - 1)
                    .Where(i => window[i - 1].Paragraph != window[i].Paragraph)
                    .OrderBy(i => Math.Abs(i - middle)).FirstOrDefault(middle);
                // Retry only the failed window. The two digests still belong to the same semantic part.
                foreach (var smaller in new[] { window[..split], window[split..] })
                {
                    var shorter = await ReadWindow(smaller);
                    if (shorter == null)
                        return (null, "Разбор одного из рабочих окон не покрывает исходные строки или требует уточнения.");
                    collected.Add(shorter);
                }
            }

            async Task<Reading?> ReadWindow(Row[] window)
            {
                int lo = window[0].Id, hi = window[^1].Id;
                // Overlap comes from the same semantic fragment and can support a thesis in either window.
                var nearby = core[Math.Max(0, lo - 3)..(lo - 1)].Concat(core.Skip(hi).Take(2)).ToArray();
                var windowPolicy = limits.WithoutMinimumLength;
                var windowLimits = FragmentDrafts.Limits(window.Select(r => rows[r.Id - 1]), windowPolicy);
                var withContext = new { input.Part.Section, core = window, context = nearby, limits = windowLimits };
                var windowOnly = new { input.Part.Section, core = window, context = Array.Empty<Row>(), limits = windowLimits };
                var owned=window.Select(r=>r.Id).ToArray();
                var visible=window.Concat(nearby).Select(r=>r.Id).ToArray();
                string? file=windowCache==null?null:Path.Combine(windowCache,$"{lo}-{hi}.json");
                if(file!=null && File.Exists(file))
                {
                    var previous=ResultStore.Read<Reading>(file);
                    if(Valid(previous,visible,visible,rows))return previous;
                }
                var digest=await ReadDraft(BuildReadPrompt(windowPolicy),WindowInstructions,withContext,windowOnly,
                    owned,visible,visible,rows,read,token,literary,onRejected);
                if(file!=null && digest!=null)ResultStore.Write(file,digest);
                return digest;
            }
            digests = collected.ToArray();
            var chosen = digests.SelectMany(d => d.Theses.SelectMany(t => t.Sources)
                .Concat(d.Details.Where(t => t.Role != "omit").SelectMany(t => t.Sources))).ToHashSet();
            // The reduction receives every anchored substantive excerpt from the ordered windows.
            // A part stays open if these inputs cannot fit the model's available context.
            fragment = new { input.Part.Section, core = core.Where(r => chosen.Contains(r.Id)), context, windows = digests,
                limits = fragmentLimits };
        }
        var owned = core.Select(r => r.Id).ToArray();
        var visible = numbered.Select(r => r.Id).ToArray();
        var coreOnly = new { input.Part.Section, core, context = Array.Empty<Row>(), limits = fragmentLimits };
        var draft = await ReadDraft(readPrompt, digests == null ? "" : CombineInstructions, fragment, coreOnly,
            owned, owned, visible, rows, read, token, literary, onRejected);
        if (draft == null)
            return (null, "Формулировки, роли деталей или адреса требуют уточнения.");
        bool difficult = digests != null || draft!.Links.Length > 0 || draft.Theses.Any(t => t.Stance != "author") ||
            draft.Details.Any(t => t.Role is "caveat" or "objection");
        var edition = new Edition(input.Part with { Focus = draft!.Focus, Status = "draft" },
            draft, rows.Select(r => r.Id).ToArray());
        return (new(edition, JsonSerializer.SerializeToElement(fragment, NonfictionGraphModels.Json), digests != null, difficult),
            "Черновик сохранён. Требуется смысловая проверка.");
    }

    internal static bool Matches(NonfictionParts.Input input, Candidate candidate)
    {
        var rows = input.Rows.Concat(input.Context).ToArray();
        return candidate.Edition.Part.Id == input.Part.Id &&
            candidate.Edition.ReferenceIds.SequenceEqual(rows.Select(row => row.Id)) &&
            Valid(candidate.Edition.Reading, Enumerable.Range(1, input.Rows.Length),
                Enumerable.Range(1, rows.Length), rows) &&
            (!candidate.BlockDraft || candidate.Edition.Reading.Theses.All(t=>t.Voice=="Автор" ||
                t.Voice=="Не указан" && t.Stance is ("uncertain" or "hypothetical") ||
                t.Voice.Length<=75 && t.Sources.Any(id=>rows[id-1].Text.Contains(t.Voice,StringComparison.OrdinalIgnoreCase))));
    }

    internal static async Task<(Candidate? Revision, string Reason)> Revise(NonfictionParts.Input input,
        Candidate original, Read read, CancellationToken token, string? feedback = null, bool literary = false,
        bool stopOnRejection = false, FragmentTextLimits? limits = null, bool resolveParagraphReferences = false)
    {
        limits ??= FragmentTextLimits.Current.WithoutMinimumLength;
        var revisionPrompt = BuildReadPrompt(limits) + RevisionInstructions;
        read = WithStandaloneDetails(read);
        if (!Matches(input, original))
            return (null, "Черновик относится к другой разметке или содержит ошибочные ссылки.");

        var rows = input.Rows.Concat(input.Context).ToArray();
        var numbered = rows.Select((source, i) => new Row(i + 1, source.Paragraph, source.Heading, source.Text, source.Context)).ToArray();
        var fragment = new { input.Part.Section, core = numbered[..input.Rows.Length],
            context = numbered[input.Rows.Length..].OrderBy(row => row.Paragraph), limits = FragmentDrafts.Limits(input.Rows, limits) };
        var owned = Enumerable.Range(1, input.Rows.Length).ToArray();
        var visible = Enumerable.Range(1, rows.Length).ToArray();
        var reading = Normalize(await read(revisionPrompt, new { fragment, draft = original.Edition.Reading, feedback }, token));
        if (literary && KeepGroundedReading(reading, owned, visible, rows) is { } grounded)
            reading = grounded;
        if (stopOnRejection && !Valid(reading, owned, visible, rows))
        {
            if (reading == null) return (null, "Ответ не содержит редакцию тезисов.");
            int[] badTheses = Enumerable.Range(0, reading.Theses?.Length ?? 0)
                .Where(i => !Valid(reading with { Theses = [reading.Theses![i]], Details = [], Links = [] }, owned, visible, rows))
                .Select(i => i + 1).ToArray();
            int[] badDetails = Enumerable.Range(0, reading.Details?.Length ?? 0)
                .Where(i => !Valid(reading with { Theses = [], Details = [reading.Details![i] is {} d ? d with { Thesis = 0 } : null!], Links = [] }, owned, visible, rows))
                .Select(i => i + 1).ToArray();
            return (null, "Редакция не прошла проверку структуры или источников. " +
                $"Тезисы с ошибками: [{string.Join(", ", badTheses)}]. Детали с ошибками: [{string.Join(", ", badDetails)}]. " +
                JsonSerializer.Serialize(RepairIssues(reading, owned)));
        }
        if (reading != null && !Valid(reading, owned, visible, rows))
        {
            reading = Normalize(await read(revisionPrompt + RepairInstruction, new { fragment, draft = original.Edition.Reading,
                feedback, invalid = reading, coreIds = owned, errors = RepairIssues(reading, owned) }, token));
        }
        var groundedRevision = KeepGroundedReading(reading, owned, visible, rows);
        if (groundedRevision == null)
        {
            reading = Normalize(await read(revisionPrompt + ValidationRecoveryInstruction,
                new { fragment, draft = original.Edition.Reading, invalid = reading, feedback,
                    errors = RepairIssues(reading ?? original.Edition.Reading, owned) }, token));
            groundedRevision = KeepGroundedReading(reading, owned, visible, rows);
        }
        reading = groundedRevision;
        if (reading == null)
            return (null, "Модель не вернула допустимую правку. Черновик сохранён для повторного запуска.");

        bool difficult = original.Difficult || reading.Links.Length > 0 ||
            reading.Theses.Any(thesis => thesis.Stance != "author") ||
            reading.Details.Any(detail => detail.Role is "caveat" or "objection");
        var edition = original.Edition with { Reading = reading, Part = input.Part with { Focus = reading.Focus, Status = "draft" } };
        return (new Candidate(edition, JsonSerializer.SerializeToElement(fragment, NonfictionGraphModels.Json), original.Combined, difficult)
            {BlockDraft=original.BlockDraft},
            "Правка сохранена. Требуется смысловая проверка.");

        Reading? Normalize(Reading? value) => resolveParagraphReferences
            ? ResolveParagraphReferences(value, numbered[..input.Rows.Length], numbered.Length) : value;
    }

    private static Reading? ResolveParagraphReferences(Reading? value, Row[] core, int visibleCount)
    {
        if (value is not { Theses: not null, Details: not null, Links: not null }) return value;
        var paragraphs = core.Where(row => row.Paragraph > visibleCount)
            .ToLookup(row => row.Paragraph, row => row.Id);
        int[] Resolve(int[] ids)
        {
            if (!ids.Any(paragraphs.Contains)) return ids;
            // The number is outside the row-ID namespace, but identifies a whole original paragraph in core.
            return ids.SelectMany(id => paragraphs.Contains(id) ? paragraphs[id] : [id]).Distinct().ToArray();
        }
        return value with
        {
            Theses = value.Theses.Select(t => t?.Sources != null ? t with { Sources = Resolve(t.Sources) } : t!).ToArray(),
            Details = value.Details.Select(d => d?.Sources != null ? d with { Sources = Resolve(d.Sources) } : d!).ToArray(),
            Links = value.Links.Select(l => l?.Sources != null ? l with { Sources = Resolve(l.Sources) } : l!).ToArray()
        };
    }

    internal static async Task<Verification> Verify(NonfictionParts.Input input, Candidate candidate,
        Check verify, Read? revise, CancellationToken token, FragmentTextLimits? limits = null, bool fullSource = false)
    {
        var draft = candidate.Edition.Reading;
        var fragment = candidate.Fragment;
        var rows = input.Rows.Concat(input.Context).ToArray();
        var owned = Enumerable.Range(1, input.Rows.Length).ToArray();
        var visible = Enumerable.Range(1, rows.Length).ToArray();
        if (!Matches(input, candidate))
            return new(null, "Черновик относится к другой разметке или содержит ошибочные ссылки.");
        if (fullSource)
        {
            var numbered = rows.Select((row, i) => new Row(i+1, row.Paragraph, row.Heading, row.Text, row.Context)).ToArray();
            fragment = JsonSerializer.SerializeToElement(new { input.Part.Section, core = numbered[..input.Rows.Length],
                context = numbered[input.Rows.Length..] }, NonfictionGraphModels.Json);
        }
        var review = await verify(new { fragment, draft }, candidate.Difficult, token);
        if (revise != null && review is { Accepted: false } && !string.IsNullOrWhiteSpace(review.Reason))
        {
            string prompt = BuildReadPrompt(limits ?? FragmentTextLimits.Current.WithoutMinimumLength) +
                (candidate.Combined ? CombineInstructions : "") + "\n" + """
                
                Получен отзыв проверяющего. Перечитай оригинал и исправь только то, что подтверждается источником.
                Если отзыв относится к границе, сохрани учёт и сформулируй мысли с нужными оговорками.
                """;
            var revised = await WithStandaloneDetails(revise)(prompt, new { fragment, draft, feedback = review.Reason }, token);
            if (Valid(revised, owned, visible, rows))
            {
                draft = revised;
                review = await verify(new { fragment, draft }, candidate.Difficult, token);
            }
        }
        if (review is not { Accepted: true } || string.IsNullOrWhiteSpace(review.Reason))
            return new(null, string.IsNullOrWhiteSpace(review?.Reason) ? "Смысловая проверка не завершена." : review.Reason,
                review is { Accepted: false } && !string.IsNullOrWhiteSpace(review.Reason));
        return new(new(input.Part with { Focus = draft!.Focus, Status = draft.Theses.Length == 0 ? "no-thesis" : "accepted" },
            draft, rows.Select(r => r.Id).ToArray()), review.Reason);
    }

    private sealed record Row(int Id, int Paragraph, bool Heading, string Text, string Context);

    private static IEnumerable<Row[]> Windows(Row[] rows)
    {
        const int maxBytes = 8200;
        var window = new List<Row>();
        int bytes = 0;
        foreach (var r in rows)
        {
            int size = Encoding.UTF8.GetByteCount(r.Text) + Encoding.UTF8.GetByteCount(r.Context) + 90;
            if (window.Count > 0 && bytes + size > maxBytes)
            {
                yield return window.ToArray();
                window.Clear();
                bytes = 0;
            }
            window.Add(r);
            bytes += size;
        }
        if (window.Count > 0) yield return window.ToArray();
    }

    private static bool Valid(Reading? d, IEnumerable<int> owned, IEnumerable<int> available, NonfictionSource[] rows)
    {
        if (d is not { Theses: not null, Details: not null, Links: not null } || !Text(d.Focus) ||
            (d.Theses.Length == 0 && d.Details.Length == 0)) return false;
        var core = owned.ToHashSet();
        var visible = available.ToHashSet();
        bool Refs(int[]? ids) => ids is { Length: > 0 } && ids.Distinct().Count() == ids.Length && ids.All(visible.Contains);
        bool ThesisSlot(int i) => i > 0 && i <= d.Theses.Length;
        if (d.Theses.Any(t => t == null || !Text(t.Text) || !Text(t.Voice) || t.Conditions == null ||
            NonfictionGraphAnalysis.IsQuestion(t.Text) || !Refs(t.Sources) || !t.Sources.Any(core.Contains) ||
            !t.Sources.Any(i => core.Contains(i) && !rows[i - 1].Heading) ||
            t.Kind is not ("definition" or "observation" or "explanation" or "hypothesis" or "conclusion" or "recommendation") ||
            t.Stance is not ("author" or "reported" or "rejected" or "hypothetical" or "uncertain"))) return false;
        if (d.Theses.Select(t => (t.Text.Trim(), t.Voice.Trim(), t.Stance, t.Conditions.Trim())).Distinct().Count() != d.Theses.Length)
            return false;
        if (d.Details.Any(s => s == null || !Text(s.Voice) || !Text(s.Reason) || !Refs(s.Sources) ||
            (s.Role != "omit" && !Text(s.Text)) || s.Thesis != 0 && !ThesisSlot(s.Thesis) ||
            s.Role is not ("example" or "evidence" or "mechanism" or "condition" or "caveat" or "objection" or
                "answer" or "definition" or "context" or "transition" or "omit") || s.Role == "omit" && s.Thesis != 0)) return false;
        if (d.Links.Any(link => !ValidLink(link, d.Theses, Refs))) return false;
        return true;
    }

    private static bool ValidLink(Link? link, Thesis[] theses, Func<int[]?, bool> references)
    {
        bool Slot(int number) => number > 0 && number <= theses.Length && theses[number - 1]?.Sources != null;
        return link != null && Text(link.Reason) && link.Conditions != null && references(link.Sources) &&
            link.From is { Length: > 0 } && Slot(link.To) && link.From.Distinct().Count() == link.From.Length &&
            link.From.All(number => Slot(number) && number != link.To) &&
            link.From.Append(link.To).All(number => theses[number - 1].Sources.Intersect(link.Sources).Any()) &&
            link.Kind is "supports" or "causes" or "consequence" or "qualifies" or "challenges" or
                "requires_definition" or "illustrates" or "contrasts" or "correlates";
    }

    private static Reading? KeepGroundedReading(Reading? reading, int[] owned, int[] visible, NonfictionSource[] rows)
    {
        var grounded = FilterUngroundedLinks(reading, visible);
        return Valid(grounded, owned, visible, rows) ? grounded : null;
    }

    private static Reading? FilterUngroundedLinks(Reading? reading, int[] visible)
    {
        if (reading is not { Theses: not null, Links: not null }) return null;
        var addresses = visible.ToHashSet();
        var links = reading.Links.Where(link => ValidLink(link, reading.Theses, ids =>
            ids is { Length: > 0 } && ids.Distinct().Count() == ids.Length && ids.All(addresses.Contains))).ToArray();
        return reading with { Links = links };
    }

    private static async Task<Reading?> ReadDraft(string readPrompt, string instructions, object fragment, object coreOnly, int[] owned, int[] thesisSources, int[] visible,
        NonfictionSource[] rows, Read read, CancellationToken token, bool literary, Action<string>? onRejected)
    {
        string prompt = readPrompt + instructions;
        var reply = await read(prompt, fragment, token);
        var partial = literary ? FilterUngroundedLinks(reply, visible) : null;
        if (Valid(partial, thesisSources, visible, rows)) return partial;
        if (Valid(reply, thesisSources, visible, rows)) return reply;
        if (reply == null) return null;
        onRejected?.Invoke("Ответ не прошёл NonfictionPartReading.Valid. " + JsonSerializer.Serialize(RepairIssues(reply,thesisSources)));
        var corrected = await RepairFull();
        var grounded = KeepGroundedReading(corrected, thesisSources, visible, rows);
        if (grounded != null) return grounded;

        string retry = (instructions == WindowInstructions ? prompt : readPrompt) +
            "\nСоставь разбор с нуля по переданным строкам. " +
            "Передай причинность в тезисах и деталях mechanism. Для самостоятельной детали используй thesis=0. Верни links пустым.";
        var fresh = await read(retry, coreOnly, token);
        var freshGrounded = KeepGroundedReading(fresh, owned, owned, rows);
        if (freshGrounded != null) return freshGrounded;
        var restored = await read(readPrompt + ValidationRecoveryInstruction,
            new { fragment = coreOnly, invalid = fresh ?? corrected, errors = RepairIssues(fresh ?? corrected ?? reply, owned) }, token);
        return KeepGroundedReading(restored, owned, owned, rows);

        Task<Reading?> RepairFull() => read(prompt + RepairInstruction,
            new { fragment, draft = reply, coreIds = owned, errors = RepairIssues(reply, thesisSources) }, token);

    }

    internal const string MissingRowsInstruction = """
        Дополни черновик по строкам core. Context передаёт соседний текст для понимания.
        Для каждого id из core дай краткую деталь с sources=[id], thesis=0 и пояснением её роли.
        Учитывай голос, цифры, условия, оговорки и степень уверенности. Проверяй, что каждый id из core указан.
        Несколько строк можно объединить в одной детали, если они поясняют одну мысль. Служебную строку отметь role="omit" с причиной.
        Тезис добавляй только для законченного самостоятельного утверждения, которое прямо выражено в этих строках.
        Верни JSON с focus, theses, details и пустым links. Все номера sources бери из core.
        """;

    private const string RepairInstruction = """

        Предыдущий объект не прошёл проверку. Сначала устрани конкретные ошибки из errors и сверяйся с fragment.
        Привяжи каждое выбранное утверждение к поддерживающим его строкам оригинала.
        Для sources используй только поле id переданных строк core. Не используй поле paragraph как ссылку.
        Индексы detail.thesis, link.from и link.to — позиции в массиве theses, а не номера строк.
        У каждой связи должны быть источники обоих тезисов и опора отношения. Удали связь, если её нельзя подтвердить.
        Существенный механизм можно сохранить как часть тезиса или как деталь с указанием оригинала.
        Верни полный исправленный объект.
        """;

    private static object RepairIssues(Reading reading, int[] owned)
    {
        var theses = reading.Theses ?? [];
        var details = reading.Details ?? [];
        bool Slot(int index) => index > 0 && index <= theses.Length && theses[index - 1] != null;
        int[] InvalidSources(int[]? ids) => (ids ?? []).Where(id => !owned.Contains(id)).Distinct().ToArray();
        return new
        {
            thesisCount = theses.Length,
            thesisWithoutCore = theses.Select((t, i) => (Thesis: t, Index: i + 1))
                .Where(x => x.Thesis == null || !(x.Thesis.Sources ?? []).Any(owned.Contains)).Select(x => x.Index).ToArray(),
            thesesWithInvalidSources = theses.Select((t, i) => new { thesis = i + 1, invalidIds = InvalidSources(t?.Sources) })
                .Where(item => item.invalidIds.Length > 0).ToArray(),
            detailsWithBadThesis = details.Select((detail, i) => (Detail: detail, Index: i + 1))
                .Where(x => x.Detail == null || x.Detail.Thesis != 0 && !Slot(x.Detail.Thesis)).Select(x => x.Index).ToArray(),
            linksToCheck = (reading.Links ?? []).Select((link, i) => (Link: link, Index: i + 1))
                .Where(x => x.Link == null || !Slot(x.Link.To) || x.Link.From is not { Length: > 0 } ||
                    x.Link.From.Any(i => !Slot(i) || i == x.Link.To) ||
                    !x.Link.From.Append(x.Link.To).All(i => (theses[i - 1].Sources ?? []).Intersect(x.Link.Sources ?? []).Any()))
                .Select(x => x.Index).ToArray()
        };
    }

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value);
}
