// Проводит книгу через стадии от индекса оригинала до готового изложения. Сохранённые материалы
// открываются по этапам, включая остановку по денежному лимиту.

using System.Text.Json;

namespace BookForm;

internal static class NonfictionGraphPipeline
{
    internal const string Original = "graph/offline", Hybrid = "graph/luna-terra";
    internal const decimal DefaultLimit = .10m;
    internal static bool IsGraph(string identity) => identity is Original or Hybrid;

    internal sealed record Preparation(string EmbeddingModel, ChunkSettings Settings,
        Func<NonfictionParts.Section[], CancellationToken, Task<Dictionary<int, double>>> Score,
        IKinshipModel? Reader, string ReaderIdentity)
    {
        internal bool Literary { get; init; }
        internal IKinshipModel? Writer { get; init; }
        internal string WriterIdentity { get; init; } = "";
        internal bool RepairResponses { get; init; }
        internal bool FinalLiterary { get; init; }
        internal bool Unchecked { get; init; }
        internal bool BlockDrafts { get; init; }
    }

    [BookPrompt(PromptRoute.Fragments | PromptRoute.ScienceTools, "Написание · стиль изложения научпопа")]
    internal const string LiteraryStyle = """

        Пиши тезисы ясным, хорошим литературным языком. Каждый тезис — самостоятельное утверждение, которое
        читатель поймёт с первого чтения. Предпочитай точные глаголы, живой синтаксис и понятные слова.
        Избегай канцелярита, метатекста о фрагменте и абстракций, которых у автора нет. Сохраняй его интонацию,
        степень уверенности и границы вывода. Не добавляй свои объяснения как слова автора.
        Подводка — деталь transition, связанная с номером тезиса и со своими ссылками. Пиши её только тогда,
        когда она помогает понять тезис. Пример, довод и оговорку формулируй отдельными деталями со своими опорами.
        """;

    // Передаёт управление стадиям по порядку и возвращает состояние остановившейся книги. Это даёт
    // вызывающему коду возможность показать причину и продолжить позже.
    internal static async Task<RetellingResult> RunAll(string root, BookDocument book, string identity, decimal limit,
        NonfictionGraphModels.Generate? generate, CancellationToken token, Preparation preparation,
        Action<RetellingResult>? updated = null, IProgress<ProcessingProgress>? progress = null,
        Action<NonfictionWorkStage>? stageChanged = null)
    {
        RetellingResult? result = null;
        foreach (var stage in Enum.GetValues<NonfictionWorkStage>())
        {
            // Финальная литературная редактура зависит от параметров запуска. Порядок остальных снимков
            // сохраняется при обоих вариантах.
            if(stage==NonfictionWorkStage.Literary && !preparation.FinalLiterary)continue;
            token.ThrowIfCancellationRequested();
            stageChanged?.Invoke(stage);
            string label = $"Этап {(int)stage + 1}/{(preparation.FinalLiterary?5:4)} · {NonfictionWork.Label(stage)}";
            progress?.Report(new(label + " · проверяю сохранённые результаты", 0, 0));
            var detail = new NonfictionWork.Progress<ProcessingProgress>(p =>
                progress?.Report(p with { Stage = label + " · " + p.Stage, Step = stage.ToString() }));
            result = stage==NonfictionWorkStage.Literary
                ? await NonfictionLiteraryPass.Run(root,book,identity,limit,generate,token,preparation,result!,updated,detail)
                : await Run(root, book, identity, limit, generate, token, null, updated, preparation, stage, detail);
            if (result.Nonfiction?.LiteraryPolicy == NonfictionUnchecked.Policy) return result;
            // Стадия может вернуть пригодный частичный результат вместе с причиной остановки. В этом состоянии
            // переход к следующей стадии был бы преждевременным.
            if (result.Nonfiction?.GraphRun?.RunStatus is { StopCode: not null } stopped)
            {
                progress?.Report(new(stopped.Summary, 0, 0) { Step = stage.ToString() });
                return result;
            }
            progress?.Report(new(label + " · материал сохранён", 0, 0) { Step = stage.ToString() });
            if (stage == NonfictionWorkStage.Draft &&
                result.Nonfiction?.SemanticParts?.Any(p => p.Status == "draft") != true)
                return result;
        }
        return result!;
    }

    // Различает чтение готового этапа и выполнение отсутствующей работы. Снимок стадии содержит данные для
    // открытия материала рядом с оригиналом.
    internal static async Task<RetellingResult> Run(string root, BookDocument book, string identity, decimal limit,
        NonfictionGraphModels.Generate? generate, CancellationToken token, IProgress<string>? progress = null,
        Action<RetellingResult>? updated = null, Preparation? preparation = null, NonfictionWorkStage? stage = null,
        IProgress<ProcessingProgress>? measured = null)
    {
        int completed = 0, total = 0;
        string currentStep = "Подготовка";
        NonfictionGraphModels? models = null;
        string? boundaryBudgetText = null;
        void Report(string text)
        {
            currentStep = text;
            string detail = text + (models == null ? "" : "\r\n" + models.Status("").BudgetText);
            progress?.Report(detail);
            measured?.Report(new(detail, completed, total));
        }
        if (!IsGraph(identity) || limit < 0) throw new ArgumentOutOfRangeException(nameof(identity));
        token.ThrowIfCancellationRequested();
        string folder = NonfictionWork.Workspace(root, book, identity);
        string? lunaFolder = identity == Original && preparation?.Literary == true
            ? NonfictionWork.Workspace(root, book, Hybrid) : null;
        string resultPath = Path.Combine(folder, "result.json");
        string path = stage.HasValue ? NonfictionWork.Snapshot(folder, stage.Value) : resultPath;
        string planPath = Path.Combine(folder, "working", "part-plan.json");
        using var gate = await RequestExecutor.Lock(folder, token);
        Directory.CreateDirectory(folder);
        using var runLock = new FileStream(Path.Combine(folder, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string bookFolder = ResultStore.SaveBook(root, book);
        var (sources, limitations) = NonfictionSourceIndex.Build(book, Path.Combine(bookFolder, "source.fb2"));
        NonfictionSourceIndex.Validate(book, sources);
        var structure = NonfictionParts.Assemble(book, bookFolder, sources);
        string inputs = SignificanceSession.Hash(new
        {
            Nonfiction.PartsPolicy, preparation?.EmbeddingModel, preparation?.Settings, preparation?.ReaderIdentity,
            Units = structure.Select(s => s.Units.Select(u => new { u.Block, u.Rows[0].Id }))
        });
        if (stage == null && File.Exists(path))
        {
            var saved = LibraryCatalog.ReadResult(path);
            if (saved.Nonfiction?.InputsHash == inputs && Nonfiction.Ready(saved))
            {
                updated?.Invoke(saved);
                return saved;
            }
        }

        // The user's explicit book limit is authoritative, including a raised limit on resume.
        if (identity != Hybrid) limit = 0;

        using var accounting = RetellingAccounting.Begin(folder);
        ResultStore.Write(Path.Combine(Path.GetDirectoryName(folder)!, "run-info.json"), new
        {
            Version = Nonfiction.PartsVersion, BookId = ResultStore.BookId(book),
            Fingerprint = NonfictionSourceIndex.Fingerprint(book), provider = "Научпоп", model = identity,
            Stages = new LibraryStage[]
            {
                new("nf-parts", "Границы и адреса частей", "На компьютере", preparation?.EmbeddingModel ?? ""),
                preparation?.Literary == true
                    ? new("nf-read", "Литературные тезисы", identity == Hybrid ? "GPT API" : "LM Studio", preparation.WriterIdentity)
                    : new("nf-read", "Смысловой разбор", preparation?.Reader is null ? "GPT API" : "LM Studio",
                        preparation?.ReaderIdentity ?? StageModels.Luna),
                preparation?.Literary == true
                    ? new("nf-review", "Редактура и пометки о сомнениях", identity == Hybrid ? "GPT API" : "LM Studio", preparation.WriterIdentity)
                    : new("nf-review", "Правка и проверка разбора", identity == Hybrid ? "LM Studio / GPT API" : "LM Studio",
                        identity == Hybrid ? StageModels.Luna : preparation?.ReaderIdentity ?? "")
            }
        });
        models = identity == Hybrid && generate != null ? new NonfictionGraphModels(folder, limit, generate, preparation?.RepairResponses == true) : null;
        models?.Restore();
        var edition = new Dictionary<string, NonfictionPartReading.Edition>();
        var issues = new Dictionary<string, string>();
        var verified = new Dictionary<string, string>();
        var checkpoints = new Dictionary<string, string>();
        var deferred = new Dictionary<string, NonfictionDeferredFragment>();
        bool localUnavailable = false;
        string? localStopReason = null;
        bool literary = preparation?.Literary == true;
        bool writing = stage is NonfictionWorkStage.Draft or NonfictionWorkStage.Review;
        bool canRead = preparation?.Reader != null || models != null || preparation?.Writer != null;
        Report("Сверяю авторские разделы, блоки диалога и векторные окна.");
        if (stage == NonfictionWorkStage.Index || ((stage == null || stage == NonfictionWorkStage.Parts) && !File.Exists(path)))
        {
            var outline = NonfictionParts.Outline(structure);
            var opening = WriteProjection(outline);
            updated?.Invoke(opening);
            if (stage == NonfictionWorkStage.Index) return opening;
        }

        NonfictionParts.Input[] parts;
        PartPlan? reusablePlan = File.Exists(planPath) ? ResultStore.Read<PartPlan>(planPath) : null;
        bool Compatible(PartPlan? plan) => plan?.Inputs == inputs &&
            plan.Parts.SelectMany(p => p.Sources).SequenceEqual(sources.Select(s => s.Id));
        // При смене исполнителя проверяем ранее подготовленные границы. Совместимый план позволяет продолжать
        // с той же разбивкой и адресами оригинала.
        if (stage == NonfictionWorkStage.Parts && lunaFolder != null &&
            !new[] { Path.Combine(folder, "working", "drafts"), Path.Combine(folder, "parts") }
                .Any(d => Directory.Exists(d) && Directory.EnumerateFiles(d, "*.json").Any()))
        {
            string lunaPlanPath = Path.Combine(lunaFolder, "working", "part-plan.json");
            if (File.Exists(lunaPlanPath))
            {
                var lunaPlan = ResultStore.Read<PartPlan>(lunaPlanPath);
                if (Compatible(lunaPlan) && lunaPlan.Parts.All(p => p.Status == "prepared") &&
                    lunaPlan.Parts.Any(p => File.Exists(PreviousDraftPath(PartKey(p)))))
                {
                    reusablePlan = lunaPlan;
                    Report("Использую разметку Luna, к которой привязаны сохранённые черновики.");
                }
            }
        }
        bool compatible = Compatible(reusablePlan);
        NonfictionParts.Input[] restored = [];
        if (compatible)
        {
            var byId = sources.ToDictionary(r => r.Id);
            restored = reusablePlan!.Parts.Select(p => new NonfictionParts.Input(p,
                p.Sources.Select(id => byId[id]).ToArray(), p.Context.Select(id => byId[id]).ToArray())).ToArray();
        }
        if (stage is NonfictionWorkStage.Draft or NonfictionWorkStage.Review ||
            compatible && restored.All(p => p.Part.Status != "boundary-unresolved"))
        {
            if (reusablePlan == null)
                throw new InvalidDataException("Сначала запустите этап «Границы смысловых частей».");
            if (!compatible)
                throw new InvalidDataException("Настройки подготовки или разметка изменились. Повторите этап «Границы смысловых частей».");
            parts = restored;
            Report($"Использую сохранённую разметку: {parts.Length} частей.");
            if (stage == NonfictionWorkStage.Parts) return SavePlan(parts);
        }
        else
        {
            var pending = restored.Where(p => p.Part.Status == "boundary-unresolved").Select(p => p.Rows[0].Id).ToHashSet();
            var sectionsToScore = compatible ? structure.Where(s => s.Units.Any(u => pending.Contains(u.Rows[0].Id))).ToArray() : structure;
            Report("Определяю смысловые перепады по локальным эмбеддингам.");
            var scores = preparation == null ? new Dictionary<int, double>() : await preparation.Score(sectionsToScore, token);
            boundaryBudgetText = models?.Status("").BudgetText;
            var reader = preparation?.Reader;
            parts = await NonfictionParts.Divide(structure, scores, preparation?.Settings ?? new ChunkSettings(),
                restored, token, reader == null || preparation?.Unchecked == true ? null : ReviewBoundaries, reader?.Parallelism ?? 1);
            Report($"Размечено частей: {parts.Length}. Уточнено Gemma: {parts.Count(p => p.Part.BoundaryReason.StartsWith("Уточнение Gemma", StringComparison.Ordinal))}.");
            if (stage == NonfictionWorkStage.Parts) return SavePlan(parts);
        }

        RetellingResult SavePlan(NonfictionParts.Input[] current)
        {
            ResultStore.Write(planPath, new PartPlan(inputs, current.Select(p => p.Part).ToArray()));
            var saved = WriteProjection(current);
            updated?.Invoke(saved);
            return saved;
        }

        if (preparation?.Unchecked == true && stage == NonfictionWorkStage.Draft && preparation.Writer is {} uncheckedWriter)
        {
            var direct = await NonfictionUnchecked.Run(folder,book,inputs,sources,parts,uncheckedWriter,preparation.WriterIdentity,token,measured);
            ResultStore.Write(resultPath,direct);
            ResultStore.Text(Path.Combine(folder,"retelling.txt"),direct.Text);
            updated?.Invoke(direct);
            return direct;
        }

        string deferredFolder = Path.Combine(folder, "deferred");
        var partIds = parts.Select(p => p.Part.Id).ToHashSet();
        if (Directory.Exists(deferredFolder))
            foreach (string file in Directory.EnumerateFiles(deferredFolder, "*.json"))
            {
                var item = ResultStore.Read<NonfictionDeferredFragment>(file);
                if (partIds.Contains(item.PartId) && NonfictionGraphModels.IsDeferredActive(folder, item))
                    deferred[item.RequestKey] = item;
            }

        int imported = 0;
        var blockReviews=new HashSet<string>();
        for (int i = 0; i < parts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var part = parts[i];
            string key = PartKey(part.Part);
            string checkpoint = Path.Combine(folder, "parts",
                (stage == NonfictionWorkStage.Review ? AuditKey(key) : key) + ".json");
            string draft = DraftPath(key);
            bool blockReview=false;
            if(stage==NonfictionWorkStage.Review && preparation?.BlockDrafts==true && File.Exists(draft))
            {
                var stored=ResultStore.Read<NonfictionPartReading.Candidate>(draft);
                bool hasPreviousCheck=lunaFolder!=null && File.Exists(Path.Combine(lunaFolder,"parts",AuditKey(key,StageModels.Luna)+".json"));
                blockReview=stored.BlockDraft || stored.Edition.Reading.Links is [] && !File.Exists(checkpoint) &&
                    !hasPreviousCheck && !File.Exists(RevisionPath(key)) && NonfictionPartReading.Matches(part,stored);
                if(blockReview)
                {
                    blockReviews.Add(part.Part.Id);
                    checkpoint=Path.Combine(folder,"parts",SignificanceSession.Hash(new {key,format="blocks1",stored.Edition.Reading,NonfictionPartAudit.BlockReviewPrompt})+".json");
                }
            }
            if (writing && lunaFolder != null && !File.Exists(draft) && File.Exists(PreviousDraftPath(key)))
            {
                var previous = ResultStore.Read<NonfictionPartReading.Candidate>(PreviousDraftPath(key));
                if (NonfictionPartReading.Matches(part, previous))
                {
                    ResultStore.Write(draft, previous);
                    imported++;
                }
            }
            if (stage == NonfictionWorkStage.Review && !blockReview && lunaFolder != null && !File.Exists(checkpoint))
            {
                string previousCheck = Path.Combine(lunaFolder, "parts", AuditKey(key, StageModels.Luna) + ".json");
                if (File.Exists(previousCheck))
                {
                    var previous = ResultStore.Read<CheckedPart>(previousCheck);
                    if (MatchesChecked(part, previous)) ResultStore.Write(checkpoint, previous);
                }
            }
            checkpoints.Add(part.Part.Id, stage == NonfictionWorkStage.Draft ? draft : checkpoint);
            // Готовый черновик и завершённая проверка хранятся отдельно. Для продолжения написания достаточно
            // первого, для публикации нужны данные проверки.
            if (stage == NonfictionWorkStage.Draft && File.Exists(draft))
            {
                var candidate = ResultStore.Read<NonfictionPartReading.Candidate>(draft);
                if(!candidate.BlockDraft || NonfictionPartReading.Matches(part,candidate))
                {
                    edition.Add(part.Part.Id, candidate.Edition);
                    verified.Add(part.Part.Id, "Черновик сохранён. Требуется смысловая проверка.");
                }
            }
            else if (stage != NonfictionWorkStage.Draft && File.Exists(checkpoint))
            {
                var saved = ResultStore.Read<CheckedPart>(checkpoint);
                if (MatchesChecked(part, saved) && (!blockReview || NonfictionBlockDraft.ComparisonIssue(part,saved.Edition.Reading)==null))
                {
                    edition.Add(part.Part.Id, saved.Edition);
                    verified.Add(part.Part.Id, saved.Reason);
                }
            }
        }
        if (imported > 0) Report($"Восстановлено черновиков Luna: {imported}.");
        if (stage == NonfictionWorkStage.Review && !parts.Any(p => File.Exists(DraftPath(PartKey(p.Part)))))
            throw new InvalidDataException(literary ? "Сначала создайте черновик тезисов выбранной моделью."
                : "Сначала запустите этап «Черновик тезисов».");

        // A saved checkpoint proves that an older deferred request no longer blocks this part.
        foreach (var item in deferred.Values.ToArray())
            if (edition.ContainsKey(item.PartId) || stage == NonfictionWorkStage.Review &&
                item.Stage == NonfictionWorkStage.Draft.ToString() &&
                parts.Any(p => p.Part.Id == item.PartId && File.Exists(DraftPath(PartKey(p.Part)))))
                deferred.Remove(item.RequestKey);

        total = parts.Length;
        completed = edition.Count;
        Report($"Сохранено частей: {completed} из {total}; продолжаю оставшиеся.");
        var prepared = Save();
        updated?.Invoke(prepared);
        if (!canRead) return prepared;
        int retained = edition.Count;

        if (identity == Original && writing && (literary ? preparation?.Writer : preparation?.Reader) is { } localWriter &&
            parts.Any(p => !edition.ContainsKey(p.Part.Id) && p.Part.Status == "prepared" &&
                (stage == NonfictionWorkStage.Draft || File.Exists(DraftPath(PartKey(p.Part))))))
        {
            Report("Освобождаю память LM Studio и проверяю готовность Gemma.");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(GenerationTimeouts.Startup);
            try { await localWriter.GetBudgetAsync(startup.Token); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or
                    TimeoutException or OperationCanceledException or JsonException)
            {
                localUnavailable = true;
                localStopReason = error is TimeoutException or OperationCanceledException
                    ? "Gemma не загрузилась в LM Studio за отведённое время."
                    : "Не удалось подготовить Gemma в LM Studio. " + AppLog.Redact(error.Message);
                AppLog.Write("nonfiction.writer.unavailable", error: error);
            }
        }
        try
        {
            if (identity == Original && literary && stage == NonfictionWorkStage.Draft &&
                preparation?.Writer is { Parallelism: > 1 } parallelWriter && deferred.Count == 0)
                await DraftInParallel(parallelWriter.Parallelism);
            else
                await AnalyzeRemaining();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && edition.Count > retained)
        {
            var partial = Save();
            updated?.Invoke(partial);
            throw;
        }
        completed = edition.Count;
        Report(localStopReason ?? $"Этап завершён. Сохранено частей: {completed} из {total}.");
        var result = Save();
        if (stage == NonfictionWorkStage.Review && Nonfiction.Ready(result) && preparation?.FinalLiterary != true)
        {
            ResultStore.Text(Path.Combine(folder, "retelling.txt"), result.Text);
            ResultStore.Write(resultPath, result);
        }
        updated?.Invoke(result);
        return result;

        static bool MatchesChecked(NonfictionParts.Input part, CheckedPart saved) =>
            saved.Edition.Part.Id == part.Part.Id &&
            saved.Edition.ReferenceIds.SequenceEqual(part.Rows.Concat(part.Context).Select(r => r.Id));
        string PartKey(NonfictionPart part) => SignificanceSession.Hash(new { inputs, Part = part });
        string WritingKey(string key, string? writer = null) => preparation?.Literary == true
            ? SignificanceSession.Hash(new { key, WriterIdentity = writer ?? preparation.WriterIdentity, LiteraryStyle }) : key;
        string DraftPath(string key) => Path.Combine(folder, "working", "drafts", WritingKey(key) + ".json");
        string PreviousDraftPath(string key) => Path.Combine(lunaFolder!, "working", "drafts", WritingKey(key, StageModels.Luna) + ".json");
        string RevisionKey(string key, string? writer = null) => SignificanceSession.Hash(new { key = WritingKey(key, writer), NonfictionPartReading.RevisionPrompt, Version = 1 });
        string AuditKey(string key, string? writer = null) => SignificanceSession.Hash(new
            { Revision = RevisionKey(key, writer), Prompt = literary ? NonfictionPartAudit.DoubtPrompt : NonfictionPartAudit.Prompt });
        string RevisionPath(string key) => Path.Combine(folder, "working", "revisions", RevisionKey(key) + ".json");

        // Задания относятся к конкретным частям плана. По окончании их тексты собираются по принадлежности к
        // части, независимо от порядка готовности.
        async Task DraftInParallel(int workers)
        {
            if (Volatile.Read(ref localUnavailable)) return;
            var pending = parts.Select((part, index) => (part, index))
                .Where(p => p.part.Part.Status == "prepared" && !edition.ContainsKey(p.part.Part.Id)).ToArray();
            Report($"Черновики Gemma · до {workers} параллельных запросов. Сохранено частей: {completed} из {total}.");
            await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token },
                async (work, ct) =>
                {
                    if (Volatile.Read(ref localUnavailable)) return;
                    string step = PartStep(work.part, work.index, "Черновик тезисов");
                    await DraftPart(work.part, (prompt, data, requestToken) =>
                        Ask<NonfictionPartReading.Reading>(prompt + LiteraryStyle, data, 3500, "nf-read", requestToken,
                            boundaryStep: step, localOnly: true), ct);
                });
        }

        async Task DraftPart(NonfictionParts.Input part, NonfictionPartReading.Read read, CancellationToken ct)
        {
            bool blocks = identity == Original && literary && preparation?.BlockDrafts == true;
            var (candidate, reason) = blocks
                ? await NonfictionBlockDraft.Draft(part, (prompt, data, requestToken) =>
                    Ask<NonfictionBlockDraft.Reply>(prompt, data, 3500, "nf-read", requestToken, localOnly: true), ct, preparation?.Writer,
                    Path.Combine(folder,"working","block-results",Path.GetFileNameWithoutExtension(checkpoints[part.Part.Id])))
                : await NonfictionPartReading.Draft(part, read, ct, literary);
            if (candidate != null) ResultStore.Write(checkpoints[part.Part.Id], candidate);
            lock (edition)
            {
                if (candidate == null) issues[part.Part.Id] = reason;
                else
                {
                    edition.Add(part.Part.Id, candidate.Edition);
                    verified.Add(part.Part.Id, reason);
                    ClearDeferred(part.Part.Id);
                }
                completed = edition.Count;
            }
        }

        string PartStep(NonfictionParts.Input part, int index, string operation) =>
            $"Часть {index + 1} из {parts.Length} · {part.Part.Section} · абз. {part.Part.FirstParagraph}–{part.Part.LastParagraph}. {operation}.";

        async Task AnalyzeRemaining()
        {
            for (int i = 0; i < parts.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                completed = i;
                var part = parts[i];
                if (edition.ContainsKey(part.Part.Id) || part.Part.Status == "boundary-unresolved") continue;
                if (models?.StopCode != null ||
                    (!HasLocalReader() || localUnavailable) && models == null)
                    break;
                var pending = deferred.Values.FirstOrDefault(d => d.PartId == part.Part.Id &&
                    (d.Stage == (stage?.ToString() ?? "All") || d.Stage == NonfictionWorkStage.Draft.ToString()));
                if (pending != null && preparation?.RepairResponses != true)
                {
                    issues[part.Part.Id] = pending.Reason;
                    Report($"Часть {i + 1} из {parts.Length} отложена. Продолжаю остальные части без повторной отправки.");
                    continue;
                }
                try
                {
                    string operation = stage.HasValue ? NonfictionWork.Label(stage.Value) : "Выделение и проверка тезисов";
                    Report(PartStep(part, i, operation));
                    if (stage == NonfictionWorkStage.Draft)
                    {
                        await DraftPart(part, Read, token);
                        continue;
                    }
    
                    (NonfictionPartReading.Edition? Edition, string Reason) analyzed;
                    if (stage == NonfictionWorkStage.Review)
                    {
                        string key = PartKey(part.Part);
                        string draft = DraftPath(key);
                        if (!File.Exists(draft))
                        {
                            issues[part.Part.Id] = "Для этой части ещё нет черновика тезисов.";
                            continue;
                        }
                        var candidate = ResultStore.Read<NonfictionPartReading.Candidate>(draft);
                        if (!NonfictionPartReading.Matches(part, candidate))
                        {
                            issues[part.Part.Id] = "Черновик относится к другой разметке или содержит ошибочные ссылки.";
                            continue;
                        }
    
                        string revisionPath = RevisionPath(key);
                        var saved = File.Exists(revisionPath) ? ResultStore.Read<RevisionCheckpoint>(revisionPath) : null;
                        if(blockReviews.Contains(part.Part.Id) && saved==null)
                        {
                            string reason="Исходные адреса и полнота блока проверены программой.";
                            if(candidate.Difficult || i%10==0 || NonfictionBlockDraft.ComparisonIssue(part,candidate.Edition.Reading)!=null)
                            {
                                Report(PartStep(part,i,"Смысловая сверка тезисных блоков"));
                                var originalRows=part.Rows.Concat(part.Context).ToArray();
                                var reading=candidate.Edition.Reading;
                                var checks=reading.Theses.Select((t,n)=>new {target="thesis",id=n+1,t.Text,t.Sources})
                                    .Concat(reading.Details.Select((d,n)=>new {target="detail",id=n+1,d.Text,d.Sources}))
                                    .Select(b=>new {b.target,b.id,b.Text,original=b.Sources.Select(s=>new {id=s,originalRows[s-1].Text})});
                                var audit=await Ask<NonfictionPartAudit.BlockReview>(NonfictionPartAudit.BlockReviewPrompt,
                                    new {fragment=candidate.Fragment,checks,checkComparison=NonfictionBlockDraft.ComparisonIssue(part,reading)},
                                    1500,"nf-review",token,localOnly:true);
                                var checkedBlock=NonfictionBlockDraft.ApplyReview(part,candidate,audit);
                                if(checkedBlock.Candidate==null)
                                {
                                    edition.Add(part.Part.Id,candidate.Edition);
                                    verified.Add(part.Part.Id,checkedBlock.Reason);
                                    continue;
                                }
                                candidate=checkedBlock.Candidate;
                                reason=checkedBlock.Reason;
                            }
                            var accepted=candidate.Edition with { Part=candidate.Edition.Part with
                                { Status=candidate.Edition.Reading.Theses.Length==0?"no-thesis":"accepted" } };
                            ResultStore.Write(checkpoints[part.Part.Id],new CheckedPart(accepted,reason));
                            edition.Add(part.Part.Id,accepted);
                            verified.Add(part.Part.Id,reason);
                            ClearDeferred(part.Part.Id);
                            continue;
                        }
                        if (saved != null && !NonfictionPartReading.Matches(part, saved.Candidate))
                            saved = null;
                        if (saved == null || saved.Rejection != null)
                        {
                            Report($"Часть {i + 1} из {parts.Length} · правка тезисов по оригиналу.");
                            var edited = await NonfictionPartReading.Revise(part, saved?.Candidate ?? candidate, Revise, token,
                                saved?.Rejection, literary);
                            if (edited.Revision == null)
                            {
                                edition.Add(part.Part.Id, (saved?.Candidate ?? candidate).Edition);
                                verified.Add(part.Part.Id, saved?.Rejection is { } rejection ? rejection + " " + edited.Reason : edited.Reason);
                                continue;
                            }
                            saved = new(edited.Revision);
                            ResultStore.Write(revisionPath, saved);
                        }
    
                        edition.Add(part.Part.Id, saved.Candidate.Edition);
                        verified.Add(part.Part.Id, "Правка сохранена. Требуется смысловая проверка.");
                        Report($"Часть {i + 1} из {parts.Length} · проверка исправленной версии.");
                        var check = literary ? await NoteDoubts(part, saved.Candidate, token)
                            : await Audit(part, saved.Candidate, AuditKey(key), token);
                        analyzed = (check.Edition, check.Reason);
                        if (check.Edition == null)
                        {
                            if (check.Rejected) ResultStore.Write(revisionPath, saved with { Rejection = check.Reason });
                            verified[part.Part.Id] = check.Reason;
                            continue;
                        }
                    }
                    else analyzed = await NonfictionPartReading.Analyze(part, Read, Verify, token);
                    if (analyzed.Edition == null)
                    {
                        issues[part.Part.Id] = analyzed.Reason;
                        continue;
                    }
                    ResultStore.Write(checkpoints[part.Part.Id], new CheckedPart(analyzed.Edition, analyzed.Reason));
                    edition[part.Part.Id] = analyzed.Edition;
                    verified[part.Part.Id] = analyzed.Reason;
                    ClearDeferred(part.Part.Id);
                }
                catch (NonfictionDeferredRequestException error)
                {
                    var item = new NonfictionDeferredFragment(part.Part.Id, stage?.ToString() ?? "All", part.Part.Section,
                        part.Part.FirstParagraph, part.Part.LastParagraph, error.RequestKey, error.ReservedUsd,
                        error.Message, string.Join("\n\n", part.Rows.Select(row => row.Text)), error.PartialResponse, error.InvalidResponse);
                    deferred[item.RequestKey] = item;
                    ResultStore.Write(Path.Combine(deferredFolder, item.RequestKey + ".json"), item);
                    issues[part.Part.Id] = item.Reason;
                    if (edition.ContainsKey(part.Part.Id)) verified[part.Part.Id] = item.Reason;
                    Report($"Часть {i + 1} из {parts.Length} отложена; резерв сохранён. Продолжаю остальные части.");
                    updated?.Invoke(Save());
                }
            }
        }

        void ClearDeferred(string partId)
        {
            foreach (var item in deferred.Values.Where(d => d.PartId == partId).ToArray())
                deferred.Remove(item.RequestKey);
        }

        bool HasLocalReader() => writing && literary ? preparation?.Writer != null : preparation?.Reader != null;

        Task<NonfictionPartReading.Reading?> Read(string prompt, object data, CancellationToken ct) =>
            Ask<NonfictionPartReading.Reading>(literary ? prompt + LiteraryStyle : prompt, data, 3500, "nf-read", ct);

        Task<NonfictionPartReading.Reading?> Revise(string prompt, object data, CancellationToken ct) =>
            Ask<NonfictionPartReading.Reading>(literary ? prompt + LiteraryStyle : prompt, data, 3500, "nf-review", ct);

        // Сомнение модели относится к конкретной части изложения. Сохраняем его вместе с материалом, по
        // которому читатель сможет проверить спорное место.
        async Task<NonfictionPartReading.Verification> NoteDoubts(NonfictionParts.Input part,
            NonfictionPartReading.Candidate candidate, CancellationToken ct)
        {
            var reading = candidate.Edition.Reading;
            var audit = await Ask<NonfictionPartAudit.DoubtReport>(NonfictionPartAudit.DoubtPrompt,
                new { fragment = candidate.Fragment, draft = NonfictionPartAudit.Numbered(reading) }, 900, "nf-review", ct);
            if (models?.StopCode != null) return new(null, models.StopReason!);
            var doubts = NonfictionPartAudit.ValidDoubts(audit, reading);
            if(candidate.BlockDraft && (audit?.Doubts==null || doubts.Length!=audit.Doubts.Length))
                return new(null,"Смысловая проверка блока не вернула допустимый отчёт.");
            if(candidate.BlockDraft && doubts.Length>0)
                return new(null,string.Join(" ",doubts.Select(d=>d.Note)),Rejected:true);
            var accepted = candidate.Edition with
            {
                Part = part.Part with { Focus = reading.Focus, Status = reading.Theses.Length == 0 ? "no-thesis" : "accepted" },
                Doubts = doubts
            };
            return new(accepted, audit?.Doubts == null
                ? "Тезисы и ссылки сохранены. Модель не вернула примечаний о сомнениях."
                : doubts.Length == 0 ? "Модель не отметила существенных сомнений."
                : $"Сомнения модели в тексте: {doubts.Length}.");
        }

        RetellingResult Save() => WriteProjection(parts);

        RetellingResult WriteProjection(NonfictionParts.Input[] current)
        {
            var document = NonfictionPartsProjection.Build(book, inputs, sources, current, edition, verified, issues, limitations);
            if (deferred.Count > 0)
                document = document with { Limitations = document.Limitations.Append($"Отложено незавершённых фрагментов: {deferred.Count}. Повторная оплата заблокирована.").ToArray() };
            string stageLabel = stage.HasValue ? NonfictionWork.Label(stage.Value) : "Обработка тезисов";
            if (models != null || identity == Original && literary)
            {
                var status = models?.Status(stageLabel) ?? new NonfictionRunStatus(
                    localStopReason == null ? null : "local-model", localStopReason, stageLabel, 0, 0, 0, 0);
                document = document with
                {
                    GraphRun = new(limit, models?.Reserved ?? 0, models?.LunaCount ?? 0, models?.TerraCount ?? 0,
                        document.Arguments.Length, document.Passages.Sum(p => p.Blocks.Count(b => b.Kind == "transition")),
                        status.StopCode == "local-model" || models?.Unavailable == true ? "unavailable" :
                            document.Limitations.Length != 0 ? "limited" : "edited")
                    {
                        RunStatus = status with
                            {
                                DeferredCount = deferred.Count,
                                Outcome = stage == NonfictionWorkStage.Parts && current.All(p => p.Part.Status == "prepared")
                                    ? $"Границы сохранены. Размечено частей: {current.Length}. Следующий этап — черновик тезисов."
                                    : NonfictionRunStatus.Describe(document)
                            },
                        DeferredFragments = deferred.Count == 0 ? null : deferred.Values.ToArray()
                    }
                };
            }
            if (document.GraphRun?.RunStatus is { } savedStatus)
                ResultStore.Write(Path.Combine(folder, "run-status.json"), savedStatus);
            document = document with { VerificationHash = Nonfiction.Stamp(document) };
            var projected = Nonfiction.Project(document, book.Text.Length);
            if (projected.Complete && !Nonfiction.Ready(projected))
                throw new InvalidDataException("Проверенное изложение не соответствует карте частей и оригиналу.");
            if (stage == null) ResultStore.Text(Path.Combine(folder, "retelling.txt"), projected.Text);
            ResultStore.Write(path, projected);
            return projected;
        }

        Task<NonfictionParts.BoundaryReview?> ReviewBoundaries(object data, CancellationToken ct)
        {
            var seams = JsonSerializer.SerializeToElement(data, NonfictionGraphModels.Json).GetProperty("seams");
            int first = seams[0].GetProperty("before").GetInt32();
            int last = seams[seams.GetArrayLength() - 1].GetProperty("before").GetInt32();
            return Ask<NonfictionParts.BoundaryReview>(NonfictionParts.BoundaryReviewPrompt, data, 1500, "nf-parts", ct,
                boundaryStep: $"Gemma · локальная сверка границ перед абз. {first}–{last} ({seams.GetArrayLength()} стыков).",
                localOnly: true);
        }

        string LocalRequestPath(string readerIdentity, string prompt, string input) =>
            Path.Combine(folder, "local-requests", SignificanceSession.Hash(new { ReaderIdentity = readerIdentity, prompt, input }) + ".json");

        void ReportBoundary(string step)
        {
            string? budget = Volatile.Read(ref boundaryBudgetText);
            string detail = budget == null ? step : step + "\r\n" + budget;
            progress?.Report(detail);
            measured?.Report(new(detail, completed, total));
        }

        async Task<NonfictionPartReading.Verification> Audit(NonfictionParts.Input part, NonfictionPartReading.Candidate candidate,
            string key, CancellationToken ct)
        {
            var reading = candidate.Edition.Reading;
            var rows = part.Rows.Concat(part.Context).ToArray();
            var input = new { fragment = candidate.Fragment, draft = NonfictionPartAudit.Numbered(reading) };
            string? Validate(NonfictionPartAudit.Report? report) => NonfictionPartAudit.Validate(report, reading, part.Rows.Length, rows);
            var audit = await Ask<NonfictionPartAudit.Report>(NonfictionPartAudit.Prompt, input, 2000, "nf-review", ct,
                report => Validate(report) == null);
            string? error = Validate(audit);
            if (error != null)
            {
                audit = await Ask<NonfictionPartAudit.Report>(NonfictionPartAudit.RetryPrompt,
                    new { input.fragment, input.draft, error, previousReport = audit },
                    2000, "nf-review", ct, report => Validate(report) == null);
                error = Validate(audit);
            }
            if (error != null) return new(null, error);
            string revision = SignificanceSession.Hash(reading);
            ResultStore.Write(Path.Combine(folder, "working", "audits", key, revision + ".json"), new
            {
                Report = audit,
                References = rows.Select(s => s.Id).ToArray()
            });
            if (audit!.Findings.Length > 0) return new(null, NonfictionPartAudit.Describe(audit, rows), true);
            var accepted = candidate.Edition with
            {
                Part = part.Part with { Focus = reading.Focus, Status = reading.Theses.Length == 0 ? "no-thesis" : "accepted" },
                Audit = audit
            };
            return new(accepted, "Тезисы, пояснения и связи сверены с оригиналом. Проверены пропуски.");
        }

        async Task<NonfictionPartReading.Review?> Verify(object data, bool difficult, CancellationToken ct)
        {
            if (difficult && models != null)
            {
                var stronger = await models.Ask<NonfictionPartReading.Review>(StageModels.Luna,
                    NonfictionPartReading.ReviewPrompt, data, 600, "nf-review", ct);
                if (stronger != null) return stronger;
            }
            return await Ask<NonfictionPartReading.Review>(NonfictionPartReading.ReviewPrompt, data, 600, "nf-review", ct);
        }

        async Task<T?> Ask<T>(string prompt, object data, int output, string phase, CancellationToken ct,
            Func<T, bool>? cacheable = null, string? boundaryStep = null, bool localOnly = false) where T : class
        {
            string requestId = Guid.NewGuid().ToString("N");
            string requestStep = boundaryStep ?? currentStep;
            bool received = false;
            measured?.Report(new(requestStep, completed, total) { RequestId = requestId, Activity = ProcessingActivity.Started });
            try
            {
                string waiting = requestStep + " · подготовка модели, проверка кэша или ожидание ответа.";
                if (boundaryStep == null) Report(waiting);
                else ReportBoundary(waiting);
                bool contentRecovery = prompt.Contains(NonfictionPartReading.ValidationRecoveryInstruction, StringComparison.Ordinal);
                var selectedReader = contentRecovery && models != null ? null : writing && literary ? preparation?.Writer : preparation?.Reader;
                if (selectedReader is { } reader && !Volatile.Read(ref localUnavailable))
                {
                    string input = JsonSerializer.Serialize(data, NonfictionGraphModels.Json);
                    string cache = LocalRequestPath(writing && literary ? preparation!.WriterIdentity : preparation!.ReaderIdentity, prompt, input);
                    if (File.Exists(cache))
                    {
                        try
                        {
                            var cached = RetellingProtocol.Parse<T>(ResultStore.ReadText(cache));
                            if (cacheable == null || cacheable(cached)) { received = true; return cached; }
                        }
                        catch (Exception e) when (e is JsonException or InvalidDataException) { }
                    }
                    try
                    {
                        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        request.CancelAfter(GenerationTimeouts.Total);
                        var requestToken = request.Token;
                        int size = await reader.CountAsync(prompt, input, requestToken);
                        if (size <= (await reader.GetBudgetAsync(requestToken)).InputLimit)
                        {
                            string raw = await reader.ExtractAsync(prompt, input, requestToken);
                            var answer = RetellingProtocol.Parse<T>(raw);
                            if (cacheable == null || cacheable(answer)) ResultStore.Text(cache, raw);
                            received = true;
                            return answer;
                        }
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested &&
                        e is IOException or HttpRequestException or TimeoutException or OperationCanceledException or
                            JsonException or InvalidDataException or InvalidOperationException)
                    {
                        // A large request timing out does not rule out a smaller local request.
                        if (e is HttpRequestException || !localOnly && identity != Original &&
                            e is (TimeoutException or OperationCanceledException))
                        {
                            Volatile.Write(ref localUnavailable, true);
                            if (identity == Original && writing)
                                localStopReason = "LM Studio не выполнил запрос к Gemma. " + AppLog.Redact(e.Message);
                        }
                        AppLog.Write("nonfiction.parts.local", new { phase, Error = e.GetType().Name, Reason = AppLog.Redact(e.Message) });
                    }
                }
                var cloudAnswer = localOnly || models == null || literary && writing && identity == Original ? null
                    : await models.Ask<T>(StageModels.Luna, prompt, data, output, phase, ct);
                received = cloudAnswer != null;
                return cloudAnswer;
            }
            finally
            {
                if (boundaryStep == null) currentStep = requestStep;
                measured?.Report(new(requestStep, completed, total)
                {
                    RequestId = requestId,
                    Activity = received ? ProcessingActivity.Finished : ProcessingActivity.Failed
                });
            }
        }
    }

    private sealed record PartPlan(string Inputs, NonfictionPart[] Parts);
    private sealed record CheckedPart(NonfictionPartReading.Edition Edition, string Reason);
    private sealed record RevisionCheckpoint(NonfictionPartReading.Candidate Candidate, string? Rejection = null);
}
