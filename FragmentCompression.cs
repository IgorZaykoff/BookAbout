// Сокращает слишком длинные части и распределяет доступный объём. Вместе с заменой текста сохраняет
// его связь с источниками.

using System.Text.Json;

namespace BookForm;

internal static class FragmentCompression
{
    [BookPrompt(PromptRoute.Fragments, "Сжатие · сокращение всего фрагмента")]
    internal const string ShortenPrompt = """
        Подготовь короткое точное переложение по original. В blocks черновые тезисы, примеры и пояснения.
        Если черновик расходится с оригиналом, используй короткую формулировку из оригинала.
        Верни каждый id ровно один раз. Все непустые блоки вместе должны уложиться в targetCharacters
        и targetWords. Пиши простыми короткими предложениями. Общий контекст выражай один раз.
        Пропусти фразы, которые лишь объявляют пример, повторяют вывод или сообщают о наличии связи без её объяснения.
        Если canOmit=true, оставь text="" для такого блока. Для блока с canOmit=false дай непустой text.
        Близкие пояснения одного тезиса можно объединить в одном из этих блоков. Сохрани их существенный смысл.
        Сохрани самостоятельные утверждения, условия, степень уверенности, существенные детали примеров и причинные связи.
        В предложении со сравнением явно назови оба сравниваемых объекта, признак и важное условие.
        Не подменяй названия объектов общим словом вроде «образцы» или «варианты». Бери их из оригинала.
        «Возможно», «только при» и «может повредить» передают условия и вероятность: не меняй их категоричность.
        Если черновик потерял такую деталь, сформулируй блок заново по original. Номера источников указаны в sources (с 1).
        Если есть previous, исправь этот вариант с учётом feedback. Сверь результат с original, затем прикинь
        суммарное число знаков и слов. Верни только JSON
        {"blocks":[{"id":"исходный id","text":"краткий абзац","additions":[]}]}.
        """;

    [BookPrompt(PromptRoute.Fragments, "Сжатие · отдельный блок")]
    internal const string ShortenBlockPrompt = """
        Отредактируй только предложение text. Ориентируйся на исходные строки original.
        Начни с самой короткой точной формулировки по original. Ключевые условия и названия передай словами оригинала.
        Если в оригинале последствие возможно, используй «может» или «возможно». Не усиливай степень ущерба.
        Контекст соседних предложений дан в context: общие слова из него можно не повторять.
        Дай три разные русские формулировки возрастающей длины. Каждая должна уложиться в maxCharacters знаков и maxWords слов.
        Верни только JSON {"options":["первая редакция","вторая редакция","третья редакция"]}.
        """;

    [BookPrompt(PromptRoute.Fragments, "Проверка · сохранение смысла после сжатия")]
    internal const string MeaningPrompt = """
        Проверь, точно ли короткое переложение candidate передаёт полный смысл фрагмента original.
        Сверь самостоятельные утверждения, существенные условия и оговорки, числа, степень уверенности,
        причинные связи и существенные различия в примерах или сравнениях. Возможность не равна неизбежности.
        В явном сравнении сохрани названия обеих сравниваемых сторон, признак и важные условия.
        Если original сравнивает длину дороги и моста, а candidate говорит только о «длине объектов»,
        это потеря смысла, даже если дорога и мост названы отдельно в другом предложении.
        В reason кратко перечисли существенные условия и объекты из original. Для каждого укажи несколько
        точных слов из candidate, которые его подтверждают, или отметь пропуск. Помести в issues каждый
        пропуск, обобщение существенной детали или искажение, указанные в reason.
        Поставь accepted=true только если issues пуст и все существенные условия и утверждения сохранены.
        Разреши перестройку предложений, объединение повторов и сокращение слов, если тот же смысл однозначно следует
        из текста в целом. Не требуй повтора мысли в разных блоках. Отклони потерю или искажение значимого смысла
        либо появление нового утверждения. При отклонении конкретно назови потерянное или ошибочное утверждение.
        Верни только JSON {"reason":"результат сверки по формулировкам","issues":[],"accepted":true}.
        """;

    internal delegate Task<string> Ask(string operation, string prompt, object input, int output, CancellationToken token);

    private sealed record Block(string Id, string Role, string Text, int[] Sources, int? Thesis = null, bool CanOmit = true);
    private sealed record BlockBudget(string Id, int MaxCharacters, int MaxWords);
    private sealed record BlockVariants(string[] Options);
    private sealed record MeaningVerdict(string Reason, string[] Issues, bool Accepted);

    internal static async Task<NonfictionPartReading.Candidate?> Shorten(FragmentDrafts.Work work,
        NonfictionPartReading.Candidate draft, FragmentDrafts.Compression report, Ask ask, CancellationToken token,
        string? initialFeedback = null)
    {
        var reading = draft.Edition.Reading;
        var blocks = reading.Theses.Select((row, i) => new Block($"t{i}", "тезис", row.Text, row.Sources, CanOmit: false))
            .Concat(reading.Details.Select((row, i) => new Block($"d{i}", row.Role, row.Text, row.Sources, row.Thesis)).Where(row => row.Role != "omit"))
            .Concat(reading.Links.Select((row, i) => new Block($"l{i}", row.Kind, row.Reason, row.Sources))).ToArray();
        if (blocks.Length == 0) return null;
        var coverage = blocks.SelectMany(block => block.Sources).ToLookup(id => id);
        blocks = blocks.Select(block => block with
        {
            CanOmit = block.CanOmit && (block.Sources.All(source => coverage[source].Count() > 1) ||
                block.Thesis > 0 && blocks.Any(other => other != block && other.Thesis == block.Thesis))
        }).ToArray();

        var limits = report.Policy;
        int maxCharacters = limits.MaxRetained(report.Original.Characters), maxWords = limits.MaxRetained(report.Original.Words);
        int minCharacters = limits.MinRetained(report.Original.Characters), minWords = limits.MinRetained(report.Original.Words);
        int targetCharacters = WithMargin(minCharacters, maxCharacters), targetWords = WithMargin(minWords, maxWords);
        string[] original = work.Input.Rows.Select(row => row.Text).ToArray();
        string feedback = initialFeedback ?? new FragmentDrafts.LengthRejected(report).Message;
        NonfictionLiteraryPass.Row[]? previous = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string raw = await ask("thesis-fragment-compress", ShortenPrompt,
                    new { original, blocks, minCharacters, minWords, maxCharacters, maxWords, targetCharacters, targetWords, feedback, previous },
                    NonfictionLocalModel.ReviewOutput, token);
                var reply = RetellingProtocol.Parse<NonfictionLiteraryPass.Reply>(raw);
                var texts = ReadTexts(reply, blocks);
                var sources = texts == null ? null : RetainSources(blocks, texts);
                if (texts == null || sources == null)
                {
                    feedback = PromptSupplement.KeepBlocks.Text;
                    continue;
                }
                previous = reply!.Blocks;
                var candidate = ApplyTexts(draft, texts, sources);
                if (!NonfictionPartReading.Matches(work.Input, candidate))
                {
                    feedback = PromptSupplement.CheckBlocks.Text;
                    continue;
                }
                var size = FragmentDrafts.Measure(work, candidate, limits);
                if (!size.Fits)
                {
                    feedback = new FragmentDrafts.LengthRejected(size).Message + " " + size.Adjustment();
                    if (size.TooLong && await TrimLongest(texts, sources, size) is { } trimmed) return trimmed;
                    continue;
                }
                var verdict = await Verify(work.Input.Rows, FragmentDrafts.BlockTexts(work, candidate), ask, token);
                if (verdict.Accepted) return candidate;
                feedback = "Сверка с оригиналом: " + verdict.Reason;
            }
            catch (JsonException)
            {
                feedback = "Предыдущий ответ не разобран. Верни только JSON указанной формы.";
            }
        }
        return null;

        async Task<NonfictionPartReading.Candidate?> TrimLongest(Dictionary<string, string> texts,
            Dictionary<string, int[]> sources, FragmentDrafts.Compression size)
        {
            var focus = BudgetForLongest(texts, size.Retelling, maxCharacters, maxWords);
            string current = texts[focus.Id];
            if (focus.MaxCharacters < current.Length / 2) return null;
            string[] cited = sources[focus.Id].Where(id => id > 0 && id <= original.Length)
                .Select(id => original[id - 1]).ToArray();
            string raw = await ask("thesis-fragment-compress-block", ShortenBlockPrompt,
                new { text = current, original = cited, context = texts.Where(row => row.Key != focus.Id && row.Value.Length > 0)
                    .Select(row => row.Value).ToArray(),
                    focus.MaxCharacters, focus.MaxWords }, 700, token);
            var options = RetellingProtocol.Parse<BlockVariants>(raw)?.Options ?? [];
            // Prefer a fuller version when several candidates fit the limit.
            foreach (string option in options.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text.Trim())
                .Distinct().Take(3).OrderByDescending(text => text.Length))
            {
                texts[focus.Id] = option;
                var edited = ApplyTexts(draft, texts, sources);
                if (!NonfictionPartReading.Matches(work.Input, edited) || !FragmentDrafts.Measure(work, edited, limits).Fits) continue;
                var verdict = await Verify(work.Input.Rows, FragmentDrafts.BlockTexts(work, edited), ask, token);
                if (verdict.Accepted) return edited;
                feedback = "Сверка с оригиналом: " + verdict.Reason;
            }
            return null;
        }
    }

    private static NonfictionPartReading.Candidate ApplyTexts(NonfictionPartReading.Candidate draft,
        Dictionary<string, string> texts, Dictionary<string, int[]> sources)
    {
        var reading = draft.Edition.Reading;
        var edited = reading with
        {
            Theses = reading.Theses.Select((row, i) => row with { Text = texts[$"t{i}"] }).ToArray(),
            Details = reading.Details.Select((row, i) => texts.TryGetValue($"d{i}", out string? text)
                ? row with { Text = text, Sources = sources[$"d{i}"] } : row)
                .Where(row => row.Role == "omit" || row.Text.Length > 0).ToArray(),
            Links = reading.Links.Select((row, i) => row with { Reason = texts[$"l{i}"] })
                .Where(row => row.Reason.Length > 0).ToArray()
        };
        return draft with { Edition = draft.Edition with { Reading = edited } };
    }

    // При замене текста переносит его происхождение. Даже более короткая редакция должна открывать
    // относящийся к ней участок оригинала.
    private static Dictionary<string, int[]>? RetainSources(Block[] blocks, Dictionary<string, string> texts)
    {
        var references = blocks.ToDictionary(block => block.Id, block => block.Sources);
        var retained = blocks.Where(block => texts[block.Id].Length > 0).ToArray();
        var covered = retained.SelectMany(block => block.Sources).ToHashSet();
        foreach (var block in blocks.Where(block => texts[block.Id].Length == 0))
        {
            int[] uncovered = block.Sources.Where(id => !covered.Contains(id)).ToArray();
            if (uncovered.Length == 0) continue;
            if (block.Thesis is not > 0) return null;
            var targets = retained.Where(other => other.Thesis == block.Thesis).ToArray();
            if (targets.Length != 1) return null;
            var target = targets[0].Id;
            references[target] = references[target].Concat(uncovered).Order().ToArray();
            covered.UnionWith(uncovered);
        }
        return references;
    }

    private static int WithMargin(int min, int max) => Math.Max(min, max - (int)Math.Ceiling(max * 0.10));

    private static BlockBudget BudgetForLongest(Dictionary<string, string> texts, FragmentDrafts.Size total, int maxCharacters, int maxWords)
    {
        var longest = texts.MaxBy(row => row.Value.Length);
        var size = FragmentDrafts.MeasureText(longest.Value);
        int charactersToCut = total.Characters > maxCharacters ? total.Characters - maxCharacters + 3 : 0;
        int wordsToCut = total.Words > maxWords ? total.Words - maxWords + 1 : 0;
        return new(longest.Key, Math.Max(1, size.Characters - charactersToCut), Math.Max(1, size.Words - wordsToCut));
    }

    private static Dictionary<string, string>? ReadTexts(NonfictionLiteraryPass.Reply? reply, Block[] blocks)
    {
        if (reply?.Blocks is not { } edited || edited.Length != blocks.Length ||
            edited.Any(row => row?.Id == null || row.Text == null || row.Additions is not { Length: 0 }) ||
            !edited.Select(row => row.Id).ToHashSet().SetEquals(blocks.Select(block => block.Id))) return null;
        var texts = edited.ToDictionary(row => row.Id, row => row.Text.Trim());
        return blocks.Where(block => !block.CanOmit).All(block => texts[block.Id].Length > 0) ? texts : null;
    }

    internal static async Task<NonfictionPartReading.Review> Verify(NonfictionSource[] source, IEnumerable<string> candidate,
        Ask ask, CancellationToken token)
    {
        string raw = await ask("thesis-fragment-meaning", MeaningPrompt,
            new { original = source.Select(row => row.Text).ToArray(), candidate = candidate.ToArray() }, 1500, token);
        try
        {
            var verdict = RetellingProtocol.Parse<MeaningVerdict>(raw);
            if (!string.IsNullOrWhiteSpace(verdict?.Reason) && verdict.Issues != null)
            {
                if (verdict.Issues.Length == 0) return new(verdict.Accepted, verdict.Reason);
                return new(false, verdict.Reason + " " + string.Join(" ", verdict.Issues));
            }
        }
        catch (JsonException)
        {
            return new(false, "Не удалось разобрать ответ проверки смысла.");
        }
        return new(false, "Проверка смысла не вернула обоснованного решения.");
    }
}
