// Определяет последовательность чтения материала научпопа. Связывает утверждения и их пояснения, когда
// из рабочих материалов собирается издание.

using System.Text.RegularExpressions;

namespace BookForm;

// Reading selection is an additional view. The full ledger and every original address remain available.
internal static class NonfictionReadingRoute
{
    static readonly Regex Words = new(@"[\p{L}]{4,}",RegexOptions.Compiled);
    static readonly Regex Dependent = new(@"^(?:это|такой|поэтому|следовательно|однако|тем самым|так вот|ведь|именно поэтому|оно|они|его|её|их)\b",RegexOptions.IgnoreCase|RegexOptions.Compiled);
    internal static IEnumerable<NonfictionBlock> Blocks(NonfictionDocument document)
    {
        if (document.Policy == Nonfiction.PartsPolicy)
            return document.Passages.SelectMany(p => p.Blocks.Where(b => b.Kind == "thesis" && (p.Leads ?? []).Contains(b.Claims[0])));
        if (document.Policy == Nonfiction.GraphPolicy)
        {
            var leads = document.Passages.SelectMany(p => p.Leads ?? []).ToHashSet();
            return document.Passages.SelectMany(p => p.Blocks).Where(b => b.Claims.Any(leads.Contains));
        }
        var claims=Nonfiction.ReadingClaims(document).ToDictionary(c=>c.Id);
        var relations=Nonfiction.ReadingArguments(document);
        var incoming=relations.Where(e=>e.Origin!="local-editor").ToLookup(e=>e.Conclusion);
        var outgoing=relations.SelectMany(e=>e.Premises).ToLookup(id=>id);
        var keep=new HashSet<string>();
        var support=new HashSet<string>();
        foreach (var passage in document.Passages)
        {
            var theses=passage.Blocks.Where(b=>b.Kind=="thesis").ToArray();
            if (theses.Length==0) continue;
            var terms=theses.ToDictionary(b=>b.Id,b=>Words.Matches(b.Text.ToLowerInvariant()).Select(m=>m.Value[..Math.Min(m.Length,6)]).ToHashSet());
            var frequency=terms.Values.SelectMany(t=>t).ToLookup(t=>t);
            var chosen=(passage.Leads??[]).Where(claims.ContainsKey).ToHashSet();
            if(chosen.Count==0)
            {
                // Keep every region of the passage represented. Shared content words and incoming evidence
                // help find its subject; attribution, definitions and exceptions must compete with anecdotes.
                foreach(var span in theses.Chunk(5))
                {
                    double Rank(NonfictionBlock b)
                    {
                        var c=claims[b.Claims[0]];
                        double salience=terms[b.Id].Sum(t=>Math.Log(frequency[t].Count()))/Math.Sqrt(Math.Max(1,terms[b.Id].Count));
                        return salience + Math.Min(2,incoming[c.Id].Count()) + Math.Min(1,outgoing[c.Id].Count()) +
                            (c.Kind is "definition" or "conclusion" ? 2 : 0) + (c.Conditions.Length>0 ? .75 : 0) -
                            (Dependent.IsMatch(b.Text) ? 2 : 0) - (b.Text.Length<42 || b.Text.EndsWith('?') ? 2 : 0);
                    }
                    chosen.Add(span.MaxBy(Rank)!.Claims[0]);
                }
            }
            foreach(var id in chosen)
            {
                keep.Add(id);
                foreach(var a in incoming[id].Where(a=>a.Kind is "supports" or "qualifies" or "causes").Take(1))
                    foreach(var premise in a.Premises) keep.Add(premise);
                var material=passage.Blocks.Where(b=>b.Claims.Contains(id)&&b.Kind is "example" or "explanation" or "transition" or "caveat");
                foreach(var block in material.GroupBy(b=>b.Kind).Select(g=>g.First())) support.Add(block.Id);
            }
        }
        return document.Passages.SelectMany(p=>p.Blocks)
            .Where(b=>b.Kind=="thesis" ? keep.Contains(b.Claims[0]) : support.Contains(b.Id));
    }
}
