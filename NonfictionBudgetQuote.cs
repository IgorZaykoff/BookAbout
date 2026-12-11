// Оценивает предстоящую работу с учётом уже готовых частей. Смета до запуска и подтверждённые
// фактические расходы имеют разные источники.

using System.Text;

namespace BookForm;

// An estimate, never a permission to charge. Reading this quote performs no API calls.
internal sealed record NonfictionBudgetQuote(decimal SpentUsd, decimal HeldUsd, decimal EstimatedNewUsd,
    decimal RecommendedLimitUsd, int RemainingParts, int SavedParts, string[] Obstacles)
{
    internal int LiteraryParts { get; init; }
    internal const int SafetyFactor = 3;
    internal string Description =>
        $"Сохранено проверенных частей: {SavedParts}. Осталось: {RemainingParts}.\r\n" +
        (LiteraryParts==0?"":$"Осталось частей литературной редактуры: {LiteraryParts}.\r\n") +
        $"Уже оплачено: {NonfictionRunStatus.Money(SpentUsd)}. Неуточнённый резерв: {NonfictionRunStatus.Money(HeldUsd)}.\r\n" +
        $"Оценка новых запросов: {NonfictionRunStatus.Money(EstimatedNewUsd)}. " +
        $"Предлагаемый общий лимит с тройным запасом: {NonfictionRunStatus.Money(RecommendedLimitUsd)}.\r\n" +
        "Оплата — по фактическому использованию; сохранённые результаты используются повторно. " +
        "Разбиение книги и проверка границ Gemma выполняются локально, без расхода бюджета API. " +
        "Негодные и оборванные ответы восстанавливаются отдельными платными запросами в пределах выделенного бюджета; исходные ответы и резерв сохраняются. " +
        "Это оценка, а не гарантия стоимости или качества ответа API." +
        (Obstacles.Length == 0 ? "" : "\r\n\r\nУвеличение бюджета само по себе не устраняет:\r\n" +
            string.Join("\r\n", Obstacles.Select(x => "• " + x)));

    internal static NonfictionBudgetQuote Read(string folder, BookDocument book, bool includeLiterary = false)
    {
        NonfictionDocument? saved = null;
        foreach (var stage in new[] { NonfictionWorkStage.Review, NonfictionWorkStage.Draft, NonfictionWorkStage.Parts })
        {
            string path = NonfictionWork.Snapshot(folder, stage);
            if (!File.Exists(path)) continue;
            var document = LibraryCatalog.ReadResult(path).Nonfiction;
            if (document?.SourceHash == NonfictionSourceIndex.Fingerprint(book)) { saved = document; break; }
        }
        // Inspect the actual ledger, not an old UI limit or rounded cost label.
        var ledger = new NonfictionGraphModels(folder, 0,
            (_, _, _, _, _, _, _) => throw new InvalidOperationException("Budget inspection cannot send requests."));
        ledger.Restore(reconcile: false);
        if (saved?.GraphRun is { DeferredFragments: { } deferred } run)
            saved = saved with { GraphRun = run with
                { DeferredFragments = deferred.Where(item => NonfictionGraphModels.IsDeferredActive(folder, item)).ToArray() } };
        var quote=Calculate(book, saved, ledger.Spent, Math.Max(0, ledger.Reserved - ledger.Spent));
        if(!includeLiterary)return quote;
        int pending = saved == null ? quote.RemainingParts : PendingLiterary(folder,book,saved);
        decimal extra=pending==0?0:Cost(StageModels.Luna,
            (saved?.Sources.Sum(s=>(long)Encoding.UTF8.GetByteCount(s.Text))??0)*2 + pending*8000L,pending*3500L);
        decimal estimate=quote.EstimatedNewUsd+extra;
        return quote with {LiteraryParts=pending,EstimatedNewUsd=estimate,
            RecommendedLimitUsd=decimal.Ceiling((quote.SpentUsd+quote.HeldUsd+estimate*SafetyFactor)*100)/100};
    }

    private static int PendingLiterary(string folder, BookDocument book, NonfictionDocument document)
    {
        var sources = document.Sources.ToDictionary(s => s.Id);
        var parts = document.SemanticParts?.ToDictionary(p => p.Id);
        var limits = FragmentTextLimits.Current.WithoutMinimumLength;
        Dictionary<string, string>? footnotes = null;
        return document.Passages.Count(p =>
        {
            var arranged = p with { Blocks = ReaderThesisLayout.Blocks(p).Select(row => row.Block).ToArray() };
            string path = NonfictionLiteraryPass.Checkpoint(folder, NonfictionLiteraryPass.Key(book,document,arranged));
            if (!File.Exists(path) && !File.Exists(Path.ChangeExtension(path, "rejected.json"))) return true;
            footnotes ??= NonfictionLiteraryPass.BookFootnotes(folder,book);
            var passage = NonfictionLiteraryPass.RemoveFootnotes(arranged,sources,footnotes);
            var size = FragmentDrafts.Original(NonfictionLiteraryPass.SourceRows(passage,sources,parts?.GetValueOrDefault(p.Id)));
            return NonfictionLiteraryPass.Restore(path,passage,sources,footnotes,size,limits) == null;
        });
    }

    internal static NonfictionBudgetQuote Calculate(BookDocument book, NonfictionDocument? saved, decimal spent, decimal held)
    {
        var sources = saved?.Sources ?? NonfictionSourceIndex.Build(book).Sources;
        var parts = saved?.SemanticParts;
        int retained = parts?.Count(p => p.Status is "accepted" or "no-thesis") ?? 0;
        int remaining = parts == null ? Math.Max(1, sources.Select(s => (s.Component, s.Paragraph)).Distinct().Count())
            : parts.Length - retained;
        var pendingIds = parts?.Where(p => p.Status is not ("accepted" or "no-thesis"))
            .SelectMany(p => p.Sources.Concat(p.Context)).ToHashSet();
        long bytes = sources.Where(s => pendingIds == null || pendingIds.Contains(s.Id))
            .Sum(s => (long)Encoding.UTF8.GetByteCount(s.Text) + Encoding.UTF8.GetByteCount(s.Context) + 90);
        // Four passes over the remaining source plus prompts, generated drafts and correction windows.
        // Price at the uncached tariff; the explicit margin also covers retries and uncertain replies.
        long windows = Math.Max(remaining, (bytes + 8199) / 8200);
        decimal estimated = Cost(StageModels.Luna, bytes * 4 + windows * 16000, windows * 3500 * 4)
            + Cost(StageModels.Luna, remaining * 3000L, remaining * 900L);
        decimal recommended = decimal.Ceiling((spent + held + estimated * SafetyFactor) * 100) / 100;
        var obstacles = new List<string>();
        int deferred = saved?.GraphRun?.DeferredFragments?.Length ?? 0;
        if (deferred > 0) obstacles.Add($"Отложены ответы: {deferred}. Будет предпринято восстановление; пригодный результат не гарантирован.");
        return new(spent, held, estimated, recommended, remaining, retained, obstacles.ToArray());
    }

    private static decimal Cost(string model, long input, long output)
    {
        // Price() caps the size of one request. An estimate covers multiple requests.
        _ = RetellingAccounting.Price(model, 1, 0, 1, "default", out var inputRate, out _, out var outputRate);
        if (inputRate == null || outputRate == null) throw new InvalidDataException("Неизвестен тариф модели для оценки бюджета.");
        return (input * inputRate.Value + output * outputRate.Value) / 1000000m;
    }
}
