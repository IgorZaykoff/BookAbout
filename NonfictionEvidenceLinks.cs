// Сопоставляет утверждения с конкретными свидетельствами в оригинале. Близость абзацев и цитаты
// рассматриваются в контексте соответствующего тезиса.

using System.Text.RegularExpressions;

namespace BookForm;

public sealed record NonfictionEvidenceLink(string Kind, string From, string To, string[] Evidence, string Claim);

// A source may explicitly relate clauses without supplying two separate thesis IDs.
// Keeping those links at source level preserves that distinction in the reading graph.
internal static class NonfictionEvidenceLinks
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Word = new(@"[\p{L}\d]+", RegexOptions.Compiled);
    private static readonly Regex Predicate = new(
        @"\b(?:[а-яё]{2,}(?:ет|ёт|ут|ют|ат|ят|ит|ется|ится|утся|ются|атся|ятся|л(?:ся|[аои](?:сь)?)?)|стал[аио]?|был[аои]?|есть|нет|можно|нельзя|способен|прав|верн[оаы]?|нужен|нужна|важен|важно|раньше|выше|ниже|меньше|больше|is|was|are|were)\b|\s[—–]\s", Options);
    private static readonly Regex Unbound = new(
        @"\b(?:как будто|будто бы|предположим|допустим|говор(?:ят|ил[аио]?)|пишет|злорадству\w*|иронизиру\w*|утвержда(?:ют|ет|л[аио]?)|заявил[аио]?|счита(?:ется|л[аио]?)|по словам|по мнению|согласно|точка зрения|не (?:потому|поэтому|значит|означает|следует из)|не только)\b", Options);
    private static readonly Regex Fragment = new(
        @"^(?:котор(?:ая|ое|ый|ые|ых)|что|а также)\b|^(?:может быть|как бы там ни было|не знаю, как вам, читатели)$|\b(?:что|если|потому|поскольку|так как|кроме|из-за|и|но|не|ни|при|у|к|одним|одной|призвана была)$", Options);
    private static readonly Regex Qualification = new(
        @"^(?:но\s+|однако\s+)?(?:это(?:т вывод)?|вывод|результат|правило|ограничение)\s+(?:применим\w*|относится|действует|верн\w*|справедлив\w*|касается)\s+(?:только|лишь|исключительно)\b", Options);
    private static readonly Regex Reason = new(@"^(?:ведь|дело в том,? что|причина в том,? что)\b", Options);
    private static readonly Regex But = new(@"[,;]\s*но\s+", Options);
    private static readonly Regex Scope = new(@"[,;]\s*(?:(?:однако|но)\s+)?(?:только|лишь)\s+(?:если|при (?:условии|температуре|давлении|наличии)|для|в пределах)\b", Options);
    private static readonly Regex Conditional = new(@"\bесли\b",Options);
    private static readonly Regex Editorial = new(
        @"\b(?:оставим|перечислим|перечислить|верн[её]мся к|перейд[её]м к|напомним|обсудим)\b[^.!?]{0,100}\b(?:терминолог\w*|определени\w*|предыдущ\w* глав\w*|следующ\w* глав\w*)\b",Options);

    internal static NonfictionEvidenceLink[] Build(NonfictionDocument document)
    {
        var owners = document.Coverage.Where(r => r.Role == "claims").ToDictionary(r => r.Source, r => r.Claims);
        var claims = document.Claims.ToDictionary(c => c.Id);
        var sources = document.Sources;
        var quoted = QuotedSources(sources);
        var links = new List<NonfictionEvidenceLink>();
        var seen = new HashSet<(string Kind,string From,string To,string Owner)>();
        int first = 0;
        for (int i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            if (i == 0 || sources[i-1].Component != source.Component || sources[i-1].Paragraph != source.Paragraph) first = i;
            if (!CanRead(i) || Owner(source) is not {} owner) continue;
            string text = source.Text.Trim();
            var marker = NonfictionSourceGraph.Cue(text,initial:false);
            var scope = Scope.Match(text);
            var but = But.Matches(text);
            if (scope.Success && (scope.NextMatch().Success || but.Any(m => m.Index != scope.Index))) continue;
            if (scope.Success && marker?.Index == scope.Index) marker = null;
            // Multiple different connectives can share or nest scopes. One arrow would be incomplete.
            if (marker != null && (but.Count > 0 || scope.Success)) continue;
            if (marker is {} inner)
            {
                string before = text[..inner.Index].Trim();
                string after = text[inner.End..].TrimStart(' ',',');
                var kind = Kind(inner.Kind,inner.Reverse);
                // A parenthetical "например," inside a clause cannot split the subject
                // from its predicate ("В Германии, например, существовала ...").
                if (kind == "illustrates" && (text[inner.End..].TrimStart().StartsWith(',') ||
                    !Predicate.IsMatch(before) || !Predicate.IsMatch(after))) continue;
                if (kind == "qualifies") after = text[inner.Index..].TrimStart(' ',',',';');
                Pair(kind,before,after,inner.Reverse,owner,[source], requirePredicates:kind == "contrasts");
                continue;
            }
            if (scope.Success)
            {
                Pair("qualifies", text[..scope.Index].Trim(),text[scope.Index..].TrimStart(',',';',' '),
                    reverse:true, owner, [source]);
                continue;
            }
            if (but.Count == 1)
            {
                var m = but[0];
                string left = text[..m.Index].Trim(), right = text[(m.Index+m.Length)..].TrimStart();
                if (left.Contains(',') || left.StartsWith("Но ",StringComparison.OrdinalIgnoreCase) ||
                    right.StartsWith("не ",StringComparison.OrdinalIgnoreCase)) continue;
                Pair("contrasts",left,right,
                    reverse:false, owner, [source], requirePredicates:true);
                continue;
            }
            if (but.Count != 0) continue;

            var opening = NonfictionSourceGraph.Cue(text,initial:true);
            var rationale = Reason.Match(text);
            bool limit = Qualification.IsMatch(text);
            if (opening == null && !rationale.Success && !limit) continue;
            string relation = limit ? "qualifies" : opening is {} cue ? Kind(cue.Kind,cue.Reverse) : "supports";
            string tail = opening is {} o ? text[o.End..].TrimStart(' ',',') :
                rationale.Success ? text[rationale.Length..].TrimStart(' ',',') : text;
            bool backwards = limit || rationale.Success || opening?.Reverse == true;
            if (opening is { Kind: "supports", Reverse: true } && tail.Contains(','))
            {
                // In "Поскольку X, Y" the main clause is *here*, not in the previous source.
                int comma = tail.IndexOf(',');
                if (tail.LastIndexOf(',') == comma)
                    Pair("supports",tail[..comma].Trim(),tail[(comma+1)..].Trim(),false,owner,[source],requirePredicates:true);
                continue;
            }
            if (i == first || !Adjacent(sources[i-1],source) || !CanRead(i-1) ||
                Owner(sources[i-1])?.Id != owner.Id) continue;
            var previous = sources[i-1];
            bool attached = NonfictionLocalExtraction.SupportKind(owner,source) is "example" or "explanation" &&
                NonfictionLocalExtraction.SupportKind(owner,previous) == null;
            if (i != first+1 && !attached && owner.Evidence.Length != 2) continue;
            Pair(relation,previous.Text.Trim(),limit || relation == "qualifies" ? text : tail,
                backwards,owner,[previous,source],requirePredicates:relation == "contrasts");
        }
        return links.ToArray();

        bool CanRead(int index)
        {
            var row = sources[index];
            // Long sentences can occupy several immutable addresses. A clause cut at that
            // boundary may have a missing qualification; the full wording stays on the thesis card.
            bool SameSentence(int other) => (uint)other < (uint)sources.Length &&
                sources[other].Component == row.Component && sources[other].Paragraph == row.Paragraph &&
                sources[other].Sentence == row.Sentence;
            return !quoted[index] && !SameSentence(index-1) && !SameSentence(index+1) && Eligible(row);
        }

        NonfictionClaim? Owner(NonfictionSource row)
        {
            if (!owners.TryGetValue(row.Id,out var ids)) return null;
            NonfictionClaim? candidate = null;
            foreach (var id in ids)
            {
                if (!claims.TryGetValue(id,out var claim)) continue;
                if (ids.Length > 1 && !string.Equals(row.Text.Trim(),claim.Text.Trim(),StringComparison.Ordinal)) continue;
                if (candidate != null) return null;
                candidate = claim;
            }
            // A quoted or hypothetical proposition must not reappear as the narrator's unconditional warrant.
            return candidate?.Stance is "author" or "uncertain" ? candidate : null;
        }

        void Pair(string kind,string left,string right,bool reverse,NonfictionClaim owner,
            NonfictionSource[] evidence,bool requirePredicates=false)
        {
            if (!Clause(left) || !Clause(right,kind == "illustrates") ||
                requirePredicates && (!Predicate.IsMatch(left) || !Predicate.IsMatch(right))) return;
            string from = reverse ? right : left, to = reverse ? left : right;
            if (string.Equals(from,to,StringComparison.OrdinalIgnoreCase) || !seen.Add((kind,from,to,owner.Id))) return;
            links.Add(new(kind,from,to,evidence.Select(s => s.Id).ToArray(),owner.Id));
        }
    }

    private static string Kind(string kind,bool reverse) =>
        kind == "causes" || kind == "supports" && !reverse ? "consequence" : kind;

    private static bool Adjacent(NonfictionSource a, NonfictionSource b) =>
        a.Component == b.Component && a.Chapter == b.Chapter && a.Paragraph == b.Paragraph &&
        a.Sentence+1 == b.Sentence && a.End == b.Start;

    private static bool[] QuotedSources(NonfictionSource[] sources)
    {
        var result = new bool[sources.Length];
        var closing = new Stack<char>();
        for (int i = 0; i < sources.Length; i++)
        {
            if (i == 0 || sources[i-1].Component != sources[i].Component) closing.Clear();
            result[i] = closing.Count > 0;
            foreach (char ch in sources[i].Text)
            {
                if (closing.TryPeek(out char next) && ch == next) closing.Pop();
                else if (ch == '«') closing.Push('»');
                else if (ch == '“') closing.Push('”');
                else if (ch == '„') closing.Push('“');
                else if (ch == '"') closing.Push('"');
            }
        }
        return result;
    }

    private static bool Eligible(NonfictionSource source)
    {
        string text = source.Text.Trim();
        if (source.Heading || source.Context.Length > 0 || text.Length == 0 || !(char.IsUpper(text[0]) || char.IsDigit(text[0])) ||
            text.IndexOfAny(['?', '«', '»', '"', '“', '”', '„', '(', ')', '[', ']', ':']) >= 0 ||
            NonfictionSourceGraph.RefersAway(text) || Unbound.IsMatch(text) || Editorial.IsMatch(text)) return false;
        var conditionals = Conditional.Matches(text);
        if (conditionals.Count == 0) return true;
        // "X, только если Y" specifies the scope of X. "Если X, Y, поэтому Z" does not
        // license a separate, unconditional arrow to Z.
        var limit = Scope.Match(text);
        return conditionals.Count == 1 && limit.Success &&
            conditionals[0].Index >= limit.Index && conditionals[0].Index < limit.Index+limit.Length;
    }

    private static bool Clause(string text,bool allowExample=false)
    {
        string bare = text.Trim().TrimEnd('.','!','…',',',';');
        return bare.Length > 0 && char.IsLetterOrDigit(bare[0]) && !Fragment.IsMatch(bare) &&
            Word.Matches(bare).Count >= (allowExample ? 1 : 2);
    }
}
