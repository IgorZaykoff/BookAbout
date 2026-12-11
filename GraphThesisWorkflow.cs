// Объединяет операции графовых тезисов и открывает сохранённые материалы этапов. Для чтения собирает
// текст вместе со ссылками на оригинал.

using System.Text.Json;
using BookForm.Providers;

namespace BookForm;

internal sealed class GraphThesisWorkflow(GraphThesisWorkflow.Options options,
    Func<string, CancellationToken, Task<string>> resolveWriter, Func<string, int, IThesisModel> openModel,
    Func<CancellationToken, Task<LocalModels>> loadCatalog, Action<TokenCharge>? onLunaCharge = null)
{
    // The temporary bypass covers preparation only. The final review still publishes the reader result.
    internal static bool PreparationChecksEnabled => false;

    internal sealed record Options(string Root, BookDocument Book, string Text, int Share, int Target,
        string Embedding, string Model, bool Remote, int Illustrations)
    {
        internal bool FastLocal { get; init; }
        internal string ProfileKey { get; init; } = "";
        internal bool? UsesLuna { get; init; }
    }

    internal enum Stage { Entities = 1, Dependencies, Structure, Plan, Writing, Review }
    internal sealed record Update(Stage Stage, string Message, int? Done = null, int? Total = null, string? Writer = null,
        bool Finished = false, bool Reused = false);
    internal sealed record Result(Stage Stage, bool Passed, string Message, ExperimentEntities.Result? Entities = null,
        ExperimentDependencyGraph.Graph? Graph = null, ExperimentRetellingPlan.Structure? Structure = null,
        ExperimentRetellingPlan.Plan? Plan = null, ExperimentRetellingText.Draft? Draft = null,
        ExperimentRetellingText.Review? Review = null);

    private static readonly JsonSerializerOptions PromptJson = new(Store.Json) { WriteIndented = false };
    private readonly string folder = Folder(options);
    private string RegistryPath => Path.Combine(folder, "entities.json");

    internal static string Folder(Options options)
    {
        var (root, book, text, share, target, embedding, model, _, _) = options;
        string identity = ExperimentEntities.Policy + "\n" + target + "\n" + model + "\n" + share + "\n" + text;
        identity += PromptCatalog.Revision(options.FastLocal ? PromptRoute.FastGraph : PromptRoute.Graph);
        if(options.ProfileKey.Length>0 && !options.ProfileKey.EndsWith("/Economy",StringComparison.Ordinal))
            identity=options.ProfileKey+"\n"+identity;
        string parent = LibraryCatalog.BookExperimentsFolder(root, ResultStore.BookId(book));
        if(options.FastLocal)return Path.Combine(parent,ResultStore.Hash(FastGraphTheses.Policy+"|"+identity));
        string legacy = Path.Combine(parent, ResultStore.Hash(identity));
        string current = Path.Combine(parent, ResultStore.Hash(identity + "\n" + embedding + "\n" + FragmentBoundaries.GraphPolicy));
        return embedding.Length == 0 && !Directory.Exists(current) && File.Exists(Path.Combine(legacy, "entities.json"))
            ? legacy : current;
    }

    internal static string? SavedGraph(string? path)
    {
        if (path == null) return null;
        string entities = Path.Combine(path, "entities.json");
        if (!File.Exists(entities)) return null;
        string graph = ExperimentDependencyGraph.ResultPath(path, ResultStore.Read<ExperimentEntities.Result>(entities));
        return File.Exists(graph) ? graph : null;
    }

    internal static bool PlanAvailable(string structureFile) => File.Exists(structureFile) &&
        ExperimentRetellingPlan.HasMaterial(ResultStore.Read<ExperimentRetellingPlan.Structure>(structureFile));

    // Фиксирует данные текущей публикации для ридера. После смены рабочей вкладки пакет должен по-прежнему
    // указывать на оригинал своей книги.
    internal static Func<ReaderPackage?>? CapturePackage(Options options)
    {
        if (SavedGraph(Folder(options)) is not { } graph) return null;
        string planFile = ExperimentRetellingPlan.PlanPath(graph, options.Illustrations);
        string bookFolder = Path.Combine(options.Root, "books", ResultStore.BookId(options.Book));
        return () =>
        {
            var plan = ResultStore.Read<ExperimentRetellingPlan.Plan>(planFile);
            var review = ResultStore.Read<ExperimentRetellingText.Review>(ExperimentRetellingText.AcceptedPath(planFile));
            return review.Passed && !ExperimentLeadIns.NeedsUpdate(review)
                ? ExperimentReaderPackage.Create(bookFolder, options.Book, options.Text, plan, review) : null;
        };
    }

    internal async Task<bool> Run(IProgress<Update> progress, IProgress<Result> results, CancellationToken token)
    {
        using var guard = ThesisProcessing.Acquire(options.Root);
        foreach (var stage in Enum.GetValues<Stage>())
        {
            token.ThrowIfCancellationRequested();
            if (Completed(stage))
            {
                progress.Report(new(stage, "Этап восстановлен из сохранённой работы.", Finished: true, Reused: true));
                continue;
            }
            var result = await Execute(stage, progress, token);
            results.Report(result);
            if (!result.Passed) return false;
            progress.Report(new(stage, result.Message, Finished: true));
        }
        progress.Report(new(Stage.Review, "Результат сохранён. Его можно открыть в ридере."));
        return true;
    }

    internal async Task<Result> RunStep(Stage stage, IProgress<Update> progress, CancellationToken token)
    {
        using var guard = ThesisProcessing.Acquire(options.Root);
        return await Execute(stage, progress, token);
    }

    private bool Completed(Stage stage)
    {
        if (stage == Stage.Entities) return File.Exists(RegistryPath);
        if (SavedGraph(folder) is not { } graph) return false;
        if (stage == Stage.Dependencies) return true;
        string structure = ExperimentRetellingPlan.StructurePath(graph);
        if (stage == Stage.Structure) return PlanAvailable(structure);
        string plan = ExperimentRetellingPlan.PlanPath(graph, options.Illustrations);
        if (stage == Stage.Plan) return File.Exists(plan);
        if (stage == Stage.Writing) return File.Exists(ExperimentRetellingText.DraftPath(plan));
        string accepted = ExperimentRetellingText.AcceptedPath(plan);
        return File.Exists(accepted) && ResultStore.Read<ExperimentRetellingText.Review>(accepted) is { Passed: true } review &&
            !ExperimentLeadIns.NeedsUpdate(review);
    }

    private async Task<Result> Execute(Stage stage, IProgress<Update> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string graphPath = stage >= Stage.Structure ? SavedGraph(folder) ??
            throw new InvalidDataException("Сначала постройте граф зависимостей.") : "";
        if (stage == Stage.Plan)
        {
            progress.Report(new(stage, "Разделяю обязательный материал и иллюстрации…", 0, 1));
            var structure = ResultStore.Read<ExperimentRetellingPlan.Structure>(ExperimentRetellingPlan.StructurePath(graphPath));
            var plan = ExperimentRetellingPlan.Select(structure, options.Illustrations, graphPath, options.FastLocal);
            ResultStore.Write(ExperimentRetellingPlan.PreferencePath(graphPath), options.Illustrations);
            progress.Report(new(stage, "Отбор и план сохранены.", 1, 1));
            return new(stage, true, "Отбор и план сохранены.", Plan: plan);
        }

        if(options.FastLocal)
        {
            bool paid=options.UsesLuna ?? options.ProfileKey.EndsWith("/Quality",StringComparison.Ordinal);
            using var fastAccounting=paid?RetellingAccounting.Begin(ExperimentCost.LedgerPath(folder,WorkModelSelection.Luna),onLunaCharge):null;
            using var stageAccounting=paid?RetellingAccounting.Route(stage switch
            {
                Stage.Writing => "experiment-writing", Stage.Review => "experiment-review", _ => "experiment-entities"
            },stage.ToString(),WorkModelSelection.Luna,folder):null;
            return await new FastGraphTheses(options,folder,resolveWriter,openModel).Execute(stage,graphPath,progress,token);
        }

        var fragments = stage == Stage.Entities
            ? await FragmentBoundaries.PrepareForGraph(options.Text, options.Share, options.Target, options.Root, options.Embedding,
                loadCatalog, new NonfictionWork.Progress<string>(message => progress.Report(new(stage, message))), token,
                reviewBoundaries: PreparationChecksEnabled)
            : null;
        progress.Report(new(stage, "Подключение к модели…"));
        string writer = options.ProfileKey.Length>0 ? options.ProfileKey : await resolveWriter(options.Model, token);
        progress.Report(new(stage, "Подключение к модели…", Writer: writer));
        await using var model = openModel(writer, 4000);
        Directory.CreateDirectory(folder);
        bool luna = options.UsesLuna ?? (ExperimentCost.IsLuna(options.Model) || options.ProfileKey.EndsWith("/Quality",StringComparison.Ordinal));
        if (luna) ExperimentCost.CapturePrior(folder);
        using var accounting = options.Remote || luna ? RetellingAccounting.Begin(ExperimentCost.LedgerPath(folder, luna?WorkModelSelection.Luna:options.Model),
            luna ? onLunaCharge : null) : null;
        (int Done, int Total) completed = default;
        var updates = new NonfictionWork.Progress<(int Done, int Total)>(state =>
        {
            completed = state;
            progress.Report(new(stage, $"Готово: {state.Done} из {state.Total}", state.Done, state.Total));
        });
        async Task<string> Ask(string operation, string system, string input, CancellationToken ct)
        {
            string requestStatus = completed.Total > 0
                ? $"Готово {completed.Done} из {completed.Total} · жду ответ модели…"
                : "Жду ответ модели…";
            progress.Report(new(stage, requestStatus));
            using var route = RetellingAccounting.Route(stage switch
            {
                Stage.Dependencies => "experiment-dependencies", Stage.Structure => "experiment-structure",
                Stage.Writing => "experiment-writing", Stage.Review => "experiment-review", _ => "experiment-entities"
            }, operation, LlmProviderOption.ModelId(writer), operation);
            using var payload = JsonDocument.Parse(input);
            string message = JsonSerializer.Serialize(payload.RootElement, PromptJson);
            var updates = new NonfictionWork.Progress<ProgressInfo>(state =>
            {
                if (state.Message.StartsWith("OpenAI формирует ответ:", StringComparison.Ordinal) &&
                    !state.Message.StartsWith("OpenAI формирует ответ: 0 ", StringComparison.Ordinal))
                    progress.Report(new(stage, requestStatus + " " + state.Message));
            });
            return await WithFragmentRetry(operation, () => model.Ask(operation, system, message, 4000, folder, ct, updates, input),
                note => progress.Report(new(stage, note)), ct);
        }

        if (stage == Stage.Entities)
        {
            var registry = await ExperimentEntities.Run(options.Text, options.Share, options.Model, folder,
                Ask, updates, token, fragments, await model.WorkersFor("experiment-entities-1", token));
            return new(stage, true, $"Сущностей: {registry.Entities.Length}. Реестр сохранён." +
                (registry.Rejected.Length == 0 ? "" : $" Отклонено карточек: {registry.Rejected.Length}."), Entities: registry);
        }
        if (stage == Stage.Dependencies)
        {
            var registry = ResultStore.Read<ExperimentEntities.Result>(RegistryPath);
            registry=SourcePreflight.PrepareRegistry(registry,options.Text,RegistryPath);
            var graph = await ExperimentDependencyGraph.Run(options.Text, registry, folder,
                Ask, updates, token, await model.WorkersFor("graph-local-1", token));
            return new(stage, graph.Nodes.Length > 0,
                $"Шагов объяснения: {graph.Nodes.Length}. Связей: {graph.Edges.Length}. Граф сохранён." +
                (graph.Rejected == 0 ? "" : $" Отклонено записей: {graph.Rejected}."), Graph: graph);
        }
        if (stage == Stage.Structure)
        {
            var registry = ResultStore.Read<ExperimentEntities.Result>(RegistryPath);
            var graph = ResultStore.Read<ExperimentDependencyGraph.Graph>(graphPath);
            graph=SourcePreflight.PrepareGraph(graph,options.Text,registry.SourceEnd,graphPath);
            var structure = await ExperimentRetellingPlan.Form(options.Text, registry, graph, graphPath, Ask, updates, token,
                clarifyRoles: PreparationChecksEnabled, workers: await model.WorkersFor("structure-1", token));
            int unresolved = structure.Sections.SelectMany(s => s.Groups).SelectMany(g => g.Items)
                .Count(item => !string.IsNullOrWhiteSpace(item.Uncertainty));
            return new(stage, ExperimentRetellingPlan.HasMaterial(structure),
                $"Структура сохранена. Тезисов: {structure.Sections.Sum(s => s.Groups.Length)}." +
                (unresolved == 0 ? "" : $" Спорных ролей: {unresolved}."), Structure: structure);
        }

        string planFile = ExperimentRetellingPlan.PlanPath(graphPath, options.Illustrations);
        var selected = SourcePreflight.PreparePlan(ResultStore.Read<ExperimentRetellingPlan.Plan>(planFile),options.Text,planFile);
        if (stage == Stage.Writing)
        {
            var draft = await ExperimentRetellingText.Write(selected, planFile, Ask, updates, token, await model.WorkersFor("theses-write-0001", token));
            return new(stage, true, $"Тезисный текст написан. Частей: {draft.Parts.Length}.", Plan: selected, Draft: draft);
        }

        string accepted = ExperimentRetellingText.AcceptedPath(planFile);
        var review = File.Exists(accepted) ? ResultStore.Read<ExperimentRetellingText.Review>(accepted) : null;
        if (review is not { Passed: true })
        {
            var draft = ResultStore.Read<ExperimentRetellingText.Draft>(ExperimentRetellingText.DraftPath(planFile));
            review = await ExperimentRetellingText.Verify(selected, draft, planFile, Ask, updates, token, options.Text, options.Book.Author);
        }
        if (ExperimentLeadIns.NeedsUpdate(review))
            review = await ExperimentLeadIns.Add(options.Text, selected, ResultStore.Read<ExperimentDependencyGraph.Graph>(graphPath),
                review, planFile, Ask, updates, token, options.Book.Author, await model.WorkersFor("theses-lead-v2-check-0001", token));
        return new(stage, review.Passed && !ExperimentLeadIns.NeedsUpdate(review), review.Passed
            ? $"Тезисный результат готов. Тезисов: {selected.Sections.Sum(s => s.Groups.Length)}. Подводок: {review.LeadIns?.Length ?? 0}."
            : $"Осталось замечаний: {review.Issues.Length}. Этап 6 продолжит правку с этих мест.", Plan: selected, Review: review);
    }
    internal static async Task<string> WithFragmentRetry(string operation, Func<Task<string>> ask,
        Action<string> report, CancellationToken token)
    {
        const int limit = 3;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await ask(); }
            catch (IncompleteResponseException error) when (attempt < limit &&
                error.Reason is "repetition" or "connection_closed" or "empty_output")
            {
                token.ThrowIfCancellationRequested();
                AppLog.Write("graph.fragment.retry", new { operation, reason = error.Reason, attempt = attempt + 1, limit });
                report($"Незавершённый ответ · {operation} · повтор запроса, попытка {attempt + 1} из {limit}.");
            }
        }
    }
}
