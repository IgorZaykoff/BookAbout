// Выводит из плана обязательные для изложения события и связи. Следующие стадии по этим данным
// проверяют смысловую полноту каждой части.

namespace BookForm;

public sealed record NarrativeObligation(string Id,string Kind,string Text,string[] Dependencies,string[] Sources,int Position,string Card);
public sealed record VariantCoverage(string Requirement,string Status,string Quote);
public sealed record VariantVerdict(string Id,VariantCoverage[] Coverage,string[] Requires,string[] Problems);
public sealed record VariantAudit(VariantVerdict[] Variants);
public sealed record NarrativeCandidate(string Id,int Paragraph,string Text,string[] Sources);
public sealed record NarrativeChoice(NarrativeCandidate Candidate,string[] Covered,string[] Needs,string[] Problems,bool Checked);
public sealed record IntegrityFinding(string Severity,int[] Paragraphs,string Message,string[] Obligations);
public sealed record CoherenceReply(string Summary,IntegrityFinding[] Issues);
public sealed record CoherenceCheck(string Key,string Kind,int[] Paragraphs,string Summary,IntegrityFinding[] Issues,bool Complete);
public sealed record RetellingIntegrityReport(bool Complete,bool Passed,int ParagraphsChecked,int ParagraphsTotal,string[] Missing,CoherenceCheck[] Checks,IntegrityFinding[] Issues);

public static class RetellingContracts
{
    public static NarrativeObligation[] Build(RetellingCard[] cards,RetellingTask[] tasks,EventGraph graph)
    {
        var selected=tasks.SelectMany(t=>t.Facts).ToHashSet();
        var facts=cards.SelectMany(c=>c.Facts.Select(f=>new{Fact=f,Card=c})).Where(x=>selected.Contains(x.Fact.Id)).ToArray();
        var result=facts.Select(x=>new NarrativeObligation(x.Fact.Id,"fact",x.Fact.Text,[],
            x.Card.Work.Lines.Where(l=>x.Fact.Evidence.Contains(l.Sentence)).Select(RetellingProtocol.SourceId).ToArray(),
            x.Card.Work.Lines.Where(l=>x.Fact.Evidence.Contains(l.Sentence)).Select(l=>l.End).DefaultIfEmpty(x.Card.Work.Lines[^1].End).Max(),x.Card.Key)).ToList();
        var needed=NeededEvents(facts.SelectMany(f=>f.Fact.Events),graph);var representatives=new Dictionary<string,NarrativeObligation>();
        foreach(string id in needed){
            var fact=facts.Where(x=>x.Fact.Events.Contains(id)).OrderBy(x=>x.Card.Work.Lines[0].Start).FirstOrDefault();
            if(fact!=null){representatives[id]=result.Single(r=>r.Id==fact.Fact.Id);continue;}
            var e=graph.Events.FirstOrDefault(e=>e.Id==id);var evidence=e==null?[]:EventEvidence.All(e).Take(1).ToArray();
            int position=evidence.Select(c=>c.End).DefaultIfEmpty(0).Max();var owner=cards.FirstOrDefault(c=>c.Work.Lines[^1].End>=position)??cards[^1];
            string text=e==null?$"Отсутствует описание необходимого события {id}":$"Событие {id}; статус {e.Status}. Исходное упоминание: {string.Join(" ",evidence.Select(c=>c.Quote))}";
            var r=new NarrativeObligation("event:"+id,evidence.Length==0?"unresolved":"event",text,[],evidence.Select(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}").ToArray(),position,owner.Key);
            result.Add(r);representatives[id]=r;
        }
        foreach(var edge in graph.Links.Where(e=>e.Type is "cause" or "motivation"&&needed.Contains(e.To))){
            var from=representatives[edge.From];var to=representatives[edge.To];
            int position=Math.Max(from.Position,to.Position);
            position=Math.Max(position,edge.Evidence.Select(c=>c.End).DefaultIfEmpty(position).Min());
            var owner=cards.OrderBy(c=>c.Work.Lines[0].Start).FirstOrDefault(c=>c.Work.Lines[^1].End>=position)??cards[^1];
            string text=$"{from.Text} → {to.Text}. Тип: {edge.Type}; достоверность: {edge.Certainty}. Основание: {edge.Reason}";
            var sources=edge.Evidence.Select(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}").Distinct().ToArray();
            result.Add(new("link:"+edge.Id,edge.Type,text,[from.Id,to.Id],sources,position,owner.Key));
        }
        return result.DistinctBy(r=>r.Id).OrderBy(r=>r.Position).ThenBy(r=>r.Kind=="fact"?0:1).ToArray();
    }
    public static HashSet<string> NeededEvents(IEnumerable<string> initial,EventGraph graph){
        var needed=initial.ToHashSet();bool changed;do{changed=false;foreach(var e in graph.Links.Where(e=>e.Type is "cause" or "motivation"&&needed.Contains(e.To)).ToArray())changed|=needed.Add(e.From);}while(changed);return needed;
    }
    // Выбирает обязательства, относящиеся к конкретной задаче написания. Проверять покрытие всего графа
    // для одного абзаца было бы неверно.
    public static NarrativeObligation[] ForTask(NarrativeObligation[] all,RetellingTask task)=>task.Key=="about"?all:
        all.Where(r=>r.Card==task.Card&&r.Position>task.Work.Lines[0].Start&&r.Position<=task.Work.Lines[^1].End).ToArray();
}
