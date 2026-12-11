using System.Text.RegularExpressions;

namespace BookForm;

public sealed record NonfictionConcept(string Term, string[] Claims, string[] Sources);
public sealed record NonfictionConceptRelation(string Subject, string Predicate, string Object, string Claim, string[] Sources);
public sealed record NonfictionQuestion(string Passage, string Text, string[] Answers, string[] Steps);
public sealed record NonfictionGraphs(NonfictionConcept[] Concepts, NonfictionConceptRelation[] Relations, NonfictionQuestion[] Questions);
public sealed record NonfictionGraphRun(decimal LimitUsd, decimal ReservedUsd, int LunaRequests, int TerraRequests, int RetainedSteps, int Bridges, string Status)
{
    public int Rewrites { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionRunStatus? RunStatus { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionDeferredFragment[]? DeferredFragments { get; init; }
}

internal static partial class NonfictionGraphAnalysis
{
    internal const string Revision = "graph-editorial-roles-v2";
    [GeneratedRegex(@"^(?:ISBN(?:-1[03])?\s*:?[ \t]+[0-9Xx\-– ]+|(?:УДК|ББК)\s*:?\s+\d[0-9.() /-]*|[©]\s+.+\b\d{4}\b[.]?|(?:все права защищены|all rights reserved)[.]?|(?:создано|подготовлено) в (?:интеллектуальной )?издательской системе .+|(?:аннотация|выходные данные|оглавление|содержание|abstract|contents)[.]?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicationLine();

    internal static bool IsQuestion(string text) => text.Trim().TrimEnd('»', '”', '\"').EndsWith('?');

    [GeneratedRegex(@"^(?:(?:и |но )?поэтому|следовательно|так что|вот почему|отсюда следует|таким образом)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Conclusion();
    [GeneratedRegex(@"^(?:но )?(?:и редкость полезна до|это (?:верно|справедливо|относится)|только (?:при|для)|за исключением)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Limitation();
    [GeneratedRegex(@"^(?:ведь|потому что|дело в том,? что)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Reason();
    [GeneratedRegex(@"^(?:к примеру|например|в качестве примера)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Example();
    [GeneratedRegex(@"^(?:(?:а|но|и)\s+)?(?:он|она|оно|они|это|эти|такой|того|ему|его|её|их|там|при этом)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Dependent();
    [GeneratedRegex(@"\b(?:думаю|предположим|вероятно|возможно|предполага\w*|если бы|могла бы|могли бы)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Tentative();
    [GeneratedRegex(@"\b(?:по словам|по мнению|согласно|считалось|как полагали|по данным|как утвержда\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Attributed();
    [GeneratedRegex(@"^(?:итак|продолжим|ну что ж|ой ли|об этом чуть позже)[.?!…]*$", RegexOptions.IgnoreCase)]
    private static partial Regex EmptyRhetoric();
    [GeneratedRegex(@"^(?<term>[\p{L}\p{M}][\p{L}\p{M} -]{1,55})\s*[–—]\s*(?:это\s+)?(?<definition>[^?]{3,140})[.!]$", RegexOptions.IgnoreCase)]
    private static partial Regex Definition();
    [GeneratedRegex(@"\b[\p{L}\p{M}]{5,}\b")]
    private static partial Regex Terms();

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
        { "почему", "поэтому", "который", "поскольку", "следовательно", "однако", "прежде", "например", "следует", "потому", "только", "таким", "образом" };

    internal static NonfictionDocument Read(BookDocument book, NonfictionSource[] sources, string[] limitations, CancellationToken token)
    {
        var claims = new List<NonfictionClaim>();
        var coverage = new List<NonfictionCoverage>();
        var seen = new Dictionary<(int Paragraph, string Component, string Text), int>();
        NonfictionSource? previous = null;
        var headerRows = RepeatedHeaderRows(book, sources);
        foreach (var range in sources.GroupAdjacent(s => (s.Component, s.Paragraph, s.Sentence)))
        {
            token.ThrowIfCancellationRequested();
            var anchor = range[0];
            string literal = string.Concat(range.Select(s => s.Text)).Trim();
            bool hasContent = literal.Any(char.IsLetterOrDigit) && !EmptyRhetoric().IsMatch(literal);
            bool structure = anchor.Heading && !Definition().IsMatch(literal) ||
                anchor.Component == "body" && (headerRows.Contains(anchor.Id) || PublicationLine().IsMatch(literal));
            bool question = IsQuestion(literal);
            if (structure || question || !hasContent)
            {
                string reason = structure ? "Навигация или сведения об издании. Строка сохранена в оригинале." :
                    question ? "Вопрос автора. Строка сохранена как подводка." : "Сохранено в оригинале.";
                foreach (var row in range)
                    coverage.Add(new(row.Id, structure ? "structure" : "rhetoric", [], reason));
                previous = structure ? null : range[^1];
                continue;
            }

            string[] owned = range.Select(s => s.Id).ToArray();
            bool needsContext = Dependent().IsMatch(literal) && previous is not null &&
                previous.Component == anchor.Component && previous.Chapter == anchor.Chapter &&
                previous.Paragraph == anchor.Paragraph && previous.Text.Trim().Any(char.IsLetterOrDigit);
            string[] evidence = needsContext ? [.. owned, previous!.Id] : owned;
            var key = (anchor.Paragraph, anchor.Component, literal);
            if (!needsContext && seen.TryGetValue(key, out int index))
            {
                var original = claims[index];
                claims[index] = original with { Evidence = [.. original.Evidence, ..owned] };
                foreach (var row in range) coverage.Add(new(row.Id, "repetition", [original.Id], "Дословный повтор внутри абзаца."));
            }
            else
            {
                string id = "g:" + anchor.Id;
                string text = needsContext ? previous!.Text.Trim() + " " + literal : literal;
                string kind = Definition().IsMatch(literal) ? "definition" :
                    Conclusion().IsMatch(literal) ? "conclusion" :
                    Tentative().IsMatch(literal) ? "hypothesis" :
                    Reason().IsMatch(literal) ? "explanation" : "observation";
                string stance = Attributed().IsMatch(literal) || literal.StartsWith('«') ? "reported" :
                    Tentative().IsMatch(literal) ? "hypothetical" : "author";
                string condition = Limitation().IsMatch(literal) || literal.Contains("если", StringComparison.OrdinalIgnoreCase) ? literal : "";
                claims.Add(new(id, text, kind, stance, condition, Keywords(text), evidence));
                foreach (var row in range) coverage.Add(new(row.Id, "claims", [id], ""));
                if (!needsContext) seen[key] = claims.Count - 1;
            }
            previous = range[^1];
        }

        if (claims.Count == 0) limitations = [..limitations, "В оригинале не найдено содержательных утверждений."];
        var extraction = new NonfictionExtraction(claims.ToArray(), coverage.ToArray());
        var audit = new NonfictionExtractionAudit(
            claims.Select(c => new NonfictionVerdict(c.Id, "supported", "Составлено из точных исходных фрагментов.")).ToArray(),
            coverage.Select(c => new NonfictionVerdict(c.Source, c.Claims.Length > 0 ? "covered" : "nonsemantic",
                c.Claims.Length > 0 ? "Исходный фрагмент учтён." : c.Reason)).ToArray(), []);
        return new(Nonfiction.GraphPolicy, ResultStore.BookId(book), NonfictionSourceIndex.Fingerprint(book),
            sources, extraction.Claims, extraction.Coverage, [audit], [], [], [], [], limitations, "") { InputsHash = Revision };
    }

    private static HashSet<string> RepeatedHeaderRows(BookDocument book, NonfictionSource[] sources)
    {
        // Flat FB2 and TXT may repeat the cover blocks as ordinary text. Require a
        // publication marker near the repeat before treating a short prefix as metadata.
        var prefix = sources.TakeWhile(s => s.Component == "body" && s.Paragraph <= 12).ToArray();
        var result = new HashSet<string>();
        if (!prefix.Any(s => PublicationLine().IsMatch(s.Text.Trim()))) return result;
        foreach (var group in prefix.GroupBy(s => s.Paragraph)
            .Where(g => g.Count() <= 3)
            .GroupBy(g => string.Join(" ", g.Select(s => s.Text.Trim())), StringComparer.OrdinalIgnoreCase))
        {
            string label = group.Key;
            bool matchesMetadata = label.Equals(book.Author, StringComparison.OrdinalIgnoreCase) ||
                label.Equals(book.Title, StringComparison.OrdinalIgnoreCase);
            bool repeatedCaption = group.Count() > 1 && label.Length is > 0 and <= 90 &&
                !label.Any(char.IsDigit) && !label.Contains('.') && !label.Contains('!');
            if (matchesMetadata || repeatedCaption)
                result.UnionWith(group.SelectMany(p => p).Select(row => row.Id));
        }
        return result;
    }

    private static IEnumerable<T[]> GroupAdjacent<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key)
    {
        using var iterator = source.GetEnumerator();
        if (!iterator.MoveNext()) yield break;
        var group = new List<T> { iterator.Current };
        var current = key(iterator.Current);
        while (iterator.MoveNext())
        {
            var next = key(iterator.Current);
            if (!EqualityComparer<TKey>.Default.Equals(current, next))
            {
                yield return group.ToArray();
                group.Clear();
                current = next;
            }
            group.Add(iterator.Current);
        }
        yield return group.ToArray();
    }

    internal static string[] Keywords(string text) =>
        Terms().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(t => !Stop.Contains(t)).Distinct().Take(12).ToArray();

    internal static NonfictionArgument[] ExplicitSteps(NonfictionDocument document, CancellationToken token)
    {
        var source = document.Sources.ToDictionary(s => s.Id);
        var edges = NonfictionSourceGraph.Build(document.Sources, document.Claims, token).ToList();
        var seen = edges.Select(Signature).ToHashSet();
        for (int i = 1; i < document.Claims.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var before = document.Claims[i - 1];
            var after = document.Claims[i];
            var head = source[after.Evidence[0]];
            var preceding = source[before.Evidence[0]];
            if (head.Component != preceding.Component || head.Chapter != preceding.Chapter ||
                head.Sentence != preceding.Sentence + 1 || head.Paragraph != preceding.Paragraph ||
                after.Stance != "author" || before.Stance != "author" ||
                before.Text.EndsWith('?') || after.Text.EndsWith('?'))
                continue;

            string literal = head.Text.Trim();
            if (Reason().IsMatch(literal) && !literal.Contains('?', StringComparison.Ordinal))
                Add(after, before, "supports", "Автор явно вводит обоснование в следующем предложении.");
            else if (Example().IsMatch(literal))
                Add(after, before, "illustrates", "Автор явно вводит пример к предыдущему утверждению.");

            void Add(NonfictionClaim from, NonfictionClaim to, string kind, string reading)
            {
                var a = new NonfictionArgument("explicit:" + head.Id + ":" + kind, [from.Id], to.Id, kind, reading, "",
                    from.Evidence.Concat(to.Evidence).Distinct().ToArray()) { Origin = "source-graph" };
                if (seen.Add(Signature(a))) edges.Add(a);
            }
        }
        return edges.ToArray();
    }

    internal static string Signature(NonfictionArgument a) =>
        string.Join("|", a.Premises.Order()) + ">" + a.Conclusion + ":" + a.Kind;

    internal static int AnalysisPriority(NonfictionSource[] sources)
    {
        return sources.Sum(s =>
        {
            string text = s.Text.Trim();
            return s.Heading ? 0 : Conclusion().IsMatch(text) || Limitation().IsMatch(text) ? 4 :
                Reason().IsMatch(text) || Tentative().IsMatch(text) || text.Contains("вывод", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        });
    }

    internal static bool Valid(NonfictionDocument d)
    {
        if (d.Graphs is not { } graphs) return false;
        var refs = d.Sources.Select(s => s.Id).ToHashSet();
        var byClaim = d.Claims.ToDictionary(c => c.Id);
        bool Addressed(string[] ids) => ids.Length > 0 && ids.Distinct().Count() == ids.Length && ids.All(refs.Contains);
        if (!d.Claims.All(c => Addressed(c.Evidence))) return false;
        var steps = d.Arguments.ToDictionary(a => a.Id);
        if (!steps.Values.All(a => Addressed(a.Evidence) && a.Premises.Length > 0 &&
            a.Premises.Distinct().Count() == a.Premises.Length && !a.Premises.Contains(a.Conclusion) &&
            a.Premises.Append(a.Conclusion).All(id => byClaim.TryGetValue(id, out var c) && c.Evidence.Intersect(a.Evidence).Any())))
            return false;
        if (!graphs.Concepts.All(c => Addressed(c.Sources) && c.Claims.Length > 0 && c.Claims.All(byClaim.ContainsKey)) ||
            !graphs.Relations.All(r => Addressed(r.Sources) && byClaim.TryGetValue(r.Claim, out var c) && r.Sources.All(c.Evidence.Contains)))
            return false;
        var passages = d.Passages.ToDictionary(p => p.Id);
        return graphs.Questions.Length == passages.Count && graphs.Questions.Select(q => q.Passage).Distinct().Count() == passages.Count &&
            graphs.Questions.All(q => passages.TryGetValue(q.Passage, out var p) && !string.IsNullOrWhiteSpace(q.Text) &&
                p.Leads != null && q.Answers.SequenceEqual(p.Leads) && q.Answers.All(byClaim.ContainsKey) &&
                q.Steps.SequenceEqual(p.Audit.Arguments.Select(a => a.Id)) && q.Steps.All(steps.ContainsKey));
    }

    internal static NonfictionGraphs Describe(NonfictionDocument d, NonfictionQuestion[] questions)
    {
        var concepts = d.Claims.SelectMany(c => c.Concepts.Select(t => (Term: t, Claim: c)))
            .GroupBy(x => x.Term, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Count()).Take(500)
            .Select(g => new NonfictionConcept(g.Key, g.Select(x => x.Claim.Id).ToArray(),
                g.SelectMany(x => x.Claim.Evidence).Distinct().ToArray())).ToArray();
        var relations = d.Claims.Where(c => c.Kind == "definition").Select(c => (Claim: c, Match: Definition().Match(c.Text)))
            .Where(x => x.Match.Success)
            .Select(x => new NonfictionConceptRelation(x.Match.Groups["term"].Value, "означает",
                x.Match.Groups["definition"].Value, x.Claim.Id, x.Claim.Evidence)).ToArray();
        return new(concepts, relations, questions);
    }
}
