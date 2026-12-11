// Связывает разметку границ и написание тезисов по фрагментам. Единая последовательность используется
// интерфейсом и автономными проверками.

using System.Text.Json;

namespace BookForm;

internal sealed partial class FragmentThesisWorkflow(
    Func<string, CancellationToken, Task<string>> resolveWriter,
    Func<string, int, int?, IThesisModel> openModel)
{
    internal sealed record ReviewExchange(string Prompt, string Input, string? Answer);
    internal sealed record Rejection(FragmentDrafts.Work Work, string Range, string Step, string Reason, ReviewExchange Exchange);
    internal sealed record Update(string? Message = null, int? Number = null, FragmentDrafts.Size? Size = null, Rejection? Rejection = null);
    internal sealed record DraftState(string Writer, FragmentDrafts.Work[] Work, NonfictionPartReading.Candidate?[] Drafts);
    internal sealed record DraftUpdate(string Message, DraftState? State = null, int? Index = null, string? Writer = null);
    internal sealed record Options(string Root, string PreparationFolder, BookDocument Book, string Text,
        FragmentSession Session, string Embedding, string Writer, FragmentTextLimits Limits);
    internal sealed record BoundaryUpdate(FragmentSession? Session = null, FragmentBoundaries.Plan? Plan = null);
    internal sealed record BoundaryResult(FragmentSession Session, FragmentBoundaries.Plan Plan, int Paragraphs, int End);

    internal async Task<bool> Run(Options options, Func<CancellationToken, Task<LocalModels>> loadCatalog,
        IProgress<BoundaryUpdate> boundaries, IProgress<DraftUpdate> drafts, IProgress<Update> progress,
        Action literaryStarted, CancellationToken token)
    {
        using var guard = ThesisProcessing.Acquire(options.Root);
        MelloMeter.Current?.Report("Границы фрагментов","Определяю границы");
        var boundary = await Boundaries(options, loadCatalog, boundaries,
            new NonfictionWork.Progress<string>(message => progress.Report(new(message))), token);
        if (boundary.Plan.Final.Length == 0) return false;
        MelloMeter.Current?.Report("Черновик тезисов","Подготовка черновика",0,boundary.Plan.Final.Length, "фрагментов");
        var state = await Draft(options.Text, boundary.Plan, options.PreparationFolder, options.Writer,
            boundary.Session, options.Limits, drafts, token);
        if (state.Drafts.Any(draft => draft == null)) return false;
        MelloMeter.Current?.Report("Проверка тезисов","Сверяю тезисы с оригиналом",0,state.Work.Length,"фрагментов");
        if (!await Review(state.Writer, state.Work, state.Drafts, options.Limits, true, progress, token)) return false;
        MelloMeter.Current?.Report("Литературная редактура","Готовлю окончательный текст",0,state.Work.Length,"фрагментов");
        literaryStarted();
        return await Literary(options.Book, Path.GetDirectoryName(options.PreparationFolder)!, state.Writer,
            state.Work, options.Limits, true, progress, token);
    }

    internal static async Task<BoundaryResult> Boundaries(Options options, Func<CancellationToken, Task<LocalModels>> loadCatalog,
        IProgress<BoundaryUpdate> updates, IProgress<string> messages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var paragraphs = FragmentBoundaries.Scope(options.Text, options.Session.Share);
        if (paragraphs.Length == 0) throw new InvalidDataException("В выбранной части книги нет текста.");
        var session = options.Session;
        if (session.Embedding.Length > 0 && session.Reviewer.Length > 0 &&
            (options.Embedding.Length == 0 || options.Embedding == session.Embedding))
        {
            var cache = FragmentBoundaries.Location(options.Text, paragraphs[^1].End, session.Target, options.Root, session.Embedding, session.Reviewer);
            var saved = await FragmentBoundaries.Restore(options.Text, paragraphs, session.Target, cache, token);
            if (saved is { Complete: true } && !saved.Plan.Reasons.Any(r => r.Contains("превышают окно Gemma", StringComparison.Ordinal)))
                return Publish(saved.Plan);
        }

        messages.Report("Подключаюсь к локальным моделям…");
        var catalog = await loadCatalog(token);
        string embedding = options.Embedding.Length > 0 ? options.Embedding : catalog.Embedding.FirstOrDefault()?.Id
            ?? throw new InvalidOperationException("В LM Studio не установлена модель эмбеддингов.");
        session = session with { Embedding = embedding, Reviewer = StageModels.Resolve("@gemma4:12b", catalog.Language) };
        session.Save(options.PreparationFolder);
        updates.Report(new(Session: session));
        var plan = await FragmentBoundaries.Run(options.Text, paragraphs, session.Target, options.Root, session.Embedding,
            session.Reviewer, preview => updates.Report(new(Plan: preview)), messages, token);
        return Publish(plan);

        BoundaryResult Publish(FragmentBoundaries.Plan plan)
        {
            updates.Report(new(session, plan));
            return new(session, plan, paragraphs.Length, paragraphs[^1].End);
        }
    }

    internal async Task<DraftState> Draft(string text, FragmentBoundaries.Plan plan, string preparationFolder,
        string requestedWriter, FragmentSession session, FragmentTextLimits limits, IProgress<DraftUpdate> progress, CancellationToken token)
    {
        var check=new SourcePreflight(text);
        foreach(var f in plan.Final)check.Slice(f.Start,f.End,$"абзацы {f.First}–{f.After}");
        check.Save(Path.Combine(preparationFolder,"fragment-source-preflight.json"));
        progress.Report(new("Черновик тезисов · подключение к модели…"));
        string writer = await resolveWriter(requestedWriter, token);
        (session with { Writer = writer }).Save(preparationFolder);
        progress.Report(new("Черновик тезисов · проверяю сохранённые части…", Writer: writer));
        var work = FragmentDrafts.Prepare(text, plan, Path.Combine(preparationFolder, "fragment-drafts"), writer);
        var drafts = work.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            return FragmentDrafts.Restore(item, limits);
        }).ToArray();
        var state = new DraftState(writer, work, drafts);
        int saved = drafts.Count(draft => draft != null);
        var pending = Enumerable.Range(0, work.Length).Where(i => drafts[i] == null).ToArray();
        MelloMeter.Current?.Detail("Черновик тезисов · сохранённые фрагменты", saved, work.Length);
        progress.Report(new($"Черновик тезисов · сохранено {saved} из {work.Length}.", state));
        if (pending.Length == 0) return state;
        await using var model = openModel(writer, 4096, 3);
        await Parallel.ForEachAsync(pending, new ParallelOptions
        {
            MaxDegreeOfParallelism = await model.WorkersFor("thesis-fragment-draft", token),
            CancellationToken = token
        }, async (i, ct) =>
        {
            progress.Report(new($"Черновик тезисов · фрагмент {i+1} · сохранено {Volatile.Read(ref saved)} из {work.Length}."));
            try
            {
                string requests = Path.ChangeExtension(work[i].File, "requests");
                drafts[i] = await FragmentDrafts.Generate(work[i], (prompt, input, t) => FragmentDrafts.Read(
                    (system, json, cancel) => model.Ask("thesis-fragment-draft", system, json, 4096, requests, cancel),
                    prompt, input, t), ct, limits: limits, edit: (operation, prompt, input, output, t) =>
                    model.Ask(operation, prompt, JsonSerializer.Serialize(input, NonfictionGraphModels.Json), output, requests, t));
                int completed = Interlocked.Increment(ref saved);
                MelloMeter.Current?.Detail("Черновик тезисов · получен очередной фрагмент", completed, work.Length);
                progress.Report(new($"Черновик тезисов · фрагмент {i+1} · сохранено {completed} из {work.Length}.", Index: i));
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Фрагмент {i+1}, абз. {plan.Final[i].First}–{plan.Final[i].After-1}. {error.Message}", error);
            }
        });
        return state;
    }
}
