// Формирует каталог объектов для отбора и собирает план пересказа. Выбранным элементам назначаются
// подтверждения и доля целевого объёма.

namespace BookForm;

public static class SignificancePlanning
{
    static string Cite(KinshipCitation c)=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}";
    public static (SignificanceObject[] Objects,SelectionUnit[] Units,KinshipCitation[] Citations) Catalog(BookDocument book,IReadOnlyList<TextChunk> chunks,
        RetellingCard[] cards,KinshipGraph people,EventGraph graph,LogicalBlockIndex logical)
    {
        var index=TextIndex.For(book);var lines=index.Sentences.Select(s=>new StoryLine(s.Number,s.ParagraphNumber,s.Start,s.End,book.Text[s.Start..s.End])).ToArray();
        var allCitations=EventEvidence.Get(book,chunks,new("all",1,lines,[]),lines.Select(l=>l.Sentence).ToArray(),"selection");
        var citations=allCitations.Concat(graph.Events.SelectMany(EventEvidence.All)).Concat(graph.Links.SelectMany(l=>l.Evidence)).Concat(people.Relations.SelectMany(r=>r.Evidence))
            .Concat(people.Characters.SelectMany(p=>p.Mentions)).DistinctBy(Cite).OrderBy(c=>c.Start).ToArray();
        if(citations.Any(c=>c.Start<0||c.End>book.Text.Length||c.End<=c.Start||book.Text[c.Start..c.End]!=c.Quote))throw new InvalidDataException("Источник графа не соответствует тексту книги.");
        var objects=new List<SignificanceObject>();var persons=people.Characters.ToDictionary(p=>p.Id);
        var introductions=people.Characters.Where(p=>p.Mentions.Length>0).ToDictionary(p=>p.Id,p=>"intro:"+p.Id);
        foreach(var p in people.Characters.Where(p=>introductions.ContainsKey(p.Id)))objects.Add(new(introductions[p.Id],"introduction","Первое представленное в тексте обозначение персонажа: "+p.Name,[Cite(p.Mentions.MinBy(c=>c.Start)!)],[]));
        foreach(var e in graph.Events){var sources=EventEvidence.All(e).Select(Cite).ToArray();var deps=graph.Links.Where(l=>l.To==e.Id&&l.Type is "cause" or "motivation").Select(l=>"link:"+l.Id)
                .Concat(e.Participants.Where(p=>introductions.ContainsKey(p.PersonId)).Select(p=>introductions[p.PersonId])).Distinct().ToArray();
            objects.Add(new("event:"+e.Id,"event",$"{e.Title}. {e.Summary} Статус: {e.Status}; время: {e.Time}",sources,deps));}
        foreach(var l in graph.Links)objects.Add(new("link:"+l.Id,l.Type,$"{graph.Events.FirstOrDefault(e=>e.Id==l.From)?.Title} → {graph.Events.FirstOrDefault(e=>e.Id==l.To)?.Title}. {l.Type}; {l.Certainty}. {l.Reason}",l.Evidence.Select(Cite).ToArray(),["event:"+l.From,"event:"+l.To]));
        // Old saved graphs may contain colliding relation IDs. Normalize the projection
        // only; never rewrite the input graph or invalidate its completed event analysis.
        var relations=people.Relations.GroupBy(r=>r.Id).Any(g=>g.Count()>1)?KinshipAnalysis.MergeRelations(people.Relations):people.Relations;
        foreach(var r in relations)objects.Add(new("relation:"+r.Id,"relationship",$"{persons.GetValueOrDefault(r.SubjectId)?.Name} — {r.Term} — {persons.GetValueOrDefault(r.ObjectId)?.Name}. {r.Status}. {r.Explanation}. {r.NarrativeTime}",
            r.Evidence.Select(Cite).ToArray(),new[]{r.SubjectId,r.ObjectId}.Where(introductions.ContainsKey).Select(id=>introductions[id]).Distinct().ToArray()));
        foreach(var c in cards)foreach(var f in c.Facts)objects.Add(new(f.Id,f.Kind,f.Text,c.Work.Lines.Where(l=>f.Evidence.Contains(l.Sentence)).Select(RetellingProtocol.SourceId).ToArray(),f.Events.Select(id=>"event:"+id).Distinct().ToArray()));
        var quoteMap=citations.ToDictionary(Cite);var boundaries=BookStructure.For(book).Boundaries.Select(b=>b.Position).Distinct().Order().ToArray();
        var units=logical.Blocks.OrderBy(b=>b.Start).Select((b,i)=>new SelectionUnit("u"+(i+1),b.Start,b.End,boundaries.Length>1?boundaries.Count(p=>p<=b.Start):Math.Min(9,(int)((long)b.Start*10/Math.Max(1,book.Text.Length))),[])).ToArray();
        if(units.Length==0||units.Zip(units.Skip(1)).Any(p=>p.First.End>p.Second.Start)||index.Paragraphs.Any(p=>units.Count(u=>u.Start<=p.Start&&u.End>=p.End)!=1))
            throw new InvalidDataException("Логические блоки должны покрывать каждый исходный абзац ровно один раз.");
        for(int i=0;i<units.Length;i++){
            var u=units[i];var matches=objects.Where(o=>o.Sources.Any(id=>quoteMap.TryGetValue(id,out var c)&&c.Start<u.End&&c.End>u.Start)).Select(o=>o.Id).ToArray();
            if(matches.Length==0){string id="passage:"+u.Id;objects.Add(new(id,"passage","Смысловой фрагмент без графовых объектов: описание, размышление или переход. Оцените его роль по оригиналу.",allCitations.Where(c=>c.Start>=u.Start&&c.End<=u.End).Select(Cite).ToArray(),[]));matches=[id];}
            units[i]=u with{Objects=matches};
        }
        var ids=objects.Select(o=>o.Id).ToHashSet();
        if(ids.Count!=objects.Count)throw new InvalidDataException("Идентификаторы объектов графа не уникальны. Подготовка сохранена; оценка значимости не запускалась.");
        if(objects.Any(o=>o.Sources.Length==0||o.Sources.Any(id=>!quoteMap.ContainsKey(id))||o.Requires.Any(id=>!ids.Contains(id))))throw new InvalidDataException("У объекта нет источника или отсутствует обязательная предпосылка. Графы сохранены; исправьте неполноту перед отбором.");
        return(objects.ToArray(),units,citations);
    }
    public static string Assemble(BookDocument book,IEnumerable<SelectionUnit> units)=>string.Join("\n\n",units.OrderBy(u=>u.Start).Select(u=>book.Text[u.Start..u.End]));
    public static int Length(IEnumerable<SelectionUnit> units){var rows=units.ToArray();return rows.Sum(u=>u.End-u.Start)+Math.Max(0,rows.Length-1)*2;}

    public static SignificancePlan Select(string mode,int sourceLength,SignificanceObject[] objects,SelectionUnit[] units,SignificanceRating[] ratings,
        Action<SignificancePlan>? updated=null,CancellationToken token=default)
    {
        var scores=ratings.ToDictionary(r=>r.Id);var byId=objects.ToDictionary(o=>o.Id);
        if(scores.Count!=objects.Length||objects.Any(o=>!scores.ContainsKey(o.Id))||ratings.Any(r=>r.Weight<1||r.Weight>10||r.Requires.Any(id=>!byId.ContainsKey(id))))throw new InvalidDataException("Неполный набор оценок значимости.");
        var deps=objects.ToDictionary(o=>o.Id,o=>o.Requires.Concat(scores[o.Id].Requires).Distinct().ToArray());
        // Removing a cause also removes all of its dependents as one branch. Higher-weight
        // or protected dependents prohibit that deletion at the current importance level.
        var reverse=objects.ToDictionary(o=>o.Id,_=>new List<string>());foreach(var p in deps)foreach(string id in p.Value)reverse[id].Add(p.Key);
        HashSet<string> Dependents(string id){var found=new HashSet<string>();var queue=new Stack<string>();queue.Push(id);while(queue.TryPop(out var next)){token.ThrowIfCancellationRequested();if(found.Add(next))foreach(string n in reverse[next])queue.Push(n);}return found;}
        var removal=objects.ToDictionary(o=>o.Id,o=>Dependents(o.Id));
        var protectedIds=ratings.Where(r=>r.Essential||r.Weight>=9).Select(r=>r.Id).ToHashSet();var active=objects.Select(o=>o.Id).ToHashSet();var decisions=new List<SelectionDecision>();
        int target=RetellingProtocol.Target(mode,sourceLength);var keptUnits=units.ToArray();int actual=Length(keptUnits);
        var sectionSizes=units.GroupBy(u=>u.Section).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.End-u.Start));
        var sectionByObject=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var unit in units)foreach(string id in unit.Objects)sectionByObject.TryAdd(id,unit.Section);
        if(objects.Any(o=>!sectionByObject.ContainsKey(o.Id)))throw new InvalidDataException("Объект не связан с исходным блоком.");
        var removedBySection=new Dictionary<int,int>();
        for(int level=1;level<=10&&actual>target;level++){
            while(actual>target){
                token.ThrowIfCancellationRequested();
                string? candidate=null;double bestRatio=double.PositiveInfinity;
                foreach(string id in active){
                    token.ThrowIfCancellationRequested();
                    int count=0;bool eligible=true;
                    foreach(string dependent in removal[id])if(active.Contains(dependent)){
                        if(protectedIds.Contains(dependent)||scores[dependent].Weight>level){eligible=false;break;}count++;
                    }
                    if(!eligible||count>=active.Count)continue;
                    int section=sectionByObject[id];double ratio=(double)removedBySection.GetValueOrDefault(section)/Math.Max(1,sectionSizes[section]);
                    if(candidate==null||ratio<bestRatio||ratio==bestRatio&&StringComparer.Ordinal.Compare(id,candidate)<0){candidate=id;bestRatio=ratio;}
                }
                if(candidate==null)break;
                var bundle=removal[candidate].Where(active.Contains).ToHashSet();
                var remaining=active.Except(bundle).ToHashSet();var next=keptUnits.Where(u=>u.Objects.Any(remaining.Contains)).ToArray();int size=Length(next);
                // Do not overshoot the budget by throwing away an entire large scene.
                // If every deletion crosses the target, literary compression handles the excess.
                if(size<target){
                    // This candidate may still be useful in a shorter mode, but not this selection.
                    protectedIds.Add(candidate);continue;
                }
                foreach(var removed in keptUnits.Except(next))removedBySection[removed.Section]=removedBySection.GetValueOrDefault(removed.Section)+removed.End-removed.Start;
                int before=actual;active=remaining;keptUnits=next;actual=size;
                decisions.Add(new(decisions.Count+1,bundle.Order().ToArray(),level,
                    "Исключена ветвь меньшей значимости с её зависимыми сведениями. "+scores[candidate].Reason,before,actual));updated?.Invoke(Snapshot());
            }
        }
        return Snapshot();
        SignificancePlan Snapshot()=>new(mode,target,actual,active.Order().ToArray(),keptUnits.Select(u=>u.Id).ToArray(),decisions.ToArray(),
            actual>target?[$"Исходная выборка: {actual:N0} символов при цели {target:N0}. Дальнейшее удаление ограничено значимостью, зависимостями или целостностью блока; объём уточняется при редактуре."]:[]);
    }

    public static SelectionEdit[] EditingPlan(BookDocument book,SelectionUnit[] selected,SignificanceObject[] objects,KinshipCitation[] citations,int target,int limit=4500)
    {
        var quoteMap=citations.ToDictionary(Cite);var index=TextIndex.For(book);var slices=new List<SelectionSlice>();
        foreach(var u in selected){int start=u.Start;while(start<u.End){int end=Math.Min(u.End,start+limit);
            if(end<u.End){int boundary=index.Sentences.Where(s=>s.End>start&&s.End<=end).Select(s=>s.End).DefaultIfEmpty(0).Max();if(boundary>start)end=boundary;else {int space=book.Text.LastIndexOf(' ',end-1,end-start);if(space>start)end=space+1;}}
            if(end<u.End&&char.IsHighSurrogate(book.Text[end-1])&&char.IsLowSurrogate(book.Text[end]))end--;
            slices.Add(new("x"+start+"-"+end,start,end,[u.Id]));start=end;}}
        var batches=new List<SelectionSlice[]>();var batch=new List<SelectionSlice>();int length=0,section=-1;
        var sectionMap=selected.ToDictionary(u=>u.Id,u=>u.Section);
        foreach(var slice in slices){int current=sectionMap[slice.Units[0]];if(batch.Count>0&&(length+slice.End-slice.Start>limit||section!=current)){batches.Add(batch.ToArray());batch.Clear();length=0;}
            batch.Add(slice);length+=slice.End-slice.Start;section=current;}
        if(batch.Count>0)batches.Add(batch.ToArray());
        var positions=objects.ToDictionary(o=>o.Id,o=>o.Sources.Select(id=>quoteMap[id].End).Max());
        var assigned=objects.GroupBy(o=>Math.Max(0,batches.FindIndex(b=>b[^1].End>=positions[o.Id]))).ToDictionary(g=>g.Key,g=>g.Select(o=>o.Id).ToArray());
        var sizes=batches.Select(b=>b.Sum(s=>s.End-s.Start)).ToArray();var targets=RetellingPlanning.Allocate(Math.Max(0,target-2*Math.Max(0,batches.Count-1)),sizes,sizes.Select(n=>(double)n).ToArray());
        return batches.Select((b,i)=>new SelectionEdit("edit-"+b[0].Start+"-"+b[^1].End,b,assigned.GetValueOrDefault(i,[]),Math.Max(1,targets[i]))).ToArray();
    }
}
