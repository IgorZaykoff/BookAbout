// Применяет изменения к накопленному графу событий. Участники, упоминания и ссылки сводятся к
// каноническим ID при объединении записей.

namespace BookForm;

public static class EventReducer
{
    public static string Canon(EventGraph graph, string id)
    {
        var seen = new HashSet<string>();
        while (seen.Add(id) && graph.Redirects.FirstOrDefault(r => r.From == id) is { } next) id = next.To;
        return id;
    }
    public static EventGraph Apply(EventGraph graph, EventDelta delta, StoryWork work, BookDocument book, IReadOnlyList<TextChunk> chunks, KinshipGraph people)
    {
        var sources = graph.Sources.ToDictionary(e => e.Id); var redirects = graph.Redirects.ToDictionary(r => r.From,r => r.To);
        var bindings = graph.Bindings.ToList(); var decisions = graph.Identities.ToList(); var warnings = graph.Warnings.ToHashSet();
        var local = new Dictionary<string,string>();
        string Canonical(string id) { var seen = new HashSet<string>(); while (seen.Add(id) && redirects.TryGetValue(id,out var to)) id=to; return id; }
        string Status(string id)=>sources.Values.Where(e=>Canonical(e.Id)==Canonical(id)).Select(e=>e.Status).FirstOrDefault(s=>s!="uncertain")??"uncertain";
        string? Resolve(string? id) {
            if (string.IsNullOrWhiteSpace(id)) return null;
            if (local.TryGetValue(id,out var mapped)) return Canonical(mapped);
            if (sources.ContainsKey(id)) return Canonical(id);
            var binding=bindings.FirstOrDefault(b=>b.Work==work.Key && b.LocalId==id); return binding==null ? null : Canonical(binding.EventId);
        }
        string? Person(string id) {
            var seen=new HashSet<string>(); while(seen.Add(id) && people.Redirects.FirstOrDefault(r=>r.SourceId==id) is {} redirect)id=redirect.CanonicalId;
            return people.Characters.Any(c=>c.Id==id) ? id : null;
        }
        void Warn(string message)=>warnings.Add($"Чанк {work.Chunk}: {message}");
        KinshipCitation[] Cites(int[]? ids,string kind)=>EventEvidence.Get(book,chunks,work,ids,kind);
        bool Current(KinshipCitation[] evidence)=>evidence.Any(c=>work.Lines.Any(l=>l.Start==c.Start && l.End==c.End));
        int next=sources.Keys.Select(id=>id.StartsWith('e')&&int.TryParse(id[1..],out int n)?n:0).DefaultIfEmpty().Max();
        foreach(var item in delta.Events ?? [])
        {
            if(item==null || string.IsNullOrWhiteSpace(item.Id))continue;
            var evidence=Cites(item.Evidence,"event");
            if(!Current(evidence) || string.IsNullOrWhiteSpace(item.Title)) { Warn("Событие без заголовка или основания в текущем тексте оставлено в исходном ответе.");continue; }
            string status=EventProtocol.Statuses.Contains(item.Status)?item.Status:"uncertain";
            string? id=Resolve(item.Id);
            if(id==null){id="e"+(++next).ToString("D5");sources[id]=new(id,item.Title,item.Summary??"",status,item.Time??"",[],[]);bindings.Add(new(work.Key,item.Id,id));}
            local[item.Id]=id; var old=sources[id];
            if(Status(id)!="uncertain" && status!="uncertain" && Status(id)!=status){Warn($"Несовместимые статусы события {id}: {Status(id)}/{status}; новое наблюдение сохранено отдельно в ответе.");continue;}
            var participants=old.Participants.ToList();
            foreach(var p in item.Participants ?? [])
            {
                if(p==null)continue; var cites=Cites(p.Evidence,"event-participant"); if(!Current(cites)){Warn($"Участник события {id} без текущего основания оставлен в исходном ответе.");continue;}
                string? person=Person(p.PersonId??"");
                if(person==null && !string.IsNullOrWhiteSpace(p.PersonId))Warn($"Неизвестный ID участника {p.PersonId}; обозначение сохранено без отождествления.");
                if(person==null && string.IsNullOrWhiteSpace(p.Designation))continue;
                participants.Add(new(person??"",p.Designation??"",p.Role??"other",cites));
            }
            string presentation=item.Presentation is "recollection" or "anticipation" or "report" ? item.Presentation : "current";
            sources[id]=old with { Status=old.Status=="uncertain"?status:old.Status, Time=string.IsNullOrWhiteSpace(old.Time)?item.Time??"":old.Time,
                Participants=MergeParticipants(participants), Mentions=MergeMentions(old.Mentions.Append(new(presentation,item.Time??"",evidence))) };
        }
        foreach(var d in delta.Identities ?? [])
        {
            if(d==null)continue;string? a=Resolve(d.Left),b=Resolve(d.Right);
            if(a==null||b==null){Warn("Отождествление событий с неизвестным ID оставлено в исходном ответе.");continue;}
            var evidence=Cites(d.Evidence,"event-identity"); string outcome=d.Decision=="different"?"different":"uncertain";
            if(a==b && d.Decision!="different")continue;
            if(evidence.Length==0)outcome="missing-evidence";
            else if(a==b)outcome="conflict";
            else if(d.Decision=="same")
            {
                bool conflict=Status(a)!="uncertain"&&Status(b)!="uncertain"&&Status(a)!=Status(b);
                conflict|=decisions.Any(x=>x.Decision=="different" && ((Canonical(x.Left)==a&&Canonical(x.Right)==b)||(Canonical(x.Left)==b&&Canonical(x.Right)==a)));
                if(conflict)outcome="conflict";
                else {string keep=string.CompareOrdinal(a,b)<0?a:b;redirects[keep==a?b:a]=keep;outcome="merged";}
            }
            var decision=new EventIdentity(d.Left==d.Right?a:d.Left,d.Left==d.Right?b:d.Right,d.Decision??"uncertain",d.Reason??"",evidence,outcome);
            // Store resolved source IDs for new local references; retain distinct supplied IDs for a later contradiction.
            if(a!=b)decision=decision with {Left=a,Right=b};
            if(!decisions.Any(x=>x.Left==decision.Left&&x.Right==decision.Right&&x.Decision==decision.Decision&&x.Reason==decision.Reason&&x.Evidence.Select(e=>e.Start).SequenceEqual(evidence.Select(e=>e.Start))))decisions.Add(decision);
            if(outcome=="conflict")Warn("Противоречие отождествления событий сохранено для просмотра.");
        }
        var links=graph.SourceLinks.ToList();
        foreach(var d in delta.Links ?? [])
        {
            if(d==null)continue;string? a=Resolve(d.From),b=Resolve(d.To);var evidence=Cites(d.Evidence,"event-link");
            if(a==null||b==null||a==b||!EventProtocol.Types.Contains(d.Type)||!Current(evidence)){Warn("Связь событий с неизвестным ID, типом или без текущего основания оставлена в исходном ответе.");continue;}
            string certainty=d.Certainty=="explicit"?"explicit":"ambiguous";
            links.Add(new("",a,b,d.Type,certainty,d.Reason??"",evidence));
        }
        var canonical=sources.Values.GroupBy(e=>Canonical(e.Id)).Select(g=>{
            var first=sources[g.Key];return first with {Status=g.Select(e=>e.Status).FirstOrDefault(s=>s!="uncertain")??"uncertain",
                Time=g.Select(e=>e.Time).FirstOrDefault(t=>!string.IsNullOrWhiteSpace(t))??"",
                Participants=MergeParticipants(g.SelectMany(e=>e.Participants)),Mentions=MergeMentions(g.SelectMany(e=>e.Mentions))};
        }).OrderBy(e=>e.NarrativePosition).ThenBy(e=>e.Id).ToArray();
        return graph with {Events=canonical,Sources=sources.Values.ToArray(),SourceLinks=MergeLinks(links),
            Links=MergeLinks(links.Select(l=>l with{From=Canonical(l.From),To=Canonical(l.To)}).Where(l=>l.From!=l.To)),
            Identities=decisions.ToArray(),Bindings=bindings.ToArray(),Redirects=redirects.Keys.Select(id=>new EventRedirect(id,Canonical(id))).ToArray(),Warnings=warnings.ToArray()};
    }
    private static EventParticipant[] MergeParticipants(IEnumerable<EventParticipant> items)=>items.GroupBy(p=>(p.PersonId,p.Designation,p.Role)).Select(g=>g.First() with {Evidence=g.SelectMany(p=>p.Evidence).DistinctBy(c=>(c.Start,c.End)).OrderBy(c=>c.Start).ToArray()}).ToArray();
    private static EventMention[] MergeMentions(IEnumerable<EventMention> items)=>items.GroupBy(m=>(m.Presentation,m.Time)).Select(g=>g.First() with {Evidence=g.SelectMany(m=>m.Evidence).DistinctBy(c=>(c.Start,c.End)).OrderBy(c=>c.Start).ToArray()}).ToArray();
    private static EventLink[] MergeLinks(IEnumerable<EventLink> items)=>items.GroupBy(l=>(l.From,l.To,l.Type,l.Certainty)).Select(g=>g.First() with {
        Id="el"+ResultStore.Hash(string.Join('|',g.Key.From,g.Key.To,g.Key.Type,g.Key.Certainty))[..12],
        Reason=string.Join("; ",g.Select(l=>l.Reason).Where(s=>s.Length>0).Distinct()),Evidence=g.SelectMany(l=>l.Evidence).DistinctBy(c=>(c.Start,c.End)).OrderBy(c=>c.Start).ToArray()}).ToArray();
}
