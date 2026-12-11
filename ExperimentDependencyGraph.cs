// Строит зависимости между извлечёнными узлами. Для ребра проверяется, можно ли связать его концы с
// имеющимися карточками.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

internal static class ExperimentDependencyGraph
{
    private const string Policy = "dependencies-v1";
    [BookPrompt(PromptRoute.Graph, "2. Граф · выделение узлов фрагмента")]
    private const string Extract = """
        Построй локальный граф объяснения по данному окну оригинала. Выдели важные
        шаги: определение, наблюдение, допущение, гипотеза, вывод, возражение,
        оговорка, пример. Разделяй разные голоса, сохраняй условия и модальность.
        Указывай номера связанных сущностей из реестра, когда связь подтверждается
        оригиналом. Каждый узел имеет краткую формулировку и дословную непрерывную
        цитату из окна. Для ребра from зависит от needs: объясни почему и процитируй
        оригинал. Предшествование и общая тема не являются зависимостью. Используй
        только следующие типы рёбер: посылка, определение, условие, оговорка,
        возражение, пример. Если общего аргумента нет, верни пустые массивы.
        Только JSON:
        {"nodes":[{"id":"n1","kind":"вывод","text":"","voice":"","conditions":"","entities":[1],"quote":""}],
        "edges":[{"from":"n1","needs":"n2","kind":"посылка","reason":"","quote":""}]}.
        """;
    [BookPrompt(PromptRoute.Graph, "2. Граф · связи между фрагментами")]
    private const string Connect = """
        Найди зависимости между шагами из разных фрагментов. Поле from указывает шаг,
        а needs — его необходимую опору из предыдущего контекста.
        Используй фактические id. Свяжи шаги, если без предпосылки меняется или
        теряется объяснение. Учитывай авторство и условия. Простое соседство
        и общая сущность не доказывают связь. Укажи дословную короткую цитату
        из одного из двух свидетельств, reason и вид связи: посылка,
        определение, условие, оговорка, возражение или пример.
        Только JSON {"edges":[{"from":"","needs":"","kind":"посылка","reason":"","quote":""}]}.
        Если подтверждённых связей нет, верни пустой массив.
        """;
    internal sealed record DraftNode(string Id, string Kind, string Text, string Voice, string Conditions, int[] Entities, string Quote);
    internal sealed record DraftEdge(string From, string Needs, string Kind, string Reason, string Quote);
    internal sealed record Draft(DraftNode[] Nodes, DraftEdge[] Edges);
    internal sealed record Connections(DraftEdge[] Edges);
    internal readonly record struct NodeContent(string Kind, string Text, string Voice, string Conditions, string Quote);
    internal static NodeContent ContentOf(DraftNode node)
    {
        static string Normalize(string? value) => Regex.Replace(value?.Trim() ?? "", @"\s+", " ");
        return new(Normalize(node.Kind), Normalize(node.Text), Normalize(node.Voice),
            Normalize(node.Conditions), Normalize(node.Quote));
    }
    internal sealed record Node(string Id, string Kind, string Text, string Voice, string Conditions,
        string[] Entities, ExperimentEntities.Mention Evidence);
    internal sealed record Edge(string From, string Needs, string Kind, string Reason, ExperimentEntities.Mention Evidence);
    internal sealed record Graph(string Policy, Node[] Nodes, Edge[] Edges, int Rejected);
    private sealed record Window(Node[] Nodes, Edge[] Edges, int Rejected, bool RefinedQuotes = false, int SourceSpanVersion = 0);

    internal static string ResultPath(string folder, ExperimentEntities.Result registry) =>
        Path.Combine(folder, Policy + "-" + ResultStore.Hash(JsonSerializer.Serialize(registry)), "graph.json");

    internal static async Task<Graph> Run(string text, ExperimentEntities.Result registry, string folder,
        Func<string, string, string, CancellationToken, Task<string>> ask,
        IProgress<(int Done, int Total)> progress, CancellationToken token, int workers = 3)
    {
        var scope = FragmentBoundaries.Scope(text, registry.Share);
        if (scope.Length == 0 || scope[^1].End != registry.SourceEnd)
            throw new InvalidDataException("Реестр сущностей не соответствует выбранному тексту.");
        string directory = Path.GetDirectoryName(ResultPath(folder, registry))!;
        Directory.CreateDirectory(directory);
        using var guard = new FileStream(Path.Combine(directory, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var windows = ExperimentEntities.Windows(text, scope[0].Start, registry);
        int total = windows.Length * 2;
        int done = 0;
        var local = new Window[windows.Length];
        var cross = new Window[windows.Length];
        string graphPath = Path.Combine(directory, "graph.json");
        var previousGraph = File.Exists(graphPath) ? ResultStore.Read<Graph>(graphPath) : null;
        var indexes = Enumerable.Range(0, windows.Length).Chunk(workers).ToArray();
        progress.Report((0, total));
        int input = windows.Sum(w => w.End - w.Start);
        int covered = 0;
        MelloMeter.Current?.Volume(input: input, covered: covered);
        foreach (var batch in indexes)
        {
            token.ThrowIfCancellationRequested();
            var completed = await Task.WhenAll(batch.Select(ExtractWindow));
            foreach (var (index, result) in completed) local[index] = result;
            covered += batch.Sum(i => windows[i].End - windows[i].Start);
            MelloMeter.Current?.Volume(covered: covered);
            done += batch.Length;
            progress.Report((done, total));
        }

        var oldNodes = previousGraph?.Nodes.ToDictionary(node => node.Id);
        var recoveredIds = oldNodes == null ? new HashSet<string>() :
            local.SelectMany(window => window.Nodes).Where(node => !oldNodes.TryGetValue(node.Id, out var old) ||
                old.Text != node.Text || old.Evidence != node.Evidence).Select(node => node.Id).ToHashSet();
        bool[] recovered = local.Select(window => window.Nodes.Any(node => recoveredIds.Contains(node.Id))).ToArray();

        var prior = new List<Node>();
        Node[] preceding = [];
        var earlierByWindow = new Node[windows.Length][];
        for (int i = 0; i < local.Length; i++)
        {
            var shared = local[i].Nodes.SelectMany(n => n.Entities).ToHashSet();
            earlierByWindow[i] = preceding.Concat(prior.Where(n => n.Entities.Any(shared.Contains)).Reverse().Take(24))
                .DistinctBy(n => n.Id).ToArray();
            prior.AddRange(local[i].Nodes);
            preceding = local[i].Nodes;
        }
        foreach (var batch in indexes)
        {
            token.ThrowIfCancellationRequested();
            var completed = await Task.WhenAll(batch.Select(ConnectWindow));
            foreach (var (index, result) in completed) cross[index] = result;
            done += batch.Length;
            progress.Report((done, total));
        }

        if (recovered.Any(value => value))
        {
            string structurePath = ExperimentRetellingPlan.StructurePath(graphPath);
            if (File.Exists(structurePath))
                File.Move(structurePath, Path.Combine(Path.GetDirectoryName(structurePath)!, "structure-before-quote-recovery.json"), overwrite: true);
        }
        var edges = local.Zip(cross).SelectMany(windows => windows.First.Edges.Concat(windows.Second.Edges))
            .DistinctBy(edge => (edge.From, edge.Needs, edge.Kind)).ToArray();
        var graph = new Graph(Policy, prior.ToArray(), edges, local.Sum(w => w.Rejected) + cross.Sum(w => w.Rejected));
        ResultStore.Write(graphPath, graph);
        return graph;

        async Task<(int Index, Window Result)> ExtractWindow(int i)
        {
            var (start, end) = windows[i];
            var entities = registry.Entities.Where(e => e.Mentions.Any(m => m.Start < end && m.End > start)).ToArray();
            string source = text[start..end];
            string number = (i + 1).ToString("D4");
            string checkpoint = Path.Combine(directory, number + "-local.json");
            var saved = File.Exists(checkpoint) ? ResultStore.Read<Window>(checkpoint) : null;
            if (saved is { Nodes.Length: > 0 } or { RefinedQuotes: true })
            {
                if (saved.SourceSpanVersion == 1 || saved.Rejected <= saved.Nodes.Length + saved.Edges.Length) return (i, saved);
            }
            var payload = JsonSerializer.Serialize(new { source, entities = entities.Select((e, n) => new { id = n + 1, e.Name, e.Kind }) });
            Window grounded;
            try
            {
                string raw = await ask("graph-local-" + number, Extract, payload, token);
                Draft draft;
                try { draft = RetellingProtocol.Parse<Draft>(raw); }
                catch (JsonException) { draft = new(null!, []); }
                if (draft.Nodes == null)
                {
                    string excerpt = source.Trim();
                    AppLog.Write("thesis.graph.source.window", new { part = i + 1 });
                    draft = new(excerpt.Length == 0 ? [] : [new("source", "вывод", excerpt, "", "", [], excerpt)], []);
                }
                grounded = Ground(draft, source, start, number, entities);
            }
            catch (GenerationInterruptedException error) when (error is { Reason: "repetition", PartialGraph: not null })
            {
                token.ThrowIfCancellationRequested();
                grounded = Ground(error.PartialGraph, source, start, number, entities);
                if (grounded.Nodes.Length == 0) throw;
                AppLog.Write("thesis.graph.window.recovered", new
                {
                    Run = MelloMeter.Current?.ReceiptContext().Run, Part = i + 1, error.Trace,
                    Parsed = error.PartialGraph.Nodes.Length, SavedNodes = grounded.Nodes.Length, SavedEdges = grounded.Edges.Length
                });
            }
            grounded = grounded with { RefinedQuotes = true, SourceSpanVersion = 1 };
            ResultStore.Write(checkpoint, grounded);
            return (i, grounded);
        }

        async Task<(int Index, Window Result)> ConnectWindow(int i)
        {
            string number = (i + 1).ToString("D4");
            string checkpoint = Path.Combine(directory, number + "-links.json");
            var saved = File.Exists(checkpoint) ? ResultStore.Read<Window>(checkpoint) : null;
            var currentNodes = local[i].Nodes;
            var relevant = earlierByWindow[i];
            bool sourceChanged = recovered[i] || relevant.Any(node => recoveredIds.Contains(node.Id));
            if (saved is { RefinedQuotes: true } && !sourceChanged) return (i, saved);
            if (saved != null && !recovered[i])
                relevant = relevant.Where(node => recoveredIds.Contains(node.Id)).ToArray();
            if (saved != null && relevant.Length == 0) return (i, saved);
            Window result = saved ?? new([], [], 0);
            if (currentNodes.Length > 0 && relevant.Length > 0)
            {
                var payload = JsonSerializer.Serialize(new { current = currentNodes.Select(Card), earlier = relevant.Select(Card) });
                string raw = await ask("graph-links-" + number, Connect, payload, token);
                Connections links;
                try { links = RetellingProtocol.Parse<Connections>(raw); }
                catch (JsonException)
                {
                    AppLog.Write("thesis.graph.links.unreadable", new { part = i + 1 });
                    links = new([]);
                }
                var current = currentNodes.ToDictionary(n => n.Id);
                var earlier = relevant.ToDictionary(n => n.Id);
                var accepted = new List<Edge>();
                foreach (var link in links.Edges ?? [])
                {
                    if (link != null && current.TryGetValue(link.From ?? "", out var from)
                        && earlier.TryGetValue(link.Needs ?? "", out var needs)
                        && (Locate(from.Evidence.Quote, from.Evidence.Start, link.Quote)
                            ?? Locate(needs.Evidence.Quote, needs.Evidence.Start, link.Quote)) is { } evidence
                        && ValidEdge(link))
                        accepted.Add(new(from.Id, needs.Id, link.Kind, link.Reason, evidence));
                }
                result = new([], result.Edges.Concat(accepted).ToArray(), result.Rejected + (links.Edges?.Length ?? 0) - accepted.Count);
            }
            result = result with { RefinedQuotes = true };
            ResultStore.Write(checkpoint, result);
            return (i, result);
        }
    }

    private static object Card(Node n) => new { n.Id, n.Text, n.Voice, n.Conditions, quote = n.Evidence.Quote };

    // Сопоставляет предлагаемую связь с данными извлечённых узлов. На этой границе модельное предположение
    // становится элементом рабочего графа.
    private static Window Ground(Draft draft, string source, int start, string number, ExperimentEntities.Entity[] entities)
    {
        if (draft.Nodes == null) throw new InvalidDataException("Модель не вернула узлы графа.");
        var aliases = new Dictionary<string, string>();
        var nodes = new Dictionary<NodeContent, Node>();
        foreach (var node in draft.Nodes)
        {
            if (node == null || string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Text)
                || string.IsNullOrWhiteSpace(node.Kind) || aliases.ContainsKey(node.Id)
                || Locate(source, start, node.Quote) is not { } evidence) continue;
            var key = ContentOf(node with { Quote = evidence.Quote });
            var linked = (node.Entities ?? []).Where(id => id >= 1 && id <= entities.Length)
                .Select(id => entities[id - 1].Id).Distinct().ToArray();
            if (!nodes.TryGetValue(key, out var canonical))
            {
                canonical = new(number + ":" + node.Id, node.Kind, node.Text, node.Voice ?? "", node.Conditions ?? "",
                    linked, evidence);
                nodes.Add(key, canonical);
            }
            else if (linked.Except(canonical.Entities).Any())
                nodes[key] = canonical with { Entities = canonical.Entities.Union(linked).ToArray() };
            aliases.Add(node.Id, canonical.Id);
        }
        var edges = new List<Edge>();
        foreach (var edge in draft.Edges ?? [])
            if (edge != null && ValidEdge(edge) && aliases.TryGetValue(edge.From ?? "", out var from)
                && aliases.TryGetValue(edge.Needs ?? "", out var needs) && from != needs
                && Locate(source, start, edge.Quote) is { } evidence)
                edges.Add(new(from, needs, edge.Kind, edge.Reason, evidence));
        return new(nodes.Values.ToArray(), edges.ToArray(), draft.Nodes.Length - nodes.Count + (draft.Edges?.Length ?? 0) - edges.Count);
    }

    private static bool ValidEdge(DraftEdge edge) => edge.From != edge.Needs && !string.IsNullOrWhiteSpace(edge.Reason)
        && edge.Kind is "посылка" or "определение" or "условие" or "оговорка" or "возражение" or "пример";

    private static ExperimentEntities.Mention? Locate(string text, int start, string quote)
    {
        if (string.IsNullOrWhiteSpace(quote)) return null;
        quote = quote.Trim();
        int index = text.IndexOf(quote, StringComparison.Ordinal);
        if (index < 0 && quote.Length > 2 && (quote[0], quote[^1]) is ('«', '»') or ('“', '”') or ('"', '"'))
        {
            quote = quote[1..^1].Trim();
            index = text.IndexOf(quote, StringComparison.Ordinal);
        }
        if (quote.Length == 0) return null;
        if (index >= 0) return new(start + index, start + index + quote.Length, quote);

        // Only restore an abbreviated quote when its anchors identify a unique source span.
        var anchors = Regex.Split(quote, @"…|\.{3}").Select(part => part.Trim())
            .Where(part => part.Length > 0).ToArray();
        if (anchors.Length is 0 or > 4 || anchors.Sum(part => part.Length) is < 16 or > 500 ||
            anchors.Any(part => part.Count(char.IsLetterOrDigit) < 6)) return null;
        var pattern = new Regex(string.Join(@"[\s\S]{0,240}?", anchors.Select(QuotePattern)),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var match = pattern.Match(text);
        if (!match.Success || match.Length > 500 || pattern.Match(text, match.Index + 1).Success) return null;
        return new(start + match.Index, start + match.Index + match.Length, match.Value);
    }

    private static string QuotePattern(string anchor) => string.Concat(Regex.Matches(anchor, @"\s+|[^\s]").Select(part =>
        part.Value[0] switch
        {
            '-' or '–' or '—' or '−' => "[-–—−]",
            '"' or '«' or '»' or '„' or '“' or '”' => "[\"«»„“”]",
            '\'' or '‘' or '’' or '‚' => "['‘’‚]",
            'е' or 'ё' or 'Е' or 'Ё' => "[её]",
            _ when char.IsWhiteSpace(part.Value[0]) => @"\s+",
            _ => Regex.Escape(part.Value)
        }));
}


