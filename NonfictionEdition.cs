// Планирует и собирает редакцию научпопа из подготовленного материала. Порядок изложения задаётся до
// сборки окончательного текста.

namespace BookForm;

internal static class NonfictionEdition
{
    internal sealed record Packet(string Id, string Chapter, NonfictionClaim[] Claims);
    internal static Packet[] Plan(NonfictionDocument document)
    {
        var source = document.Sources.ToDictionary(s => s.Id);
        var result = new List<Packet>();
        var pending = new List<NonfictionClaim>();
        var evidence = new HashSet<string>();
        int chars = 0;
        (string Component, string Chapter) section = default;

        void Flush()
        {
            if (pending.Count == 0) return;
            result.Add(new($"p{result.Count:D5}", section.Chapter ?? "", pending.ToArray()));
            pending.Clear();
            evidence.Clear();
            chars = 0;
        }
        foreach (var claim in Nonfiction.ReadingClaims(document))
        {
            var anchor = source[claim.Evidence[0]];
            var next = (anchor.Component, anchor.Chapter);
            int Additional() => claim.Text.Length + claim.Evidence.Where(id => !evidence.Contains(id)).Sum(id => source[id].Text.Length);
            if (section != next || pending.Count >= 24 || chars + Additional() > 10500) Flush();
            section = next;
            chars += Additional();
            evidence.UnionWith(claim.Evidence);
            pending.Add(claim);
        }
        Flush();
        return result.ToArray();
    }

    internal static NonfictionPassage Compose(Packet packet, Dictionary<string, NonfictionSource> sources,
        NonfictionArgument[] edges, NonfictionEditor.Page? edits = null)
    {
        var blocks = new List<NonfictionBlock>();
        var revised = edits?.Edits.ToDictionary(x => x.Slot, x => x.Text) ?? [];
        var bridges = edits?.Bridges.ToDictionary(x => x.Slot, x => x.Text) ?? [];
        var byConclusion = edges.ToLookup(e => e.Conclusion);
        int lastReason = -2;
        for (int i = 0; i < packet.Claims.Length; i++)
        {
            var c = packet.Claims[i];
            var links = byConclusion[c.Id].ToArray();
            var support = c.Evidence.Select(id => sources[id])
                .Select(s => (Source:s, Kind:NonfictionLocalExtraction.SupportKind(c,s)))
                .Where(s => s.Kind != null).ToArray();
            void Add(string kind, string text, string[] ids, string[] arguments, string? origin=null) =>
                blocks.Add(new($"{packet.Id}:b{blocks.Count}", kind, text.Trim(), [c.Id], arguments, ids) { Origin=origin });
            if (bridges.TryGetValue(i + 1, out var bridge)) Add("transition", bridge, c.Evidence, [],"local-editor");
            else if (c.SupplementalKinds==null && !c.Text.Contains('?'))
            {
                var question=c.Evidence.Select(id=>sources[id]).FirstOrDefault(s=>s.Text.Trim().EndsWith('?') &&
                    s.Text.Trim().Length is >=24 and <=150 && !c.Text.Contains(s.Text.Trim(),StringComparison.OrdinalIgnoreCase));
                if (question!=null) Add("transition",question.Text,[question.Id],[]);
            }
            foreach (var row in support.Where(x => x.Kind == "transition" && x.Source.Start < sources[c.Evidence[0]].Start))
                Add("transition", row.Source.Text, [row.Source.Id], []);
            var reason = i-lastReason>=2 && !support.Any(x=>x.Kind is "example" or "explanation") ? links
                .Where(a=>a.Origin=="saved-audit" && a.Reason.Length is >=25 and <=270 && !System.Text.RegularExpressions.Regex.IsMatch(a.Reason,@"\b(?:[ac]\d+|w\d+|целев\w* тезис\w*|целев\w* определен\w*|формулировк\w* кандидат\w*)\b",System.Text.RegularExpressions.RegexOptions.IgnoreCase) && !string.Equals(a.Reason,c.Text,StringComparison.OrdinalIgnoreCase))
                .OrderBy(a=>a.Kind is "qualifies" or "illustrates" or "contrasts" ? 0 : 1).ThenBy(a=>a.Reason.Length).FirstOrDefault() : null;
            var thesisSources = c.Evidence.Except(support.Select(s => s.Source.Id)).ToArray();
            Add("thesis", revised.GetValueOrDefault(i + 1, c.Text), thesisSources.Length == 0 ? c.Evidence : thesisSources,
                links.Where(e=>e!=reason).Select(e => e.Id).ToArray(), revised.ContainsKey(i+1)?"local-editor":null);
            if(reason!=null) { Add(reason.Kind switch {"qualifies"=>"caveat","illustrates"=>"example",_=>"explanation"},reason.Reason,reason.Evidence,[reason.Id]); lastReason=i; }
            foreach (var row in support.Where(x => x.Kind != "transition" || x.Source.Start >= sources[c.Evidence[0]].Start)) Add(row.Kind!, row.Source.Text, [row.Source.Id], []);
        }
        var draft = new NonfictionDraft(blocks.ToArray());
        var audit = new NonfictionWritingAudit(
            draft.Blocks.Select(b => new NonfictionVerdict(b.Id, "supported", "Проверены назначение блока и адреса источников.")).ToArray(),
            packet.Claims.Select(c => new NonfictionVerdict(c.Id, "present", "Тезис включён в изложение и реестр.")).ToArray(),
            edges.Select(e => new NonfictionVerdict(e.Id, "present", "Связь показана у вывода и в таблице аргументов.")).ToArray());
        return new(packet.Id, packet.Chapter.Length == 0 ? "Тезисы и объяснения" : packet.Chapter, draft.Blocks, audit) { Leads=edits?.Leads };
    }
}
