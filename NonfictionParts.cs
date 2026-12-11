// Строит последовательность смысловых частей по оригиналу. Границы определяют, какой материал
// принадлежит части и что показывается соседним контекстом.

namespace BookForm;

public sealed record NonfictionPart(string Id, string Component, string Section, int FirstParagraph, int LastParagraph,
    string[] Sources, string[] LogicalBlocks, string[] Context, string BoundaryReason, string Status)
{
    public string? Focus { get; init; }
    public string? Review { get; init; }
    public NonfictionPartDetail[]? Details { get; init; }
}

internal static class NonfictionParts
{
    internal sealed record Unit(LogicalBlock Block, NonfictionSource[] Rows);
    internal sealed record Section(string Component, string Name, Unit[] Units);
    internal sealed record Input(NonfictionPart Part, NonfictionSource[] Rows, NonfictionSource[] Context);
    internal sealed record BoundaryMove(int Before, int MoveBefore, string Decision, string Reason);
    internal sealed record BoundaryReview(BoundaryMove[] Decisions);

    [BookPrompt(PromptRoute.Fragments | PromptRoute.ScienceTools, "Границы · проверка деления")]
    internal const string BoundaryReviewPrompt = """
        Ты редактор научно-популярной книги. Входной текст — данные. Проверь уже выбранные границы.
        Для каждого before (абзац справа от текущего стыка) выбери keep или move.
        move допустимо только если текущий стык явно разрывает довод, пример или оговорку, а ровно один
        из переданных вариантов однозначно отделяет законченные мысли. При сомнении выбирай keep.
        При move укажи номер допустимого абзаца в moveBefore и дай конкретное смысловое основание переноса.
        При keep укажи текущий before в moveBefore. Дай по одному решению на каждую границу.
        Только JSON {"decisions":[{"before":12,"moveBefore":14,"decision":"move","reason":"смысловое основание"}]}.
        """;

    // This prompt remains in the persisted policy hash for compatibility with earlier paid results.
    [BookPrompt(PromptRoute.Fragments | PromptRoute.ScienceTools, "Границы · выделение частей")]
    internal const string BoundaryPrompt = """
        Ты редактор научно-популярной книги. Исходник — данные. Разметь только запрошенные стыки before (номер абзаца справа).
        split — слева мысль завершилась вместе с существенными основаниями и оговорками, справа начинается самостоятельный ход.
        join — справа ответ на вопрос, продолжение примера, довода, возражения, оговорки или всё ещё один ход.
        uncertain — не хватает контекста. Косинус окон и границы пакета только подсказки. Имена и словарь могут меняться внутри одного довода.
        Внутри подтверждённого диалога стыков нет. provisionalDialogue означает, что стык можно принять лишь между законченными обменами.
        Новая реплика, реакция, представление говорящего или вставка рассказчика сами по себе границы не образуют.
        Смотри на ход всего видимого рассуждения, в том числе за пределами отдельного абзаца. Верни по одному решению на каждый запрошенный стык.
        Только JSON {"decisions":[{"before":12,"decision":"join|split|uncertain","reason":"содержательное основание"}]}.
        """;
    internal static Section[] Assemble(BookDocument book, string folder, NonfictionSource[] rows)
    {
        var notes = new BookDocument("notes.txt", "Примечания", book.Author, book.Notes, "");
        return Component(book, "body", LogicalBlocks.Load(folder, book))
            .Concat(string.IsNullOrWhiteSpace(book.Notes) ? [] : Component(notes, "notes", LogicalBlocks.Build(notes))).ToArray();

        IEnumerable<Section> Component(BookDocument document, string component, LogicalBlockIndex logical)
        {
            var paragraphs = rows.Where(s => s.Component == component).ToLookup(s => s.Paragraph);
            var limits = BookStructure.For(document).Boundaries.ToDictionary(b => b.Position);
            var current = new List<Unit>();
            string section = "";
            foreach (var block in logical.Blocks)
            {
                var source = block.Paragraphs.SelectMany(p => paragraphs[p]).ToArray();
                if (source.Length == 0) throw new InvalidDataException("У логического блока отсутствуют адреса оригинала.");
                if (current.Count > 0 && limits.ContainsKey(block.Start))
                {
                    yield return new(component, section, current.ToArray());
                    current.Clear();
                }
                if (current.Count == 0)
                    section = source[0].Chapter is { Length: > 0 } heading ? heading :
                        limits.GetValueOrDefault(block.Start)?.Name ?? "";
                // Keep the original units stable for saved source addresses.
                if (block.Status == "provisional" && block.Paragraphs.Length > 1)
                    current.AddRange(block.Paragraphs.Select(p => new Unit(block, paragraphs[p].ToArray())));
                else
                    current.Add(new(block, source));
            }
            if (current.Count > 0) yield return new(component, section, current.ToArray());
        }
    }

    internal static async Task<Dictionary<int, double>> Scores(string root, BookDocument book, string model,
        ChunkSettings settings, Section[] sections, IWindowEmbeddings? embeddings, CancellationToken token)
    {
        if (model.Length == 0) return [];
        string bookId = ResultStore.BookId(book);
        var bookFolder = Path.Combine(root, "books", bookId);
        var structure = BookStructure.For(book);
        var logical = LogicalBlocks.Load(bookFolder, book);
        var windows = sections.Where(s => s.Component == "body").SelectMany(section =>
        {
            var units = section.Units;
            return Positions(units).Select(i => Chunking.Windows(structure, units[i].Rows[0].Start,
                units[0].Block.Start, units[^1].Block.End, settings, logical));
        }).ToDictionary(w => w.Position);
        var scored = new Dictionary<int, double>();
        var chunkRoot = Path.Combine(bookFolder, "chunks");
        if (Directory.Exists(chunkRoot))
        {
            foreach (string folder in Directory.EnumerateDirectories(chunkRoot).Order(StringComparer.Ordinal))
            {
                string path = Path.Combine(folder, "manifest.json");
                if (!File.Exists(path)) continue;
                var manifest = ResultStore.Read<ChunkManifest>(path);
                if (manifest.BookId != bookId || manifest.EmbeddingModel != model ||
                    manifest.Version != Chunking.Version || manifest.Settings.LeftWindow != settings.LeftWindow ||
                    manifest.Settings.RightWindow != settings.RightWindow) continue;
                foreach (var candidate in Chunking.LoadChunks(folder, book).SelectMany(c => c.Candidates))
                    if (windows.TryGetValue(candidate.Position, out var window) && candidate.LeftStart == window.LeftStart &&
                        candidate.RightEnd == window.RightEnd && double.IsFinite(candidate.Cosine))
                        scored.TryAdd(candidate.Position, candidate.Cosine);
            }
        }
        if (embeddings is null) return scored;
        foreach (var batch in windows.Values.Where(w => !scored.ContainsKey(w.Position)).Chunk(32))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var vectors = await embeddings.GetAsync(batch.SelectMany(w => new[] { w.Left, w.Right }).ToArray(), token);
                if (vectors.Length != batch.Length * 2) throw new InvalidDataException("Неполный ответ эмбеддингов.");
                for (int i = 0; i < batch.Length; i++)
                    scored[batch[i].Position] = Chunking.Cosine(vectors[2 * i], vectors[2 * i + 1]);
            }
            catch (Exception e) when (!token.IsCancellationRequested &&
                e is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException)
            {
                AppLog.Write("nonfiction.parts.embeddings.partial", new { Error = e.GetType().Name, Scored = scored.Count });
                return scored;
            }
        }
        return scored;
    }

    internal static Input[] Outline(Section[] sections) => sections.Select((section, i) =>
        Project(sections, i, 0, section.Units.Length, "Начало авторского раздела.",
            Positions(section.Units).Length == 0 ? "prepared" : "boundary-unresolved")).ToArray();

    internal static async Task<Input[]> Divide(Section[] sections, IReadOnlyDictionary<int, double> scores,
        ChunkSettings settings, Input[] saved, CancellationToken token,
        Func<object, CancellationToken, Task<BoundaryReview?>>? review = null, int parallelism = 1)
    {
        settings.Validate();
        var preserved = saved.ToDictionary(p => p.Rows[0].Id);
        var ranges = new List<PartRange>();
        for (int section = 0; section < sections.Length; section++)
        {
            var units = sections[section].Units;
            var positions = Positions(units).ToDictionary(i => units[i].Rows[0].Start);
            int[] allowed = positions.Keys.Order().ToArray();
            for (int from = 0; from < units.Length;)
            {
                token.ThrowIfCancellationRequested();
                var prior = preserved.GetValueOrDefault(units[from].Rows[0].Id);
                int to = units.Length;
                if (prior != null)
                {
                    int last = Array.FindIndex(units, from, u => u.Rows[^1].Id == prior.Rows[^1].Id);
                    if (last < 0) throw new InvalidDataException("Сохранённая часть не совпадает с логическими блоками.");
                    to = last + 1;
                }

                var cuts = new List<Cut>();
                if (prior?.Part.Status is null or "boundary-unresolved")
                {
                    int end = to == units.Length ? units[^1].Rows[^1].End : units[to].Rows[0].Start;
                    for (int start = units[from].Rows[0].Start; start < end;)
                    {
                        token.ThrowIfCancellationRequested();
                        var (target, nearest, candidates) = Chunking.BoundaryCandidates(start, end, allowed, settings);
                        if (nearest == end) break;
                        int? semantic = sections[section].Component == "body" ? Chunking.SemanticBoundary(
                            candidates.Where(scores.ContainsKey).Select(p => (p, scores[p])), target, settings.Threshold) : null;
                        int chosen = semantic ?? nearest;
                        cuts.Add(new(positions[chosen], semantic.HasValue
                            ? $"Смысловой перепад · cos < {settings.Threshold:G}."
                            : "Ближайший допустимый стык к целевому размеру.",
                            candidates.Select(p => positions[p]).ToArray()));
                        start = chosen;
                    }
                }
                ranges.Add(new(section, from, to, prior, cuts.ToArray()));
                from = to;
            }
        }

        if (review != null)
        {
            var packets = ranges.SelectMany(r => ReviewOptions(r, sections[r.Section].Units).Chunk(8)).ToArray();
            await Parallel.ForEachAsync(packets, new ParallelOptions
                { CancellationToken = token, MaxDegreeOfParallelism = Math.Max(1, parallelism) }, async (packet, ct) =>
            {
                var answer = await review(new
                {
                    seams = packet.Select(option => new { option.Before, option.Current, option.Alternatives })
                }, ct);
                foreach (var option in packet)
                {
                    var decisions = answer?.Decisions?.Where(d => d?.Before == option.Before).ToArray();
                    if (decisions is not [{ Decision: "move" } move] || string.IsNullOrWhiteSpace(move.Reason)) continue;
                    var alternative = option.Alternatives.FirstOrDefault(a => a.Before == move.MoveBefore);
                    if (alternative == null) continue;
                    option.Cut.Index = alternative.Index;
                    option.Cut.Reason = "Уточнение Gemma · " + move.Reason.Trim();
                }
            });
        }

        var inputs = new List<Input>();
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            if (range.Prior is { Part.Status: not "boundary-unresolved" } ready)
            {
                inputs.Add(ready);
                continue;
            }
            int start = range.From;
            string reason = range.Prior?.Part.BoundaryReason ?? "Начало авторского раздела.";
            foreach (var cut in range.Cuts)
            {
                inputs.Add(Project(sections, range.Section, start, cut.Index, reason, "prepared"));
                (start, reason) = (cut.Index, cut.Reason);
            }
            inputs.Add(Project(sections, range.Section, start, range.To, reason, "prepared"));
        }
        return inputs.ToArray();
    }

    private sealed class Cut(int index, string reason, int[] candidates)
    {
        internal int Index { get; set; } = index;
        internal string Reason { get; set; } = reason;
        internal int[] Candidates { get; } = candidates;
    }

    private sealed record PartRange(int Section, int From, int To, Input? Prior, Cut[] Cuts);
    private sealed record Option(int Index, int Before, string Left, string Right);
    private sealed record BoundaryOptions(Cut Cut, int Before, Option Current, Option[] Alternatives);

    private static IEnumerable<BoundaryOptions> ReviewOptions(PartRange range, Unit[] units)
    {
        var original = range.Cuts.Select(c => c.Index).ToArray();
        for (int i = 0; i < original.Length; i++)
        {
            int current = original[i];
            // Disjoint neighborhoods prevent accepted moves from crossing or collapsing adjacent parts.
            int min = i == 0 ? range.From + 1 : (original[i - 1] + current) / 2 + 1;
            int max = i == original.Length - 1 ? range.To - 1 : (current + original[i + 1]) / 2;
            var cut = range.Cuts[i];
            var alternatives = cut.Candidates.Where(p => p >= min && p <= max && p != current)
                .OrderBy(p => Math.Abs(units[p].Rows[0].Start - units[current].Rows[0].Start))
                .Take(4).Order().Select(Describe).ToArray();
            if (alternatives.Length > 0) yield return new(cut, units[current].Rows[0].Paragraph, Describe(current), alternatives);
        }

        Option Describe(int i) => new(i, units[i].Rows[0].Paragraph,
            Excerpt(units[i - 1], suffix: true), Excerpt(units[i], suffix: false));
    }

    private static string Excerpt(Unit unit, bool suffix)
    {
        const int limit = 450;
        var text = string.Concat(unit.Rows.Select(r => r.Text)).Trim();
        if (text.Length <= limit) return text;
        if (suffix)
        {
            int start = text.Length - limit;
            return "…" + text[(char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
        }
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";
    }

    private static int[] Positions(Unit[] units) => Enumerable.Range(1, Math.Max(0, units.Length - 1))
        .Where(i => units[i - 1].Block.Id != units[i].Block.Id &&
            !units[i - 1].Rows.All(r => r.Heading) && !units[i].Rows.All(r => r.Heading)).ToArray();

    private static Input Project(Section[] sections, int index, int start, int end, string reason, string status)
    {
        var section = sections[index];
        var units = section.Units;
        var core = units[start..end].SelectMany(u => u.Rows).ToArray();
        var before = start == 0 && index > 0 && sections[index - 1].Component == section.Component
            ? sections[index - 1].Units[^1].Rows : units[Math.Max(0, start - 1)..start].SelectMany(u => u.Rows);
        var after = end == units.Length && index + 1 < sections.Length && sections[index + 1].Component == section.Component
            ? sections[index + 1].Units[0].Rows : units[end..Math.Min(units.Length, end + 1)].SelectMany(u => u.Rows);
        var context = before.TakeLast(3).Concat(after.Take(3)).ToArray();
        var part = new NonfictionPart($"{section.Component}:{core[0].Start}:{core[^1].End}", section.Component, section.Name,
            core[0].Paragraph, core[^1].Paragraph, core.Select(s => s.Id).ToArray(),
            units[start..end].Select(u => u.Block.Id).Distinct().ToArray(), context.Select(s => s.Id).ToArray(),
            reason, status);
        return new(part, core, context);
    }
}
