// Эталонный вариант отбора для сравнительных проверок. На одном и том же графе его результат
// сопоставляется с оптимизированным отбором.

using BookForm;
// Frozen pre-optimization algorithm (2a97c03), used only for equivalence checks.
static class SelectionBaseline {
static int Length(IEnumerable<SelectionUnit> units)=>SignificancePlanning.Length(units);
    public static SignificancePlan Select(string mode,int sourceLength,SignificanceObject[] objects,SelectionUnit[] units,SignificanceRating[] ratings,
        Action<SignificancePlan>? updated=null,CancellationToken token=default)
    {
        var scores=ratings.ToDictionary(r=>r.Id);var byId=objects.ToDictionary(o=>o.Id);
        if(scores.Count!=objects.Length||objects.Any(o=>!scores.ContainsKey(o.Id))||ratings.Any(r=>r.Weight<1||r.Weight>10||r.Requires.Any(id=>!byId.ContainsKey(id))))throw new InvalidDataException("Неполный набор оценок значимости.");
        var deps=objects.ToDictionary(o=>o.Id,o=>o.Requires.Concat(scores[o.Id].Requires).Distinct().ToArray());
        // Removing a cause also removes all of its dependents as one branch. Higher-weight
        // or protected dependents prohibit that deletion at the current importance level.
        var reverse=objects.ToDictionary(o=>o.Id,_=>new List<string>());foreach(var p in deps)foreach(string id in p.Value)reverse[id].Add(p.Key);
        HashSet<string> Dependents(string id){var found=new HashSet<string>();var queue=new Stack<string>();queue.Push(id);while(queue.TryPop(out var next))if(found.Add(next))foreach(string n in reverse[next])queue.Push(n);return found;}
        var removal=objects.ToDictionary(o=>o.Id,o=>Dependents(o.Id));
        var protectedIds=ratings.Where(r=>r.Essential||r.Weight>=9).Select(r=>r.Id).ToHashSet();var active=objects.Select(o=>o.Id).ToHashSet();var decisions=new List<SelectionDecision>();
        int target=RetellingProtocol.Target(mode,sourceLength);var keptUnits=units.ToArray();int actual=Length(keptUnits);
        var sectionSizes=units.GroupBy(u=>u.Section).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.End-u.Start));
        for(int level=1;level<=10&&actual>target;level++){
            while(actual>target){
                token.ThrowIfCancellationRequested();
                var removedBySection=units.Except(keptUnits).GroupBy(u=>u.Section).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.End-u.Start));
                var candidate=active.Select(id=>new{Id=id,Bundle=removal[id].Where(active.Contains).ToHashSet()})
                    .Where(x=>x.Bundle.Count<active.Count&&!x.Bundle.Any(protectedIds.Contains)&&x.Bundle.All(id=>scores[id].Weight<=level))
                    .Select(x=>new{x.Id,x.Bundle,Section=units.First(u=>u.Objects.Contains(x.Id)).Section})
                    .OrderBy(x=>(double)removedBySection.GetValueOrDefault(x.Section)/Math.Max(1,sectionSizes[x.Section]))
                    .ThenBy(x=>x.Id,StringComparer.Ordinal).FirstOrDefault();
                if(candidate==null)break;
                var remaining=active.Except(candidate.Bundle).ToHashSet();var next=units.Where(u=>u.Objects.Any(remaining.Contains)).ToArray();int size=Length(next);
                // Do not overshoot the budget by throwing away an entire large scene.
                // If every deletion crosses the target, literary compression handles the excess.
                if(size<target){
                    // This candidate may still be useful in a shorter mode, but not this selection.
                    protectedIds.Add(candidate.Id);continue;
                }
                int before=actual;active=remaining;keptUnits=next;actual=size;
                decisions.Add(new(decisions.Count+1,candidate.Bundle.Order().ToArray(),level,
                    "Исключена ветвь меньшей значимости с её зависимыми сведениями. "+scores[candidate.Id].Reason,before,actual));updated?.Invoke(Snapshot());
            }
        }
        return Snapshot();
        SignificancePlan Snapshot()=>new(mode,target,actual,active.Order().ToArray(),keptUnits.Select(u=>u.Id).ToArray(),decisions.ToArray(),
            actual>target?[$"Исходная выборка: {actual:N0} символов при цели {target:N0}. Дальнейшее удаление ограничено значимостью, зависимостями или целостностью блока; объём уточняется при редактуре."]:[]);
    }

}
