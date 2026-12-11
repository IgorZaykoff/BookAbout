// Извлекает материал для карточек из исходных абзацев. Разметка различает основной текст, табличные
// строки и дополняющие фрагменты.

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BookForm;

public sealed partial record NonfictionClaim
{
    // These original passages are rendered separately from the wording of an extractive thesis.
    // Omitting null keeps the serialized representation of older, model-authored records intact.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? SupplementalKinds { get; init; }
}

internal static partial class NonfictionLocalExtraction
{
    private sealed record Unit(NonfictionSource[] Rows, string Text)
    {
        public NonfictionSource First => Rows[0];
        public NonfictionSource Last => Rows[^1];
    }

    private sealed class ClaimBuilder(Unit anchor)
    {
        public string Id { get; } = "q:" + anchor.First.Id;
        public List<NonfictionSource> Core { get; } = [];
        public List<NonfictionSource> Evidence { get; } = [];
        public Dictionary<string, string> Supplemental { get; } = [];
        public string LastPart { get; set; } = "";
        public string? LastKind { get; set; }
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex TablePosition = new(
        @"^Таблица\. Строка (?<row>\d+), столбец (?<column>\d+)\. (?<description>.+)$", Options);
    private static readonly Regex EmptyTurn = new(
        @"^(?:Итак|Продолжим|Ну что ж(?:е)?|Верн[её]мся к этому позже|Об этом чуть позже|По порядку)[.!…]*$", Options);
    private static readonly Regex GenericHeading = new(
        @"^(?:(?:глава|часть|книга|раздел|chapter|part|book|section)\s+(?:\d+|[IVXLCDM]+|первая|вторая|третья|четв[её]ртая)|введение|вступление|предисловие|содержание|оглавление|послесловие|заключение|примечания|introduction|conclusion|notes)[.:]?$", Options);
    private static readonly Regex Example = new(
        @"^(?:например\b|к примеру\b|в качестве примера\b|один из примеров\b|возьм[её]м (?:для примера|к примеру)\b|иллюстрацией (?:служит|может служить)\b|for (?:example|instance)\b)", Options);
    private static readonly Regex Explanation = new(
        @"^(?:потому что\b|поскольку\b|причина (?:этого|в том)\b|дело (?:в том|здесь в том)\b|объясняется это\b|иными словами\b|другими словами\b|то есть\b|ведь\b|in other words\b|this is because\b)", Options);
    private static readonly Regex Qualification = new(
        @"^(?:(?:но\s+|однако\s+)?(?:это|такое утверждение|этот вывод|результат|вывод|правило)\s+(?:верн|справедлив|относится|применим|действует|получен|касается)|(?:но\s+|однако\s+)?(?:только|лишь) (?:в|при|для)\b|при условии,? что\b|за исключением\b|исключени(?:е|ем)\s+(?:составля|служ|явля)|this (?:holds|applies) only\b)", Options);
    private static readonly Regex Continuation = new(
        @"^[«“""(—–\s]*(?:(?:но|а|и)\s+)?(?:он|она|оно|они|его|е[её]|их|ему|им|этот|эта|эти|это|этого|такой|такая|такие|там|тогда же|вс[её] вышесказанное|или|а именно|в частности|he|she|they|it|these|those|this)\b", Options);
    private static readonly Regex Abbreviation = new(
        @"(?:\b(?:см|рис|табл|им|проф|акад|стр|напр|т\.\s?е|т\.\s?к|i\.e|e\.g)|\b[А-ЯЁA-Z])\.$", RegexOptions.CultureInvariant);
    private static readonly Regex Conditions = new(
        @"\b(?:если|лишь|только|кроме|при|исключени[ея]|в пределах|в отсутствие|для данной|в этой выборке|unless|only if|provided that)\b", Options);
    private static readonly Regex Refuted = new(
        @"\b(?:ошибочно (?:считать|полагать)|это заблуждение|гипотеза (?:была )?опровергнута|(?:была |оказалась )?опровергнута гипотеза)\b", Options);
    private static readonly Regex Reported = new(
        @"\b(?:по словам|по мнению|по утверждению|по данным|согласно|есть (?:даже )?(?:такая )?точка зрения|существует (?:мнение|версия)|утвержда(?:л[аио]?|ют|ет)|полагал[аио]?|считал[аио]?|говорил[аио]?|писал[аио]?|reported that|according to)\b", Options);
    private static readonly Regex Hypothesis = new(
        @"\b(?:согласно гипотезе|по (?:этой )?гипотезе|есть (?:гипотеза|предположение),? что|предположим|гипотетически|допустим,? что|we hypothesize|hypothesis that)\b", Options);
    private static readonly Regex Uncertain = new(
        @"\b(?:возможно|вероятно|вероятнее всего|неясно|неизвестно|может быть|вполне возможно|possibly|perhaps|uncertain)\b", Options);
    private static readonly Regex Definition = new(
        @"\b(?:называ(?:ют|ется|ются)|под .{1,75} понимают|термин .{1,75} обозначает|означает,? что|определяется как|is defined as)\b|\s[—–]\s+это\s", Options);
    private static readonly Regex IndependentDefinition = new(
        @"^(?:ведь|потому что|иными словами|другими словами)[,\s]+(?:[\p{L}-]+\s+){1,5}[—–]\s+\p{L}", Options);
    private static readonly Regex Conclusion = new(
        @"^(?:следовательно|таким образом|отсюда следует|из этого следует|поэтому|consequently|therefore)\b", Options);

    internal static string? SupportKind(NonfictionClaim claim, NonfictionSource source) =>
        claim.SupplementalKinds?.GetValueOrDefault(source.Id);

    internal static (NonfictionExtraction Extraction, NonfictionExtractionAudit Audit) Build(
        NonfictionSource[] sources, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ledger = new Dictionary<string, NonfictionCoverage>(sources.Length, StringComparer.Ordinal);
        var builders = new List<ClaimBuilder>();
        var leads = new List<(Unit Unit,string Kind)>();
        ClaimBuilder? current = null;
        Unit? previous = null;
        bool paragraphAnchored = false;
        var units = Units(sources, token).ToArray();
        var selected = TopicSentences(units, token);
        foreach (var unit in units)
        {
            token.ThrowIfCancellationRequested();
            bool sameSection = previous != null && previous.Last.Component == unit.First.Component &&
                previous.Last.Chapter == unit.First.Chapter;
            if (!sameSection || unit.First.Heading || unit.First.Context.Length > 0 || previous?.Last.Context.Length > 0)
            {
                FlushQuestions();
                current = null;
                previous = null;
            }
            bool sameParagraph = previous != null && previous.Last.Paragraph == unit.First.Paragraph;
            if (!sameParagraph) paragraphAnchored = false;
            if (unit.First.Heading)
            {
                if (GenericHeading.IsMatch(unit.Text) || !InformativeTitle.IsMatch(unit.Text) || IsQuestion(unit.Text))
                    Exclude(unit, "structure", "Название раздела сохранено в навигации по источнику.");
                else
                    leads.Add((unit,"transition")); // Some titles already state a scientific result.
            }
            else if (unit.First.Context.Length > 0)
            {
                Begin(unit);
            }
            else if (unit.Text.Length == 0 || BookStructure.IsSeparator(unit.Text))
            {
                FlushQuestions();
                Exclude(unit, "structure", "Пустой интервал или разделитель.");
                current = null;
            }
            else if (EmptyTurn.IsMatch(unit.Text))
            {
                Exclude(unit, "rhetoric", "Самостоятельная навигационная реплика без фактического содержания.");
            }
            else if (IsQuestion(unit.Text))
            {
                leads.Add((unit,"transition"));
            }
            else if (sameParagraph && current != null && current.LastPart == unit.Text && previous?.Text == unit.Text)
            {
                foreach (var row in unit.Rows)
                {
                    current.Evidence.Add(row);
                    ledger.Add(row.Id, new(row.Id, "repetition", [current.Id], "Дословное повторение непосредственно предшествующей формулировки."));
                }
            }
            else if (current != null && leads.Count == 0 && !IndependentDefinition.IsMatch(unit.Text) && SupplementalCue(unit.Text) is { } kind &&
                (sameParagraph || previous?.Last.Paragraph + 1 == unit.First.Paragraph))
            {
                Attach(current, unit, kind);
                paragraphAnchored = true;
            }
            else if (current != null && previous != null && leads.Count == 0 &&
                (Qualification.IsMatch(unit.Text) && (sameParagraph || previous.Last.Paragraph + 1 == unit.First.Paragraph) ||
                 Continuation.IsMatch(unit.Text) && (sameParagraph && paragraphAnchored || previous.Last.Paragraph + 1 == unit.First.Paragraph) ||
                 sameParagraph && paragraphAnchored && !selected.Contains(unit.First.Id) && Continues(previous.Text, unit.Text)))
            {
                if (current.LastKind == "context" && Qualification.IsMatch(unit.Text))
                {
                    // Keep a restriction visible with the statement it restricts. A preceding neutral
                    // detail can become necessary to understand the qualification's subject.
                    foreach (var row in previous.Rows.Where(r => current.Supplemental.GetValueOrDefault(r.Id) == "context"))
                    {
                        current.Supplemental.Remove(row.Id);
                        current.Core.Add(row);
                    }
                    current.LastKind = null;
                }
                Attach(current, unit, current.LastKind);
                paragraphAnchored = true;
            }
            else if (selected.Contains(unit.First.Id) ||
                leads.Count > 0 && IsQuestion(leads[^1].Unit.Text) && Continuation.IsMatch(unit.Text))
            {
                Begin(unit);
                paragraphAnchored = true;
            }
            else if (current == null || !paragraphAnchored || leads.Count > 0)
            {
                leads.Add((unit,SupplementalCue(unit.Text) ?? "context"));
            }
            else
            {
                Attach(current, unit, "context");
            }
            previous = unit;
        }
        FlushQuestions();

        var claims = new NonfictionClaim[builders.Count];
        var verdicts = new NonfictionVerdict[builders.Count];
        var positions = sources.Select((row, i) => (row.Id, i)).ToDictionary(x => x.Id, x => x.i);
        for (int i = 0; i < builders.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var builder = builders[i];
            builder.Core.Sort((a,b) => positions[a.Id].CompareTo(positions[b.Id]));
            string wording = CoreText(builder.Core);
            var claim = new NonfictionClaim(builder.Id, wording, ClaimKind(wording), Stance(wording),
                string.Join(" ", Sentences(builder.Core).Where(s => Conditions.IsMatch(s) || Qualification.IsMatch(s))),
                [], builder.Evidence.Select(s => s.Id).ToArray())
            {
                SupplementalKinds = builder.Supplemental.Count == 0 ? null : builder.Supplemental
            };
            // Reconstruct solely from the exported references, ledger and published roles.
            var evidence = claim.Evidence.Select(id => sources[positions[id]]).ToArray();
            var core = evidence.Where(s => ledger[s.Id].Role != "repetition" && SupportKind(claim,s) == null)
                .OrderBy(s => positions[s.Id]).ToArray();
            if (core.Length == 0 || CoreText(core) != claim.Text || evidence.Any(s => !ledger[s.Id].Claims.Contains(claim.Id)))
                throw new InvalidDataException("Не удалось восстановить формулировку по исходным адресам: " + claim.Id);
            claims[i] = claim;
            verdicts[i] = new(claim.Id, "supported", "Формулировка восстановлена по указанным интервалам оригинала.");
        }
        var coverage = sources.Select(s => ledger[s.Id]).ToArray();
        var checkedSources = coverage.Select(row => row.Claims.Length == 0
            ? new NonfictionVerdict(row.Source, "nonsemantic", row.Reason)
            : new NonfictionVerdict(row.Source, "covered", row.Role == "repetition" ? row.Reason :
                "Исходный интервал включён в формулировку или в отдельно размеченный материал к ней.")).ToArray();
        return (new(claims, coverage), new(verdicts, checkedSources, []));

        void Attach(ClaimBuilder owner, Unit part, string? kind)
        {
            foreach (var row in part.Rows)
            {
                owner.Evidence.Add(row);
                if (kind == null) owner.Core.Add(row);
                else owner.Supplemental.Add(row.Id, kind);
                ledger.Add(row.Id, new(row.Id, "claims", [owner.Id], ""));
            }
            owner.LastPart = part.Text;
            owner.LastKind = kind;
        }

        void Begin(Unit anchor)
        {
            current = new ClaimBuilder(anchor);
            builders.Add(current);
            // The public identity and first reference always point to the thesis itself.
            Attach(current, anchor, null);
            int antecedent = leads.Count;
            if (leads.Count > 0 && Continuation.IsMatch(anchor.Text))
            {
                // A stand-alone pronoun has no subject in compact reading mode. Keep the
                // original introducing sentence/question and any chain of dependent clauses.
                do { antecedent--; }
                while (antecedent > 0 && (Continuation.IsMatch(leads[antecedent].Unit.Text) ||
                    leads[antecedent].Unit.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length <= 2));
            }
            for (int i = 0; i < leads.Count; i++)
                Attach(current, leads[i].Unit, i >= antecedent ? null : leads[i].Kind);
            leads.Clear();
            current.LastPart = anchor.Text;
            current.LastKind = null;
        }

        void FlushQuestions()
        {
            if (leads.Count == 0) return;
            if (current != null)
            {
                // A trailing question belongs to the author's line of discussion and stays a question.
                foreach (var lead in leads) Attach(current, lead.Unit, lead.Kind);
                leads.Clear();
                return;
            }
            var first = leads[0].Unit;
            leads.RemoveAt(0);
            Begin(first);
        }

        void Exclude(Unit unit, string role, string reason)
        {
            foreach (var row in unit.Rows) ledger.Add(row.Id, new(row.Id, role, [], reason));
        }
    }

    private static IEnumerable<Unit> Units(NonfictionSource[] sources, CancellationToken token)
    {
        for (int start = 0; start < sources.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = start + 1;
            var first = sources[start];
            var position = TablePosition.Match(first.Context);
            while (end < sources.Length && sources[end].Component == first.Component && sources[end].Chapter == first.Chapter)
            {
                var next = sources[end];
                if (next.Sentence == first.Sentence && next.Paragraph == first.Paragraph) { end++; continue; }
                if (!position.Success || !SameTableRow(position, TablePosition.Match(next.Context))) break;
                position = TablePosition.Match(next.Context);
                end++;
            }
            var rows = sources[start..end];
            yield return new(rows, CoreText(rows));
            start = end;
        }
    }

    // Определяет, принадлежат ли соседние элементы одной табличной строке. Разделение показателя и его
    // значения исказило бы извлечённый тезис.
    private static bool SameTableRow(Match previous, Match next) =>
        next.Success && previous.Groups["row"].Value == next.Groups["row"].Value &&
        previous.Groups["description"].Value == next.Groups["description"].Value &&
        int.TryParse(previous.Groups["column"].Value, out int left) &&
        int.TryParse(next.Groups["column"].Value, out int right) && right >= left && right - left <= 1;

    private static IEnumerable<string> Sentences(IReadOnlyList<NonfictionSource> rows)
    {
        for (int i = 0; i < rows.Count;)
        {
            var first = rows[i++];
            var text = new System.Text.StringBuilder(first.Text);
            while (i < rows.Count && rows[i].Component == first.Component && rows[i].Sentence == first.Sentence &&
                rows[i].Paragraph == first.Paragraph && rows[i-1].End == rows[i].Start)
                text.Append(rows[i++].Text);
            yield return Space.Replace(text.ToString(), " ").Trim();
        }
    }

    private static string CoreText(IReadOnlyList<NonfictionSource> rows)
    {
        var first = rows[0];
        if (first.Context.Length > 0)
        {
            var position = TablePosition.Match(first.Context);
            if (position.Success)
                return "Таблица. Строка " + position.Groups["row"].Value + ". " + position.Groups["description"].Value;
            return first.Context + " " + string.Join(" ", Sentences(rows));
        }
        return string.Join(" ", Sentences(rows));
    }

    private static string? SupplementalCue(string text) =>
        Example.IsMatch(text) ? "example" : Explanation.IsMatch(text) ? "explanation" : null;

    private static bool IsQuestion(string text) => text.TrimEnd('»','”','"',')',']').EndsWith('?');

    private static bool Continues(string previous, string current) =>
        previous.EndsWith(':') || Abbreviation.IsMatch(previous) ||
        current.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2;

    private static string ClaimKind(string text) =>
        IsQuestion(text) || Hypothesis.IsMatch(text) ? "hypothesis" :
        Conclusion.IsMatch(text) ? "conclusion" : Definition.IsMatch(text) ? "definition" :
        Explanation.IsMatch(text) ? "explanation" : "observation";

    // Определяет позицию высказывания. Предположение, возражение и авторское утверждение имеют разные роли
    // при дальнейшем изложении.
    private static string Stance(string text) =>
        Refuted.IsMatch(text) ? "rejected" : Reported.IsMatch(text) || text.StartsWith('«') ? "reported" :
        IsQuestion(text) || Uncertain.IsMatch(text) ? "uncertain" : Hypothesis.IsMatch(text) ? "hypothetical" : "author";
}
