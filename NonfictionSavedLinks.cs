// Импортирует сохранённые решения по связям, принятые до публикации итогового графа. При чтении
// использует локальный кэш, сохраняя изоляцию от абсолютных путей в старых записях.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

// Old runs wrote individual independent verdicts before committing the final graph. These files
// are immutable cache inputs. Import never executes a model or follows an absolute path from JSON.
internal static class NonfictionSavedLinks
{
    private const string Format = "bookabout-audited-links-v1";
    private const string CitedScope = "cited-original-ranges";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex ReceiptName = new(
        @"^nonfiction-audit-links-(?<key>l\d{6}[ab]*)-(?<round>[01])(?<repair>-contract-repair)?-(?<hash>[0-9a-f]{24})\.routing\.json$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private sealed record Graph(string? Format, string BookId, string SourceHash, NonfictionSource[] Sources,
        NonfictionClaim[] Claims, NonfictionArgument[] Arguments, NonfictionArgumentAudit[] ArgumentAudits,
        string? Policy = null, string? Scope = null, string? ContentHash = null);
    private sealed record Route(string Stage, string Provider, string Model, int ContextTokens, int OutputTokens, string Response);
    private sealed record Validation(string Stage, string Policy, string RawHash, string AcceptedHash);
    private sealed record Request(string System, string Input, string? CacheInput);
    private sealed record Input(NonfictionClaim[] Targets, NonfictionClaim[] Candidates, NonfictionSource[] Source, NonfictionArgument[] Arguments);
    private sealed record Checked(NonfictionArgument Argument, NonfictionVerdict Verdict);

    public static NonfictionArgument[] Read(string bookFolder, NonfictionDocument current,
        CancellationToken token = default, string? experimentFolder = null) =>
        Collect(bookFolder, current, experimentFolder, token).Select(row => row.Argument).ToArray();

    public static int Export(string outputPath, string bookFolder, NonfictionDocument current,
        string experimentFolder, CancellationToken token = default)
    {
        var rows = Collect(bookFolder, current, experimentFolder, token);
        var arguments = rows.Select(r => r.Argument).ToArray();
        var ids = arguments.SelectMany(a => a.Premises.Append(a.Conclusion)).ToHashSet();
        var claims = current.Claims.Where(c => ids.Contains(c.Id)).ToArray();
        var evidence = claims.SelectMany(c => c.Evidence).Concat(arguments.SelectMany(a => a.Evidence)).ToHashSet();
        var graph = new Graph(Format, current.BookId, current.SourceHash, current.Sources.Where(s => evidence.Contains(s.Id)).ToArray(),
            claims, arguments, [new(rows.Select(r => r.Verdict).ToArray())], Nonfiction.LegacyPolicy, CitedScope);
        token.ThrowIfCancellationRequested();
        ResultStore.Write(outputPath, graph with { ContentHash = SignificanceSession.Hash(graph) });
        return arguments.Length;
    }

    private static Checked[] Collect(string bookFolder, NonfictionDocument current, string? external, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sources = current.Sources.ToDictionary(s => s.Id);
        var claims = current.Claims.ToDictionary(c => c.Id);
        var sameText = current.Claims.ToLookup(c => c.Text);
        var result = new Dictionary<string, Checked>();

        foreach (var path in GraphPaths(bookFolder)) LoadGraph(path);
        foreach (var store in ReceiptStores(bookFolder)) LoadReceipts(store.Receipts, store.StageCache);

        if (!string.IsNullOrWhiteSpace(external))
        {
            if (File.Exists(external))
                LoadGraph(external);
            else if (Directory.Exists(external))
            {
                string samplePath = Path.Combine(external, "sample-input.json");
                if (File.Exists(samplePath))
                {
                    try
                    {
                        using var stream = ResultStore.OpenRead(samplePath);
                        using var json = JsonDocument.Parse(stream);
                        var sample = json.RootElement;
                        if (sample.GetProperty("BookId").GetString() == current.BookId &&
                            sample.GetProperty("Policy").GetString() == Nonfiction.LegacyPolicy &&
                            (sample.GetProperty("SourceHash").GetString() == current.SourceHash ||
                             SameOverlap(sample.GetProperty("Sources").Deserialize<NonfictionSource[]>(Json)!)))
                            LoadReceipts(Path.Combine(external, "requests-cache", "requests"), Path.Combine(external, "stage-cache"));
                    }
                    catch (Exception e) when (Unreadable(e)) { }
                }
            }
        }
        return result.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray();

        void LoadGraph(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path)) return;
            try
            {
                var graph = ReadJson<Graph>(path);
                if (graph.BookId != current.BookId || graph.Policy != Nonfiction.LegacyPolicy || graph.Format is not (null or Format)) return;
                if (graph.Format == Format)
                {
                    // BookId binds the full edition (body, notes and structure). SourceHash can describe
                    // a smaller stopped sample. Range identity additionally binds text and coordinates.
                    if (graph.Scope != CitedScope || graph.ContentHash != SignificanceSession.Hash(graph with { ContentHash = null }) ||
                        !SameOverlap(graph.Sources)) return;
                }
                else if (graph.SourceHash != current.SourceHash) return;
                var candidates = graph.Claims.ToDictionary(c => c.Id);
                var original = graph.Sources.ToDictionary(s => s.Id);
                var verdicts = graph.ArgumentAudits.SelectMany(a => a.Arguments).ToDictionary(v => v.Id);
                foreach (var edge in graph.Arguments)
                {
                    token.ThrowIfCancellationRequested();
                    if (verdicts.TryGetValue(edge.Id, out var verdict)) Add(edge, verdict, candidates, original);
                }
            }
            catch (Exception e) when (Unreadable(e)) { }
        }

        void LoadReceipts(string path, string stageCache)
        {
            if (!Directory.Exists(path) || !Directory.Exists(stageCache)) return;
            var files = Directory.EnumerateFiles(path, "nonfiction-audit-links-*.routing.json")
                .Select(file => (file, name: ReceiptName.Match(Path.GetFileName(file))))
                .Where(row => row.name.Success).ToLookup(row => row.name.Groups["key"].Value);
            foreach (var group in files.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (files.Contains(group.Key + "a") || files.Contains(group.Key + "b")) continue;
                // If a later revision exists it supersedes the previous list, even when it was interrupted.
                int last = group.Max(row => int.Parse(row.name.Groups["round"].Value));
                var round = group.Where(row => row.name.Groups["round"].Value == last.ToString()).ToArray();
                bool repaired = round.Any(row => row.name.Groups["repair"].Success);
                var latest = round.Where(row => row.name.Groups["repair"].Success == repaired).Take(2).ToArray();
                if (latest.Length != 1) continue;
                var (file, name) = latest[0];
                try
                {
                    var route = ReadJson<Route>(file);
                    if (route.Stage != "nf-verify") continue;
                    string prefix = file[..^".routing.json".Length];
                    var validation = ReadJson<Validation>(prefix + ".validation.json");
                    if (validation.Stage != route.Stage || validation.Policy != "routed-validation-v1" ||
                        validation.RawHash != validation.AcceptedHash) continue;
                    string raw = ResultStore.ReadText(prefix + ".response.json");
                    if (ResultStore.Hash(raw) != validation.AcceptedHash) continue;
                    var routed = OriginalRequest(stageCache, route);
                    if (routed == null) continue;
                    var (requestPath, digest) = routed.Value;
                    var request = ReadJson<Request>(requestPath);
                    string system = request.System.ReplaceLineEndings("\n");
                    if (system != NonfictionProtocol.LinkAudit.ReplaceLineEndings("\n") || request.CacheInput != null ||
                        ResultStore.Hash(system + "\n" + request.Input) != digest) continue;
                    string shortHash = name.Groups["hash"].Value;
                    if (!new[] { digest, ResultStore.Hash(system.ReplaceLineEndings("\r\n") + "\n" + request.Input) }
                        .Any(hash => hash.StartsWith(shortHash, StringComparison.Ordinal))) continue;
                    var input = JsonSerializer.Deserialize<Input>(request.Input, Json)!;
                    var audit = RetellingProtocol.Parse<NonfictionArgumentAudit>(raw);
                    NonfictionValidation.Arguments(new(input.Arguments), input.Targets, input.Candidates, input.Source);
                    NonfictionValidation.ArgumentAudit(audit, input.Arguments);
                    var candidates = input.Candidates.ToDictionary(c => c.Id);
                    var original = input.Source.ToDictionary(s => s.Id);
                    var verdicts = audit.Arguments.ToDictionary(v => v.Id);
                    foreach (var edge in input.Arguments) Add(edge, verdicts[edge.Id], candidates, original);
                }
                catch (Exception e) when (Unreadable(e)) { }
            }
        }

        void Add(NonfictionArgument edge, NonfictionVerdict verdict,
            Dictionary<string, NonfictionClaim> candidates, Dictionary<string, NonfictionSource> original)
        {
            if (verdict.Verdict != "supported" || string.IsNullOrWhiteSpace(verdict.Reason)) return;
            var previous = edge.Premises.Append(edge.Conclusion).Select(id => candidates[id]).ToArray();
            var endpoints = previous.Select(Resolve).ToArray();
            if (endpoints.Any(c => c == null)) return;
            if (previous.SelectMany(c => c.Evidence).Concat(edge.Evidence).Distinct()
                .Any(id => !sources.TryGetValue(id, out var now) || !original.TryGetValue(id, out var old) || now != old)) return;
            var matched = endpoints.OfType<NonfictionClaim>().ToArray();
            var mapped = edge with { Premises = matched[..^1].Select(c => c.Id).ToArray(), Conclusion = matched[^1].Id, Origin = "saved-audit" };
            // Validate just the participating endpoints. Never trust a final graph solely on file name or hash.
            NonfictionValidation.Arguments(new([mapped]), [matched[^1]], matched, mapped.Evidence.Select(id => sources[id]).ToArray());
            string id = "saved:" + SignificanceSession.Hash(new { mapped.Kind, Premises = mapped.Premises.Order(StringComparer.Ordinal),
                mapped.Conclusion, mapped.Conditions, Evidence = mapped.Evidence.Order(StringComparer.Ordinal) })[..24];
            result.TryAdd(id, new(mapped with { Id = id }, verdict with { Id = id }));
        }

        NonfictionClaim? Resolve(NonfictionClaim old)
        {
            bool Same(NonfictionClaim c) => old.Text == c.Text && old.Kind == c.Kind && old.Stance == c.Stance &&
                old.Conditions == c.Conditions && old.Evidence.SequenceEqual(c.Evidence) && old.Concepts.SequenceEqual(c.Concepts);
            if (claims.TryGetValue(old.Id, out var direct) && Same(direct)) return direct;
            var matches = sameText[old.Text].Where(Same).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        bool SameOverlap(NonfictionSource[] previous)
        {
            bool found = false;
            foreach (var source in previous)
            {
                if (!sources.TryGetValue(source.Id, out var now)) continue;
                if (now != source) return false;
                found = true;
            }
            return found;
        }
    }

    internal static IEnumerable<string> GraphPaths(string bookFolder) =>
        from chunk in Folders(Path.Combine(bookFolder, "chunks"))
        from variant in Folders(Path.Combine(chunk, "retelling-nonfiction"))
        let path = Path.Combine(variant, Nonfiction.Mode, "argument-graph.json")
        where File.Exists(path)
        select path;

    internal static IEnumerable<(string Receipts, string StageCache)> ReceiptStores(string bookFolder)
    {
        var data = Directory.GetParent(Path.GetFullPath(bookFolder))?.Parent;
        if (data == null) yield break;
        foreach (var cache in Folders(Path.Combine(bookFolder, "nonfiction-request-cache")))
            yield return (Path.Combine(cache, "requests"), Path.Combine(data.FullName, "stage-request-cache"));
    }

    internal static string? OriginalRequestPath(string stageCache, string routeFile)
    {
        try { return OriginalRequest(stageCache, ReadJson<Route>(routeFile))?.Path; }
        catch (Exception e) when (Unreadable(e)) { return null; }
    }

    private static (string Path, string Digest)? OriginalRequest(string stageCache, Route route)
    {
        if (route.Stage != "nf-verify") return null;
        string name = Path.GetFileName(route.Response);
        const string suffix = ".response.json";
        if (!name.EndsWith(suffix, StringComparison.Ordinal)) return null;
        string digest = name[..^suffix.Length];
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) return null;
        string budget = route.ContextTokens == 0 && route.OutputTokens == 0 ? "" :
            $"\ncontext={route.ContextTokens};output={route.OutputTokens}";
        string model = ResultStore.Hash(route.Provider + "\n" + route.Model + budget);
        return (Path.Combine(stageCache, route.Stage, model, digest + ".request.json"), digest);
    }

    private static string[] Folders(string path) => Directory.Exists(path) ? Directory.GetDirectories(path) : [];
    private static T ReadJson<T>(string path)
    {
        using var stream = ResultStore.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("Пустой файл кэша связей.");
    }
    private static bool Unreadable(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or
        JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or NullReferenceException;
}
