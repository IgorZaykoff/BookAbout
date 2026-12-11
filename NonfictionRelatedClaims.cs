// Сопоставляет связанные утверждения при работе с научпопом. Связь используется для подбора материала
// вокруг текущего тезиса.

using System.Text.RegularExpressions;

namespace BookForm;

// Bounded postings keep retrieval inexpensive even when the subject of a book recurs on every page.
// A retrieved claim is a reading suggestion for the editor, never evidence that two facts are linked.
internal sealed class NonfictionRelatedClaims
{
    readonly NonfictionClaim[] claims;
    readonly Dictionary<string,List<int>> postings=new(StringComparer.Ordinal);
    readonly Dictionary<string,int> positions;
    readonly string[][] terms;
    readonly SourceNeighbours? semantic;
    static readonly Regex Words=new(@"[\p{L}]{5,}",RegexOptions.Compiled);
    static string[] Tokens(NonfictionClaim c)=>Words.Matches(c.Text.ToLowerInvariant()).Select(m=>m.Value[..Math.Min(m.Length,6)])
        .Concat(c.Concepts.Select(x=>x.ToLowerInvariant())).Distinct().ToArray();
    public NonfictionRelatedClaims(NonfictionClaim[] ordered,SourceNeighbours? semantic=null)
    {
        this.semantic=semantic;claims=ordered;terms=ordered.Select(Tokens).ToArray();
        positions=ordered.Select((c,i)=>(c.Id,i)).ToDictionary(p=>p.Id,p=>p.i);
        for(int i=0;i<claims.Length;i++) foreach(string term in terms[i])
        {
            if(!postings.TryGetValue(term,out var list))postings.Add(term,list=[]);
            list.Add(i);
        }
    }
    public NonfictionClaim[] For(NonfictionEdition.Packet packet)
    {
        var local=packet.Claims.Select(c=>positions[c.Id]).ToHashSet();
        int start=local.Min(),end=local.Max();
        var score=new Dictionary<int,(double Weight,int Terms)>();
        foreach(string term in local.SelectMany(i=>terms[i]).Distinct())
        {
            var list=postings[term];
            if(list.Count<2 || list.Count>Math.Clamp(claims.Length/12,4,64))continue;
            double weight=Math.Log(1d+claims.Length/list.Count);
            foreach(var i in list)
            {
                if(local.Contains(i)||claims[i].Text.Length>800||claims[i].Evidence.Length>6)continue;
                var old=score.GetValueOrDefault(i);
                score[i]=(old.Weight+weight,old.Terms+1);
            }
        }
        var ranked=score.Where(x=>x.Value.Terms>=2).OrderByDescending(x=>x.Value.Weight).ThenBy(x=>x.Key).ToArray();
        var nearby=ranked.Where(x=>x.Key>=start-12 && x.Key<=end+12).Take(1);
        var distant=ranked.Where(x=>x.Key<start-12 || x.Key>end+12).Take(2);
        var earlier=local.Order().Select(i=>semantic?.Earlier(i,13)).OfType<SourceNeighbours.Passage>()
            .Where(p=>p.Id<start-12 && claims[p.Id].Text.Length<=800 && claims[p.Id].Evidence.Length<=6).Take(1);
        return nearby.Select(x=>x.Key).Concat(earlier.Select(p=>p.Id)).Concat(distant.Select(x=>x.Key))
            .Distinct().Take(3).Select(i=>claims[i]).ToArray();
    }
}
