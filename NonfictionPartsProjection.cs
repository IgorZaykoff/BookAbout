namespace BookForm;

internal static class NonfictionPartsProjection
{
    internal static NonfictionDocument Build(BookDocument book, string inputs, NonfictionSource[] sources,
        NonfictionParts.Input[] parts, Dictionary<string, NonfictionPartReading.Edition> editions,
        Dictionary<string, string> reviews, Dictionary<string, string> issues, string[] limitations)
    {
        var claims = new List<NonfictionClaim>();
        var arguments = new List<NonfictionArgument>();
        var questions = new List<NonfictionQuestion>();
        var passages = new List<NonfictionPassage>();
        var partIndex = new List<NonfictionPart>();
        var coverage = new Dictionary<string, NonfictionCoverage>();
        var claimAudits = new List<NonfictionVerdict>();
        var pending = new List<string>();
        foreach (var input in parts)
        {
            var part = input.Part;
            if (!editions.TryGetValue(part.Id, out var edition))
            {
                string reason = issues.GetValueOrDefault(part.Id) ?? (part.Status == "boundary-unresolved" ?
                    "Требуется сверка границ и завершённости мысли." : "Смысловой разбор и проверка ещё не завершены.");
                pending.Add($"{(part.Component == "notes" ? "Примечания, " : "")}абз. {part.FirstParagraph}–{part.LastParagraph}. {reason}");
                partIndex.Add(part with { Review = reason });
                foreach (var s in part.Sources) coverage.Add(s, new(s, "unresolved", [], reason));
                continue;
            }

            var d = edition.Reading;
            var ids = edition.ReferenceIds;
            var readerClaims = d.Theses.Select((t, i) =>
                new NonfictionClaim($"t:{part.Id}:{i + 1}", t.Text.Trim(), t.Kind, t.Stance, t.Conditions,
                    NonfictionGraphAnalysis.Keywords(t.Text), Evidence(t.Sources)) { Voice = t.Voice.Trim() }).ToArray();
            var details = d.Details.Select(t => new NonfictionPartDetail(t.Role, (t.Text ?? "").Trim(), t.Voice,
                Evidence(t.Sources), Targets(t.Thesis), t.Reason)).ToArray();
            var stepRows = d.Links.Select((link, i) => (Link: link, Number: i + 1))
                .DistinctBy(row => (From: string.Join(",", row.Link.From.Order()), row.Link.To, row.Link.Kind)).ToArray();
            var steps = stepRows.Select(row => row.Link)
                .Select((a, i) => new NonfictionArgument($"a:{part.Id}:{i + 1}",
                    a.From.Select(n => readerClaims[n - 1].Id).ToArray(), readerClaims[a.To - 1].Id,
                    a.Kind, a.Reason, a.Conditions, Evidence(a.Sources))).ToArray();
            partIndex.Add(edition.Part with { Details = details, Review = reviews[part.Id] });
            if (edition.Part.Status == "draft") pending.Add($"Абз. {part.FirstParagraph}–{part.LastParagraph}. {reviews[part.Id]}");
            claims.AddRange(readerClaims);
            arguments.AddRange(steps);
            claimAudits.AddRange(readerClaims.Select(c => new NonfictionVerdict(c.Id,
                edition.Part.Status == "draft" ? "uncertain" : "supported",
                edition.Audit != null ? "Формулировка и её ссылки сверены." : reviews[part.Id])));
            var bySource = readerClaims.SelectMany(c => c.Evidence.Select(s => (Source: s, c.Id))).ToLookup(x => x.Source);
            var detailSources = details.SelectMany(t => t.Sources.Select(s => (Source: s, Detail: t))).ToLookup(x => x.Source);
            foreach (string source in part.Sources)
            {
                var owners = bySource[source].Select(x => x.Id).ToArray();
                var roles = detailSources[source].Select(x => x.Detail).ToArray();
                coverage.Add(source, new(source, owners.Length > 0 ? "claims" : roles.Any(r => r.Role != "omit") ? "material" : "structure",
                    owners, owners.Length > 0 ? "Опора тезиса." : string.Join(" ", roles.Select(r => r.Reason).Distinct())));
            }

            var blocks = new List<NonfictionBlock>();
            var detailRows = details.Select((detail, i) => (Detail: detail, Number: i + 1)).ToArray();
            foreach (var row in detailRows.Where(row => row.Detail.Claims.Length == 0 && ReaderThesisLayout.BeforeThesis(row.Detail.Role))) AddDetail(row.Detail, row.Number);
            foreach (var (c, number) in readerClaims.Select((claim, i) => (claim, i + 1)))
            {
                var attached = detailRows.Where(row => row.Detail.Claims.Contains(c.Id)).ToArray();
                foreach (var row in attached.Where(row => ReaderThesisLayout.BeforeThesis(row.Detail.Role))) AddDetail(row.Detail, row.Number);
                bool direct=c.Stance=="author" || c.Stance is ("uncertain" or "hypothetical") && c.Voice is ("Автор" or "Не указан");
                string text = direct ? c.Text : $"{c.Voice} · {c.Text}";
                Add("thesis", text, [c.Id], [], c.Evidence, doubt: Doubt("thesis", number));
                int firstSupport = blocks.Count;
                foreach (var row in attached.Where(row => !ReaderThesisLayout.BeforeThesis(row.Detail.Role))) AddDetail(row.Detail, row.Number);
                foreach (var (step, index) in steps.Select((step, i) => (step, i)).Where(row => row.step.Conclusion == c.Id))
                {
                    string role = step.Kind == "qualifies" ? "caveat" : "evidence";
                    Add(role == "caveat" ? "caveat" : "explanation", step.Reason, [c.Id], [step.Id],
                        step.Evidence, role, Doubt("link", stepRows[index].Number));
                }
                var ordered = blocks.Skip(firstSupport).OrderBy(b => ReaderThesisLayout.Rank(b.DetailRole ?? b.Kind)).ToArray();
                for (int i = 0; i < ordered.Length; i++) blocks[firstSupport + i] = ordered[i];
            }

            foreach (var row in detailRows.Where(row => row.Detail.Claims.Length == 0 && !ReaderThesisLayout.BeforeThesis(row.Detail.Role))) AddDetail(row.Detail, row.Number);
            var leads = readerClaims.Select(c => c.Id).ToArray();
            string[] stepIds = steps.Select(s => s.Id).ToArray();
            if (blocks.Count > 0)
            {
                var audit = new NonfictionWritingAudit(
                    blocks.Select(b => new NonfictionVerdict(b.Id, edition.Part.Status == "draft" ? "uncertain" : "supported",
                        edition.Audit != null ? "Формулировка и её ссылки сверены." : reviews[part.Id])).ToArray(),
                    readerClaims.Select(c => new NonfictionVerdict(c.Id, "present", "Формулировка присутствует в части.")).ToArray(),
                    stepIds.Select(id => new NonfictionVerdict(id, "present", "Связь показана при её заключении.")).ToArray());
                passages.Add(new(part.Id, part.Section.Length == 0 ? d.Focus : part.Section + " · " + d.Focus,
                    blocks.ToArray(), audit) { Leads = leads });
                questions.Add(new(part.Id, d.Focus, leads, stepIds));
            }

            string[] Evidence(int[] numbers) => numbers.Select(n => ids[n - 1]).Distinct().ToArray();
            string[] Targets(int n) => n == 0 ? [] : [readerClaims[n - 1].Id];
            string? Doubt(string target, int number) => edition.Doubts?
                .FirstOrDefault(doubt => doubt.Target == target && doubt.Id == number)?.Note.Trim();

            void Add(string kind, string text, string[] c, string[] a, string[] s, string? role = null, string? doubt = null) =>
                blocks.Add(new(part.Id + ":b" + (blocks.Count + 1), kind, text, c, a, s) { DetailRole = role, Doubt = doubt });

            void AddDetail(NonfictionPartDetail t, int number)
            {
                if (t.Role == "omit") return;
                string kind = t.Role switch
                {
                    "example" => "example",
                    "caveat" or "condition" => "caveat",
                    "transition" => "transition",
                    "context" => "context",
                    _ => "explanation"
                };
                Add(kind, t.Text, t.Claims, [], t.Sources, t.Role, Doubt("detail", number));
            }
        }
        if (pending.Count == 0 && claims.Count == 0)
            pending.Add("В разобранном тексте не выделено самостоятельных тезисов.");
        var ledger = sources.Select(s => coverage[s.Id]).ToArray();
        var auditSources = ledger.Select(r => new NonfictionVerdict(r.Source,
            r.Role == "unresolved" ? "uncertain" : r.Role == "structure" ? "nonsemantic" : "covered",
            r.Reason)).ToArray();
        var doc = new NonfictionDocument(Nonfiction.PartsPolicy, ResultStore.BookId(book),
            NonfictionSourceIndex.Fingerprint(book), sources, claims.ToArray(), ledger, [new(claimAudits.ToArray(), auditSources, [])],
            arguments.ToArray(), [], [new(arguments.Select(a => new NonfictionVerdict(a.Id, "supported", a.Reason)).ToArray())],
            passages.ToArray(), limitations.Concat(pending).ToArray(), "")
            { InputsHash = inputs, SemanticParts = partIndex.ToArray() };
        return doc with { Graphs = NonfictionGraphAnalysis.Describe(doc, questions.ToArray()) };
    }

    internal static bool Valid(NonfictionDocument d)
    {
        if (d.SemanticParts is not { } parts || !NonfictionGraphAnalysis.Valid(d) ||
            !parts.SelectMany(p => p.Sources).SequenceEqual(d.Sources.Select(s => s.Id))) return false;
        var bySource = d.Sources.ToDictionary(s => s.Id);
        var byClaim = d.Claims.ToDictionary(t => t.Id);
        var passages = d.Passages.ToDictionary(p => p.Id);
        var owners = d.Sources.GroupBy(s => (s.Component, s.Paragraph)).ToDictionary(g => g.Key, g => g.Count());
        var seen = new HashSet<string>();
        foreach (var p in parts)
        {
            if (p.Sources.Length == 0 || !seen.Add(p.Id) || p.LogicalBlocks.Length == 0 ||
                string.IsNullOrWhiteSpace(p.Focus) || string.IsNullOrWhiteSpace(p.Review) ||
                p.Status is not ("accepted" or "no-thesis")) return false;
            var core = p.Sources.Select(id => bySource[id]).ToArray();
            if (core[0].Paragraph != p.FirstParagraph || core[^1].Paragraph != p.LastParagraph ||
                core.Any(s => s.Component != p.Component) ||
                core.GroupBy(s => s.Paragraph).Any(g => g.Count() != owners[(p.Component, g.Key)])) return false;
            var owned = p.Sources.ToHashSet();
            var visible = owned.Concat(p.Context).ToHashSet();
            if (visible.Any(id => !bySource.ContainsKey(id))) return false;
            var passage = passages.GetValueOrDefault(p.Id);
            var targets = (passage?.Audit.Claims ?? []).Select(v => byClaim[v.Id]).ToArray();
            var targetIds = targets.Select(t => t.Id).ToHashSet();
            if ((p.Status == "accepted") != (targets.Length > 0) ||
                targets.Any(t => string.IsNullOrWhiteSpace(t.Voice) || !t.Evidence.All(visible.Contains) ||
                    !t.Evidence.Any(owned.Contains)) ||
                p.Details == null || p.Details.Any(t => t.Sources.Length == 0 || !t.Sources.All(visible.Contains) ||
                    !t.Claims.All(targetIds.Contains) || string.IsNullOrWhiteSpace(t.Reason))) return false;
        }
        return passages.Keys.All(seen.Contains);
    }
}
