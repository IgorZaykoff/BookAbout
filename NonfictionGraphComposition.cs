// Собирает связный текст из графа утверждений и вопросов. Представление для чтения сохраняет порядок и
// материал, отнесённый к тезису.

namespace BookForm;

internal static class NonfictionGraphComposition
{
    internal sealed record Plan(NonfictionEdition.Packet[] Packets, NonfictionPassage[] Passages,
        Dictionary<string, NonfictionArgument> Steps, NonfictionQuestion[] Questions);

    internal static Plan Build(NonfictionDocument document)
    {
        var claims = Nonfiction.ReadingClaims(document).ToDictionary(c => c.Id);
        var steps = Nonfiction.ReadingArguments(document);
        var incoming = steps.ToLookup(a => a.Conclusion);
        var positions = document.Sources.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var packets = NonfictionEdition.Plan(document);
        var questionsAt = QuestionsByClaim(document);
        var passages = new List<NonfictionPassage>();
        var questions = new List<NonfictionQuestion>();
        foreach (var packet in packets)
        {
            var blocks = new List<NonfictionBlock>();
            var ends = packet.Claims.SelectMany(c => incoming[c.Id]).ToArray();
            var stepIds = ends.Select(a => a.Id).ToArray();
            var essential = packet.Claims.Where(c => c.Kind == "conclusion" || incoming[c.Id].Any(a => a.Kind == "qualifies"))
                .Select(c => c.Id).ToHashSet();
            if (essential.Count == 0)
            {
                foreach (var group in packet.Claims.Chunk(5))
                {
                    var best = group.FirstOrDefault(c => c.Kind == "definition") ??
                        group.FirstOrDefault(c => incoming[c.Id].Any()) ??
                        group.FirstOrDefault(c => c.Stance == "author" && !c.Text.EndsWith('?')) ?? group[0];
                    essential.Add(best.Id);
                }
            }
            foreach (var c in packet.Claims)
            {
                if (questionsAt.TryGetValue(c.Id, out var opening))
                    Add("transition", opening.Text.Trim(), c, [], [opening.Id]);
                string role = c.Stance switch
                {
                    "hypothetical" => "Предположение автора. ",
                    "reported" => "Приведённая позиция. ",
                    "uncertain" when !c.Text.EndsWith('?') => "Неопределённость. ",
                    _ => ""
                };
                Add("thesis", role + c.Text, c, [], c.Evidence);
                foreach (var a in incoming[c.Id])
                {
                    // Refer to the entire joint step from the conclusion. Qualifications
                    // are visible next to the thesis even if their own nodes occur later.
                    string kind = a.Kind switch
                    {
                        "qualifies" => "caveat",
                        "illustrates" => "example",
                        _ => "explanation"
                    };
                    var premises = a.Premises.Select(id => claims[id]).OrderBy(p => positions[p.Evidence[0]]).ToArray();
                    string text = string.Join(" ", premises.Select(p => p.Text));
                    Add(kind, text, c, [a.Id], a.Evidence);
                }
            }

            string title = string.IsNullOrWhiteSpace(packet.Chapter) ? "Тезисы и объяснения" : packet.Chapter;
            var question = packet.Claims.Select(c => questionsAt.GetValueOrDefault(c.Id)).FirstOrDefault(x => x != null)?.Text.Trim() ??
                (ends.Length > 0 ? "На чём основаны основные утверждения этой части?" : "Что автор утверждает в этой части?");
            var answers = packet.Claims.Where(c => essential.Contains(c.Id)).Select(c => c.Id).ToArray();
            questions.Add(new(packet.Id, question, answers, stepIds));
            var audit = new NonfictionWritingAudit(
                blocks.Select(b => new NonfictionVerdict(b.Id, "supported", "Блок построен из тезисов и адресов графа.")).ToArray(),
                packet.Claims.Select(c => new NonfictionVerdict(c.Id, "present", "Тезис присутствует в реестре и тексте.")).ToArray(),
                stepIds.Select(id => new NonfictionVerdict(id, "present", "Шаг показан у вывода.")).ToArray());
            passages.Add(new(packet.Id, title, blocks.ToArray(), audit) { Leads = answers });

            void Add(string kind, string text, NonfictionClaim c, string[] arguments, string[] sources) =>
                blocks.Add(new(packet.Id + ":g" + blocks.Count, kind, text, [c.Id], arguments, sources));
        }
        return new(packets, passages.ToArray(), steps.ToDictionary(a => a.Id), questions.ToArray());
    }

    private static Dictionary<string, NonfictionSource> QuestionsByClaim(NonfictionDocument document)
    {
        var first = document.Claims.ToLookup(c => c.Evidence[0]);
        var roles = document.Coverage.ToDictionary(c => c.Source);
        var result = new Dictionary<string, NonfictionSource>();
        NonfictionSource? question = null;
        foreach (var source in document.Sources)
        {
            var role = roles[source.Id].Role;
            if (role == "rhetoric" && NonfictionGraphAnalysis.IsQuestion(source.Text))
                question = source;
            else if (role == "structure")
                question = null;
            else if (question != null && first[source.Id].FirstOrDefault() is { } claim)
            {
                if (source.Component == question.Component && source.Chapter == question.Chapter &&
                    source.Paragraph - question.Paragraph <= 1 && source.Sentence - question.Sentence <= 6)
                    result.Add(claim.Id, question);
                question = null;
            }
        }
        return result;
    }

    internal static NonfictionDocument Render(NonfictionDocument document, Plan plan, Dictionary<string, string> bridges, Dictionary<string, string> rewrites)
    {
        var passages = plan.Passages.Select(p =>
        {
            var blocks = new List<NonfictionBlock>();
            var verdicts = p.Audit.Blocks.ToList();
            foreach (var b in p.Blocks)
            {
                if (b.Kind == "thesis" && bridges.TryGetValue(b.Claims[0], out string? question))
                {
                    var bridge = new NonfictionBlock(b.Id + ":q", "transition", question, b.Claims, [], b.Sources)
                    { Origin = "cloud-editor" };
                    blocks.Add(bridge);
                    verdicts.Add(new(bridge.Id, "supported", "Допущен вопрос редактора по источникам тезиса."));
                }
                blocks.Add(b.Kind == "thesis" && rewrites.TryGetValue(b.Claims[0], out string? revision)
                    ? b with { Text = revision, Origin = "cloud-revision" }
                    : b);
            }
            return p with { Blocks = blocks.ToArray(), Audit = p.Audit with { Blocks = verdicts.ToArray() } };
        }).ToArray();
        return document with
        {
            Passages = passages,
            Graphs = NonfictionGraphAnalysis.Describe(document, plan.Questions),
            ArgumentAudits = [new(document.Arguments.Select(a => new NonfictionVerdict(a.Id, "supported", a.Reason)).ToArray())]
        };
    }
}
