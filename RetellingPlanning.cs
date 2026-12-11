// Распределяет исходные карточки и целевой объём по задачам написания. Каждая задача получает
// материал, который позднее можно проверить по источнику.

namespace BookForm;

public static class RetellingPlanning
{
    public static RetellingPlan[] Build(RetellingCard[] cards,EventGraph graph,int sourceLength)
    {
        var selected=new HashSet<string>();var plans=new List<RetellingPlan>();
        var facts=cards.SelectMany((c,i)=>c.Facts.Select(f=>new{Fact=f,Order=i,Card=c})).ToArray();
        foreach(int percent in new[]{25,50,75})
        {
            foreach(var f in facts.Where(f=>f.Fact.Level<=percent))selected.Add(f.Fact.Id);
            int target=RetellingProtocol.Target(percent.ToString(),sourceLength);
            // Preserve prerequisites without importing every detail of their entire graph component.
            var supportCards=new HashSet<string>();
            void CloseDependencies(){bool changed;do{
                changed=false;
                var needed=RetellingContracts.NeededEvents(facts.Where(f=>selected.Contains(f.Fact.Id)).SelectMany(f=>f.Fact.Events),graph);
                    foreach(var edge in graph.Links.Where(e=>e.Type is "cause" or "motivation" && needed.Contains(e.To)))
                    {
                        // A cause can be revealed later in a mystery/flashback; keep its source position.
                        var before=facts.Where(f=>f.Fact.Events.Contains(edge.From)).OrderBy(f=>f.Fact.Level).ThenBy(f=>f.Order).FirstOrDefault();
                        if(before!=null)changed|=selected.Add(before.Fact.Id);
                        else{int position=graph.Events.FirstOrDefault(e=>e.Id==edge.From)?.NarrativePosition??0;var owner=cards.FirstOrDefault(c=>c.Work.Lines[^1].End>position);if(owner!=null)supportCards.Add(owner.Key);}
                        int reveal=edge.Evidence.Select(c=>c.End).DefaultIfEmpty(0).Min();
                        var bridge=cards.FirstOrDefault(c=>c.Work.Lines[0].Start<reveal&&c.Work.Lines[^1].End>=reveal);
                        if(bridge!=null)supportCards.Add(bridge.Key);
                    }
            }while(changed);}
            CloseDependencies();
            int Capacity()=>cards.Where(c=>c.Facts.Any(f=>selected.Contains(f.Id))).Sum(c=>c.Work.Lines[^1].End-c.Work.Lines[0].Start);
            foreach(var extra in facts.Where(f=>!selected.Contains(f.Fact.Id)).OrderBy(f=>f.Fact.Level).ThenBy(f=>f.Order)){
                if(Capacity()>=target)break;selected.Add(extra.Fact.Id);
            }
            CloseDependencies();
            var eligible=cards.Where(c=>supportCards.Contains(c.Key)||c.Facts.Any(f=>selected.Contains(f.Id))).ToArray();
            var capacities=eligible.Select(c=>c.Work.Lines[^1].End-c.Work.Lines[0].Start).ToArray();
            // Count grounded meanings, not note verbosity: essential causes, inner
            // changes and relationship developments deserve room to be narrated.
            var weights=eligible.Select((c,i)=>{
                var kept=c.Facts.Where(f=>selected.Contains(f.Id)).ToArray();
                double load=kept.Sum(f=>(f.Level==25?2.0:f.Level==50?1.4:1.0)*(f.Kind is "motive" or "thought" or "relationship"?1.2:1.0));
                return capacities[i]*(.4+.6*kept.Length/Math.Max(1.0,c.Facts.Length))*Math.Clamp(1+load/Math.Max(1,capacities[i]/500.0)*.12,1,1.6);
            }).ToArray();
            var allocations=Allocate(Math.Max(0,target-Math.Max(0,eligible.Length-1)*2),capacities,weights);
            plans.Add(new(percent.ToString(),target,eligible.Select((c,i)=>new RetellingTask(c.Key,c.Key,c.Work,c.Facts.Where(f=>selected.Contains(f.Id)).Select(f=>f.Id).ToArray(),Math.Max(1,allocations[i]))).ToArray()));
        }
        return plans.ToArray();
    }
    public static int[] Allocate(int target,int[] caps,double[] weights)
    {
        var result=new int[caps.Length];int remaining=Math.Min(target,caps.Sum());
        while(remaining>0){
            var active=Enumerable.Range(0,caps.Length).Where(i=>result[i]<caps[i]).ToArray();if(active.Length==0)break;
            double sum=active.Sum(i=>Math.Max(.001,weights[i]));int start=remaining;
            foreach(int i in active){int amount=Math.Min(caps[i]-result[i],Math.Min(remaining,Math.Max(1,(int)Math.Floor(start*Math.Max(.001,weights[i])/sum))));result[i]+=amount;remaining-=amount;if(remaining==0)break;}
        }
        return result;
    }
    public static KinshipCitation[] Evidence(RetellingResult result,IEnumerable<string> ids)
    {
        var references=result.References.ToDictionary(r=>r.Id);var citations=result.Citations.ToDictionary(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}");
        var found=new Dictionary<string,KinshipCitation>();var seen=new HashSet<string>();var pending=new Stack<string>(ids);
        while(pending.TryPop(out string? id)){
            if(!seen.Add(id))continue;
            if(citations.TryGetValue(id,out var citation))found[id]=citation;
            else if(references.TryGetValue(id,out var reference))foreach(string source in reference.Sources)pending.Push(source);
        }
        return found.Values.OrderBy(c=>c.Start).ToArray();
    }
}
