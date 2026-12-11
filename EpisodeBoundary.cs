// Группирует материал по границам эпизодов. Последующая обработка может пользоваться независимыми
// группами, сохраняя исходную последовательность.

namespace BookForm;

// An explicit pre-episode state. Extraction may overlap only when neither ready
// episode supplies text, actors or causal premises required by the other.
internal sealed record EpisodeBoundary(string Work,int Start,int End,int Chapter,string[] Actors,string[] Revealed,string[] Causes,string[] Times)
{
    internal static EpisodeBoundary Build(StoryWork work,BookDocument book,KinshipGraph people,EventGraph events)
    {
        int start=work.Lines[0].Start,end=work.Lines[^1].End;
        var actors=people.Characters.Where(p=>p.Mentions.Any(m=>m.Start<end&&m.End>start)).Select(p=>p.Id).Order().ToArray();
        var prior=events.Events.Where(e=>e.NarrativePosition<start&&e.Participants.Any(p=>actors.Contains(p.PersonId))).ToArray();
        var ids=prior.Select(e=>e.Id).ToHashSet();
        return new(work.Key,start,end,BookStructure.For(book).Boundaries.Count(b=>b.Position<=start),actors,
            ids.Order().ToArray(),events.Links.Where(l=>ids.Contains(l.To)&&l.Type is "cause" or "motivation").Select(l=>l.From).Distinct().Order().ToArray(),prior.Select(e=>e.Time).Where(t=>t.Length>0).Distinct().ToArray());
    }
    internal bool Independent(EpisodeBoundary other)=>Chapter!=other.Chapter&&Actors.Length>0&&other.Actors.Length>0&&
        !Actors.Intersect(other.Actors).Any()&&!Revealed.Intersect(other.Revealed).Any()&&!Causes.Intersect(other.Revealed.Concat(other.Causes)).Any()&&!other.Causes.Intersect(Revealed).Any();
    internal static bool Independent(StoryWork first,EpisodeBoundary a,StoryWork second,EpisodeBoundary b)=>a.Independent(b)&&
        !first.Context.Any(l=>l.Start<b.End&&l.End>b.Start)&&!second.Context.Any(l=>l.Start<a.End&&l.End>a.Start);
}
