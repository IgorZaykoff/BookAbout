// Подбирает ранее найденные события и участников для следующей части. Проекция сокращает контекст с
// сохранением идентификаторов, используемых при слиянии.

using System.Text.RegularExpressions;
namespace BookForm;

public static class EventMemory
{
    private static HashSet<string> Words(string value)=>Regex.Matches(value.ToLowerInvariant().Replace('ё','е'),@"\p{L}{4,}")
        .Select(m=>m.Value.Length>6?m.Value[..6]:m.Value).ToHashSet();
    private static string Short(string value,int limit)=>value.Length<=limit?value:value[..limit];
    public static object Card(BookEvent e)=>new {id=e.Id,title=Short(e.Title,120),summary=Short(e.Summary,300),status=e.Status,time=Short(e.Time,160),
        participants=e.Participants.Where(p=>p.PersonId.Length>0).DistinctBy(p=>(p.PersonId,p.Role)).Take(12).Select(p=>new{id=p.PersonId,role=p.Role})};
    public static BookEvent[] Ranked(EventGraph graph,string text,IEnumerable<string> people)
    {
        var words=Words(text);var ids=people.ToHashSet();
        return graph.Events.OrderByDescending(e=>Words(e.Title+" "+e.Summary).Count(words.Contains)+e.Participants.Select(p=>p.PersonId).Distinct().Count(ids.Contains)*3)
            .ThenByDescending(e=>EventEvidence.All(e).Select(c=>c.Start).DefaultIfEmpty().Max()).ToArray();
    }
    // This is a display projection, not a causal or chronological assertion. At most N-1
    // links per participant connect consecutive first mentions in narrative order.
    public static EventLink[] ParticipantLinks(EventGraph graph,IEnumerable<string> personIds)
    {
        var links=new List<EventLink>();
        foreach(string id in personIds.Distinct())
        {
            var sequence=graph.Events.Where(e=>e.Participants.Any(p=>p.PersonId==id)).OrderBy(e=>e.NarrativePosition).ThenBy(e=>e.Id).ToArray();
            for(int i=1;i<sequence.Length;i++)
            {
                var a=sequence[i-1];var b=sequence[i];
                var evidence=a.Participants.Concat(b.Participants).Where(p=>p.PersonId==id).SelectMany(p=>p.Evidence).DistinctBy(c=>(c.Start,c.End)).ToArray();
                links.Add(new("participant-"+id+"-"+a.Id+"-"+b.Id,a.Id,b.Id,"participant","explicit",id,evidence));
            }
        }
        return links.GroupBy(l=>(l.From,l.To)).Select(g=>g.First() with {Id="shared-"+g.Key.From+"-"+g.Key.To,
            Reason=string.Join(", ",g.Select(l=>l.Reason).Distinct()),Evidence=g.SelectMany(l=>l.Evidence).DistinctBy(c=>(c.Start,c.End)).ToArray()}).ToArray();
    }
    public static KinshipGraph Projection(EventGraph graph,KinshipGraph people,EventLink[] links)
    {
        var nodes=graph.Events.Select(e=>new KinshipCharacter(e.Id,e.Title,"unknown",EventEvidence.All(e)){Description=e.Summary}).ToArray();
        var edges=links.Select(l=>new KinshipRelation(l.Id,l.From,l.To,l.Type,
            l.Type=="participant"?"Участник: "+string.Join(", ",l.Reason.Split(", ").Select(id=>people.Characters.FirstOrDefault(p=>p.Id==id)?.Name??id)):EventProtocol.TypeLabel(l.Type),
            l.Certainty,l.Reason,"",l.Evidence,"event",l.Type=="participant")).ToArray();
        return new("event-view",graph.BookId,people.DictionaryHash,people.Provider,people.Model,graph.ChunkHash,graph.Completed,graph.Total,graph.Complete,nodes,edges,graph.Warnings);
    }
}
