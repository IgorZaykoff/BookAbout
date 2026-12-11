using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

internal static class FragmentDrafts
{
    internal sealed record Work(NonfictionParts.Input Input, string File);
    internal sealed record Size(int Characters, int Words);
    internal sealed record Compression(Size Original, Size Retelling, FragmentTextLimits Policy)
    {
        internal Compression(Size original, Size retelling) : this(original, retelling, FragmentTextLimits.Current) { }
        internal bool TooShort => Retelling.Characters < Policy.MinRetained(Original.Characters) ||
            Retelling.Words < Policy.MinRetained(Original.Words);
        internal bool TooLong => Retelling.Characters > Policy.MaxRetained(Original.Characters) ||
            Retelling.Words > Policy.MaxRetained(Original.Words);
        internal bool Fits => !TooShort && !TooLong;
        internal string Describe() => $"Оригинал: {Original.Characters} симв., {Original.Words} слов. " +
            $"Переложение: {Retelling.Characters} симв., {Retelling.Words} слов.";
        internal string Adjustment() =>
            Delta("знаков", Retelling.Characters, Policy.MinRetained(Original.Characters), Policy.MaxRetained(Original.Characters)) + " " +
            Delta("слов", Retelling.Words, Policy.MinRetained(Original.Words), Policy.MaxRetained(Original.Words));

        private static string Delta(string unit, int value, int minimum, int maximum)
        {
            if (value >= minimum && value <= maximum) return $"Число {unit} уже в диапазоне, удержи его в пределах.";
            int margin = (maximum - minimum) / 10;
            int target = value < minimum ? minimum + margin : maximum - margin;
            return value < minimum ? $"Добавь примерно {target - value} {unit}; ориентир {target}." :
                $"Убери примерно {value - target} {unit}; ориентир {target}.";
        }
    }
    internal sealed class LengthRejected(Compression report) : IOException(
        (report.TooShort
            ? $"Переложение слишком короткое. Нужно не менее {report.Policy.MinRetained(report.Original.Characters)} симв. и " +
                $"{report.Policy.MinRetained(report.Original.Words)} слов при максимуме сокращения {report.Policy.MaximumReduction} %. "
            : $"Переложение слишком длинное. Нужно не более {report.Policy.MaxRetained(report.Original.Characters)} симв. и " +
                $"{report.Policy.MaxRetained(report.Original.Words)} слов при минимуме сокращения {report.Policy.MinimumReductionPercent} %. ") + report.Describe())
    {
        internal Compression Report { get; } = report;
    }

    internal static Size MeasureText(string text) => new(text.Length,
        Regex.Count(text, @"[\p{L}\p{N}]+(?:[-’'][\p{L}\p{N}]+)*"));

    internal static Size Original(IEnumerable<NonfictionSource> rows) => MeasureText(string.Concat(rows.Select(row => row.Text)));

    internal static object Limits(IEnumerable<NonfictionSource> rows, FragmentTextLimits limits)
    {
        var original = Original(rows);
        int characters = limits.MaxRetained(original.Characters), words = limits.MaxRetained(original.Words);
        if (limits.MaximumReduction == 100) return new Size(characters, words);
        int minimumCharacters = limits.MinRetained(original.Characters), minimumWords = limits.MinRetained(original.Words);
        return new { characters, words, minimumCharacters, minimumWords,
            targetCharacters = minimumCharacters + (characters - minimumCharacters) / 2,
            targetWords = minimumWords + (words - minimumWords) / 2 };
    }

    internal static Compression Measure(Work work, NonfictionPartReading.Candidate draft, FragmentTextLimits? limits = null) =>
        new(Original(work.Input.Rows), MeasureText(string.Join("\n\n", Blocks(work, draft).Select(r => r.Block.Text))),
            limits ?? FragmentTextLimits.Current);

    internal static Work[] Prepare(string text, FragmentBoundaries.Plan plan, string folder, string writer)
    {
        var policy = ResultStore.Hash(writer + NonfictionPartReading.WindowPrompt + NonfictionPartReading.CombinePrompt +
            NonfictionPartReading.ValidationRecoveryInstruction + NonfictionGraphPipeline.LiteraryStyle);
        return PrepareInFolder(text,plan,Path.Combine(folder,policy));
    }
    internal static Work[] PrepareInFolder(string text, FragmentBoundaries.Plan plan, string folder)
    {
        var book = new BookDocument("", "", "", text[..plan.Final[^1].End], "");
        var rows = NonfictionSourceIndex.Build(book).Sources.ToLookup(row => row.Paragraph);
        return plan.Final.Select(range =>
        {
            var source = Enumerable.Range(range.First, range.After - range.First).SelectMany(i => rows[i]).ToArray();
            if (source.Length == 0 || source[0].Start != range.Start || source[^1].End != range.End)
                throw new InvalidDataException($"Не совпадают текст и границы фрагмента перед абзацем {range.First}.");
            string id = $"body:{range.Start}:{range.End}";
            var part = new NonfictionPart(id, "body", source[0].Chapter, range.First, range.After - 1,
                source.Select(r => r.Id).ToArray(), [], [], "", "prepared");
            var input = new NonfictionParts.Input(part, source, []);
            return new Work(input, Path.Combine(folder, SignificanceSession.Hash(input) + ".json"));
        }).ToArray();
    }

    internal static NonfictionPartReading.Candidate? Restore(Work work, FragmentTextLimits? limits = null)
    {
        var saved = ReadCandidate(work);
        return saved != null && Measure(work, saved, limits).Fits ? saved : null;
    }

    private static NonfictionPartReading.Candidate? ReadCandidate(Work work, string? path = null)
    {
        path ??= work.File;
        if (!File.Exists(path)) return null;
        var saved = ResultStore.Read<NonfictionPartReading.Candidate>(path);
        return NonfictionPartReading.Matches(work.Input, saved) ? saved : null;
    }

    internal static async Task<NonfictionPartReading.Candidate> Generate(Work work,
        NonfictionPartReading.Read read, CancellationToken token, Action<string>? onRejected = null,
        FragmentTextLimits? limits = null, FragmentCompression.Ask? edit = null)
    {
        token.ThrowIfCancellationRequested();
        limits ??= FragmentTextLimits.Current;
        string volumeCheckpoint = Path.ChangeExtension(work.File, "volume-rejected.json");
        var candidate = ReadCandidate(work, volumeCheckpoint);
        if (candidate == null && ReadCandidate(work) is { } previous && !Measure(work, previous, limits).Fits)
            candidate = previous;
        if (candidate == null)
        {
            var (draft, reason) = await NonfictionPartReading.Draft(work.Input, read, token, literary: true,
                onRejected: onRejected, windowCache:Path.ChangeExtension(work.File,"windows"), limits: limits);
            candidate = draft ?? throw new InvalidDataException(reason);
        }
        var report = Measure(work, candidate, limits);
        if (report.TooLong && edit != null)
        {
            ResultStore.Write(volumeCheckpoint, candidate);
            var shortened = await FragmentCompression.Shorten(work, candidate, report, edit, token);
            if (shortened != null)
            {
                candidate = shortened;
                report = Measure(work, candidate, limits);
            }
        }
        for (int correction = 0; !report.Fits && correction < 2; correction++)
        {
            ResultStore.Write(volumeCheckpoint, candidate);
            var corrected = await CorrectLength(work, candidate, report, read, token);
            if (corrected == null) break;
            var next = Measure(work, corrected, limits);
            if (next.Fits && edit != null &&
                !(await FragmentCompression.Verify(work.Input.Rows, BlockTexts(work, corrected), edit, token)).Accepted)
                continue;
            if (next.Fits || Distance(next) < Distance(report))
            {
                candidate = corrected;
                report = next;
            }
        }
        if (!report.Fits)
        {
            ResultStore.Write(volumeCheckpoint, candidate);
            throw new LengthRejected(report);
        }
        ResultStore.Write(work.File, candidate);
        File.Delete(volumeCheckpoint);
        return candidate;

        static int Distance(Compression size) =>
            DistanceFromRange(size.Original.Characters, size.Retelling.Characters, size.Policy) +
            DistanceFromRange(size.Original.Words, size.Retelling.Words, size.Policy);

        static int DistanceFromRange(int original, int actual, FragmentTextLimits policy) =>
            Math.Max(0, Math.Max(policy.MinRetained(original) - actual, actual - policy.MaxRetained(original)));
    }

    internal static async Task<NonfictionPartReading.Candidate?> CorrectLength(Work work,
        NonfictionPartReading.Candidate candidate, Compression report, NonfictionPartReading.Read read, CancellationToken token)
    {
        var policy = report.Policy;
        int minCharacters = policy.MinRetained(report.Original.Characters), maxCharacters = policy.MaxRetained(report.Original.Characters);
        int minWords = policy.MinRetained(report.Original.Words), maxWords = policy.MaxRetained(report.Original.Words);
        string feedback = new LengthRejected(report).Message +
            $" Допустимый диапазон: {minCharacters}–{maxCharacters} симв., {minWords}–{maxWords} слов. " +
            report.Adjustment() + " " +
            "Редактируй уже подготовленный текст draft, сверяя его с core. Не начинай пересказ заново. ";
        if (report.TooShort)
            feedback += "Восстанови пропущенные тезисы, подводки, звенья доказательства и существенные примеры на их исходных местах. ";
        if (report.TooLong)
            feedback += "Убери повторы и второстепенные пояснения, сократи формулировки с сохранением всех самостоятельных мыслей, условий и опор. ";
        feedback += "Проверь оба показателя ещё раз перед выдачей JSON.";
        string directive = report.TooLong
            ? $"Приоритет этой редакции — удержать весь текст в {maxCharacters} знаках и {maxWords} словах. " +
              "Сожми формулировки, включая переходы, вводные обороты и повторяющиеся пояснения. " +
              "Сохрани утверждения, числа, причины, условия и номера источников."
            : $"Восстанови необходимый смысл до объёма не менее {minCharacters} знаков и {minWords} слов.";
        var (corrected, _) = await NonfictionPartReading.Revise(work.Input, candidate,
            (system, input, ct) => read(system + "\n" + directive, input, ct), token, feedback,
            literary: true, stopOnRejection: true, limits: policy);
        return corrected;

    }

    internal static Task<NonfictionPartReading.Reading?> Read(NonfictionLocalModel model, string prompt,
        object input, CancellationToken token) => Read(model.ExtractAsync, prompt, input, token);

    internal static async Task<NonfictionPartReading.Reading?> Read(Func<string,string,CancellationToken,Task<string>> ask,
        string prompt, object input, CancellationToken token)
    {
        string raw = await ask(prompt + NonfictionGraphPipeline.LiteraryStyle,
            JsonSerializer.Serialize(input, NonfictionGraphModels.Json), token);
        return RetellingProtocol.Parse<NonfictionPartReading.Reading>(raw);
    }

    internal static string Render(Work work, NonfictionPartReading.Candidate draft)
    {
        var blocks = Blocks(work, draft);
        if (blocks.Length == 0)
            return NonfictionReaderForm.FormatBlocks([("", "context", "В этом фрагменте не выделены самостоятельные тезисы и пояснения.")]);
        return NonfictionReaderForm.FormatBlocks(blocks.Select(r => (r.Group, r.Block.DetailRole ?? r.Block.Kind, r.Block.Text)));
    }

    internal static string[] BlockTexts(Work work, NonfictionPartReading.Candidate draft) =>
        Blocks(work, draft).Select(row => row.Block.Text).ToArray();

    private static (NonfictionBlock Block, string Group)[] Blocks(Work work, NonfictionPartReading.Candidate draft)
    {
        var input = work.Input;
        string id = input.Part.Id;
        var book = new BookDocument("", "", "", string.Concat(input.Rows.Select(r => r.Text)), "");
        var document = NonfictionPartsProjection.Build(book, id, input.Rows, [input],
            new() { [id] = draft.Edition }, new() { [id] = "Черновик" }, [], []);
        return document.Passages.SelectMany(ReaderThesisLayout.Blocks).ToArray();
    }
}
