// Ищет пары кандидатов для проверки тождества и отношений. Отобранные пары задают объём дальнейшей
// смысловой работы.

namespace BookForm;

internal static class StoryReviewCandidates
{
    public static StoryPair Pair(KinshipGraph graph,string a,string b){a=KinshipAnalysis.CanonicalId(graph,a);b=KinshipAnalysis.CanonicalId(graph,b);return string.CompareOrdinal(a,b)<=0?new(a,b):new(b,a);}
    public static StoryPair[] Discover(KinshipGraph before,KinshipGraph graph)
    {
        var pairs=new List<StoryPair>();
        foreach(var person in graph.Characters.Where(c=>!before.Characters.Any(old=>old.Id==c.Id)))
            pairs.AddRange(StoryMemory.FindAll(graph,person.Aliases.Append(person.Name)).Where(c=>c.Id!=person.Id).Select(c=>new StoryPair(person.Id,c.Id)));
        string Evidence(IdentityDecision d)=>string.Join(";",d.Evidence.Select(c=>(c.Start,c.End)).Distinct().Order().Select(c=>$"{c.Start}:{c.End}"));
        var previous=before.IdentityDecisions.Select(d=>(Pair(graph,d.LeftId,d.RightId),d.Decision,Evidence(d))).ToHashSet();
        foreach(var d in graph.IdentityDecisions.Where(d=>d.Outcome is "uncertain" or "conflict"))
            if(!previous.Contains((Pair(graph,d.LeftId,d.RightId),d.Decision,Evidence(d))))pairs.Add(new(d.LeftId,d.RightId));
        return Select(graph,pairs);
    }
    public static StoryPair[] Select(KinshipGraph graph,IEnumerable<StoryPair> candidates)
    {
        StoryPair Key(string a,string b)=>Pair(graph,a,b);
        // Definitive, cited distinctions remain working knowledge; a newly conflicting
        // same-identity assertion must still be reviewed and preserved as a conflict.
        var different=graph.IdentityDecisions.Where(d=>d.Outcome=="different"&&d.Evidence.Length>0).Select(d=>Key(d.LeftId,d.RightId)).ToHashSet();
        var conflict=graph.IdentityDecisions.Where(d=>d.Outcome=="conflict").Select(d=>Key(d.LeftId,d.RightId)).ToHashSet();
        return candidates.Select(p=>Key(p.Left,p.Right)).Where(p=>p.Left!=p.Right&&(!different.Contains(p)||conflict.Contains(p))).Distinct().ToArray();
    }
}
