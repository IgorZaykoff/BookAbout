// Строит граф научпопа с привязкой к исходным фрагментам. Адреса оригинала нужны как при обработке,
// так и при открытии результата в ридере.

using System.Text.RegularExpressions;

namespace BookForm;

/// <summary>Resolves explicit argument cues against the original text and the claim evidence index.</summary>
internal static class NonfictionSourceGraph
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private const string Discourse =
        @"(?<conclusion>именно поэтому|поэтому|следовательно|из этого следует,? что|отсюда следует,? что)" +
        @"|(?<reason>потому что|поскольку|так как)" +
        @"|(?<contrast>тем не менее|однако|напротив)" +
        @"|(?<example>например|к примеру)" +
        @"|(?<limit>это (?:справедливо|верно) (?:только|лишь)|это правило (?:действует|применимо) (?:только|лишь))";

    private static readonly Regex Initial = new(@"^(?:" + Discourse + @")\b", Options);
    private static readonly Regex Internal = new(@"[,;]\s*(?:(?<cause>из-за чего|вследствие чего)|" + Discourse + @")\b", Options);
    private static readonly Regex Joint = new(
        @"^(?:(?:только|лишь) (?:из (?:этих|указанных) двух (?:фактов|наблюдений|условий|предпосылок) " +
        @"(?:вместе|в совокупности) следует|сочетание (?:этих|указанных) двух (?:фактов|наблюдений|условий|предпосылок) " +
        @"позволяет (?:заключить|утверждать))),? что\b", Options);
    private static readonly Regex QuotedPremise = new(
        @"^из (?:утверждения|наблюдения|положения|определения|принципа)\s+«(?<quote>[^«»]+)»\s+" +
        @"(?<marker>следует|вытекает),?\s+что\s+(?<conclusion>.+)$", Options);
    private static readonly Regex RemoteScope = new(
        @"\b(?:вышесказанн\w*|вышеперечисленн\w*|(?:выше|ранее) (?:упомянут\w*|приведен\w*|сказан\w*)|" +
        @"как (?:мы|уже) (?:видели|говорили|отмечали)|по (?:всем этим|перечисленным) причинам|" +
        @"возвращаясь к|во-первых|во-вторых|в-третьих)\b", Options);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private sealed record Rule(string Kind, bool Reverse, string Description);

    internal static bool RefersAway(string text) => RemoteScope.IsMatch(text);

    internal static (string Kind, bool Reverse, string Marker, int Index, int End)? Cue(string sourceText, bool initial)
    {
        var matches = (initial ? Initial : Internal).Matches(sourceText);
        if (matches.Count != 1 || !TopLevel(sourceText, matches[0].Index)) return null;
        var match = matches[0];
        var rule = Describe(match);
        return (rule.Kind, rule.Reverse, match.Value.TrimStart(',', ';', ' '), match.Index, match.Index + match.Length);
    }

    public static NonfictionArgument[] Build(NonfictionSource[] sources, NonfictionClaim[] claims, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var evidenceIndex = claims.SelectMany(claim => claim.Evidence.Select(id => (id, claim)))
            .ToLookup(pair => pair.id, pair => pair.claim, StringComparer.Ordinal);
        var quotations = sources.Select((source, index) => (source, index))
            .Where(row => IsStatement(row.source))
            .ToLookup(row => (row.source.Component, Literal(row.source.Text)), row => row.index);
        var result = new List<NonfictionArgument>();
        int paragraphStart = 0;

        for (int i = 0; i < sources.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = sources[i];
            if (i == 0 || sources[i - 1].Component != current.Component || sources[i - 1].Paragraph != current.Paragraph)
                paragraphStart = i;
            if (!IsStatement(current))
                continue;

            string text = current.Text.Trim();
            var quoted = QuotedPremise.Match(text);
            if (quoted.Success)
            {
                // A quoted earlier proposition can be resolved across paragraphs or chapters. A repeated
                // quotation has no unique referent, even if one occurrence happens to be nearer.
                var matches = quotations[(current.Component, Literal(quoted.Groups["quote"].Value))].Take(2).ToArray();
                if (matches.Length == 1 && matches[0] < i)
                {
                    var earlier = sources[matches[0]];
                    var premise = Endpoint(earlier, earlier.Text);
                    var conclusion = Endpoint(current, quoted.Groups["conclusion"].Value, allowWhole: true);
                    Add([premise], conclusion, "supports", "Вывод прямо отсылает к дословно приведённому положению.", [earlier, current]);
                }
                continue;
            }

            var joint = Joint.Match(text);
            if (joint.Success)
            {
                if (i == paragraphStart + 2 && Adjacent(sources[i - 2], sources[i - 1]) && Adjacent(sources[i - 1], current) &&
                    IsStatement(sources[i - 2]) && IsStatement(sources[i - 1]))
                {
                    var first = sources[i - 2];
                    var second = sources[i - 1];
                    Add([Endpoint(first, first.Text), Endpoint(second, second.Text)],
                        Endpoint(current, text[joint.Length..], allowWhole: true), "supports",
                        $"Автор прямо объединяет два основания словами «{joint.Value}».", [first, second, current]);
                }
                continue;
            }

            // A paragraph-initial premise followed immediately by a marked second sentence forms a
            // bounded pair. Later summaries may refer to a whole passage. Never guess the last sentence.
            var opening = Initial.Match(text);
            if (opening.Success && i > 0 && Adjacent(sources[i - 1], current) && IsStatement(sources[i - 1]) &&
                !RemoteScope.IsMatch(text) && !RemoteScope.IsMatch(sources[i - 1].Text))
            {
                var previous = sources[i - 1];
                var rule = Describe(opening);
                // A separately extracted proposition that cites exactly these two sentences can
                // bind a later connective inside a paragraph. It is never used as either endpoint.
                bool jointWitness = evidenceIndex[current.Id].Any(c => c.Stance == "author" &&
                    c.Evidence.Length == 2 && c.Evidence.Contains(previous.Id));
                // A subordinate reason at the beginning can be followed by its own main clause.
                // Only treat a standalone "Потому что ..." as a backward reference.
                if ((i == paragraphStart + 1 || jointWitness) && (rule.Kind != "supports" || !rule.Reverse ||
                    (opening.Value.Equals("потому что", StringComparison.OrdinalIgnoreCase) &&
                     (jointWitness || !text[opening.Length..].Contains(',')))))
                {
                    Link(Endpoint(previous, previous.Text), Endpoint(current, text[opening.Length..], allowWhole: true),
                        rule, opening.Value, [previous, current]);
                }
            }

            // One sentence sometimes owns several independently extracted claims. Bind both clauses
            // literally, without dropping negation, units, attribution or qualifiers to obtain a match.
            var markers = Internal.Matches(text);
            if (markers.Count != 1 || !TopLevel(text, markers[0].Index))
                continue;
            var marker = markers[0];
            var left = Endpoint(current, text[..marker.Index], clauseOnly: true);
            var right = Endpoint(current, text[(marker.Index + marker.Length)..], clauseOnly: true);
            Link(left, right, Describe(marker), marker.Value.TrimStart(',', ';', ' '), [current]);
        }
        return result.ToArray();

        NonfictionClaim? Endpoint(NonfictionSource source, string clause, bool allowWhole = false, bool clauseOnly = false)
        {
            var candidates = evidenceIndex[source.Id];
            string literal = Literal(clause);
            if (literal.Length == 0)
                return null;
            var matches = candidates.Where(claim =>
                Literal(claim.Text) == literal || (allowWhole && Literal(claim.Text) == Literal(source.Text))).Take(2).ToArray();
            if (matches.Length > 0)
                return matches.Length == 1 && matches[0].Stance == "author" ? matches[0] : null;
            if (clauseOnly)
                return null;
            // A paraphrase can stand for a sentence when it is the sole single-source assertion.
            // Multi-source assertions can identify the span, not its independent logical endpoints.
            var owners = candidates.Where(c => c.Evidence.Length == 1).Take(2).ToArray();
            return owners is [var only] && only.Stance == "author" ? only : null;
        }

        void Link(NonfictionClaim? left, NonfictionClaim? right, Rule rule, string marker, NonfictionSource[] evidence)
        {
            Add([rule.Reverse ? right : left], rule.Reverse ? left : right, rule.Kind,
                $"Слова «{marker}» {rule.Description}.", evidence);
        }

        void Add(NonfictionClaim?[] premises, NonfictionClaim? conclusion, string kind, string reason, NonfictionSource[] evidence)
        {
            if (conclusion == null || premises.Any(claim => claim == null))
                return;
            var endpoints = premises.OfType<NonfictionClaim>().Append(conclusion).ToArray();
            if (endpoints.Select(c => c.Id).Distinct().Count() != endpoints.Length)
                return;
            string conditions = string.Join(" ", endpoints.Select(c => c.Conditions).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            string[] addresses = evidence.Select(s => s.Id).Concat(endpoints.SelectMany(c => c.Evidence)).Distinct().ToArray();
            result.Add(new($"r{result.Count + 1:D6}", endpoints[..^1].Select(c => c.Id).ToArray(),
                conclusion.Id, kind, reason, conditions, addresses));
        }
    }

    private static Rule Describe(Match marker)
    {
        if (marker.Groups["example"].Success) return new("illustrates", true, "вводят пример к предыдущему утверждению");
        if (marker.Groups["reason"].Success) return new("supports", true, "вводят основание сформулированного вывода");
        if (marker.Groups["cause"].Success) return new("causes", false, "прямо указывают на причину описанного следствия");
        if (marker.Groups["limit"].Success) return new("qualifies", true, "задают границы применимости утверждения");
        if (marker.Groups["contrast"].Success) return new("contrasts", false, "сопоставляют два утверждения");
        return new("supports", false, "вводят вывод из указанного основания");
    }

    private static bool Adjacent(NonfictionSource first, NonfictionSource second) =>
        first.Component == second.Component && first.Chapter == second.Chapter && first.Paragraph == second.Paragraph &&
        first.Sentence + 1 == second.Sentence && first.End == second.Start;

    private static bool IsStatement(NonfictionSource source)
    {
        var text = source.Text.Trim();
        return !source.Heading && string.IsNullOrEmpty(source.Context) && text.Length > 0 &&
            char.IsLetterOrDigit(text[0]) && !text.Contains('?') && !text.EndsWith(':');
    }

    private static string Literal(string text) =>
        Whitespace.Replace(text.Trim().TrimStart(',').TrimEnd('.', '!', '…').Trim(), " ").ToUpperInvariant();

    private static bool TopLevel(string text, int end)
    {
        int depth = 0;
        bool quoted = false;
        for (int i = 0; i < end; i++)
        {
            if (text[i] is '«' or '(' or '[' or '“' or '„') depth++;
            else if (text[i] is '»' or ')' or ']' or '”') depth--;
            else if (text[i] == '"') quoted = !quoted;
        }
        return depth == 0 && !quoted;
    }
}
