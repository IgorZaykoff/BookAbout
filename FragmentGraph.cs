using System.Text.RegularExpressions;
namespace BookForm;

// The historical extraction is immutable. This independently grounded overlay is
// the only graph allowed to authorize deletions in the new fragment path.
public static class FragmentGraph
{
    public static FragmentUnit[] Units(BookDocument book,LogicalBlockIndex logical){
        var result=new List<FragmentUnit>();var paragraphs=BookStructure.For(book).Paragraphs;
        var parallelHeadings=ParallelHeadings(book,paragraphs);
        foreach(var block in logical.Blocks){
            var ps=paragraphs.Where(p=>p.Start<block.End&&p.End>block.Start).ToArray();
            int start=-1,end=-1;bool heading=false;
            void Flush(){if(start<0)return;result.Add(new("u"+start.ToString("D8"),start,end,heading){Group=block.Id});start=-1;}
            foreach(var p in ps){
                bool isHeading=p.Heading||parallelHeadings.Contains(p.Start);
                if(start>=0&&(isHeading||heading||p.End-start>4500))Flush();
                if(start<0){start=p.Start;heading=isHeading;}end=p.End;
                if(heading)Flush();
            }
            Flush();
        }
        if(result.Select(u=>u.Id).Distinct().Count()!=result.Count||paragraphs.Any(p=>result.Count(u=>u.Start<=p.Start&&u.End>=p.End)!=1))throw new InvalidDataException("Проекция: исходные абзацы должны иметь ровно одного владельца.");
        return result.ToArray();
    }
    internal static HashSet<int> ParallelHeadings(BookDocument book,TextParagraph[] paragraphs){
        // Some FB2s encode a repeated parallel numbering scheme as plain <p>.
        // Require multiple numbered families with multiple lettered branches;
        // an isolated number or a formula in ordinary prose is not a heading.
        var labels=paragraphs.Select(p=>new{p.Start,Text=book.Text[p.Start..p.End].Trim()}).ToArray();
        string Numeric(string value)=>value.Replace('З','3').Replace('з','3').Replace('О','0').Replace('о','0').Replace('O','0').Replace('o','0').Replace('I','1').Replace('І','1').Replace('l','1');
        var lettered=labels.Select(x=>(x,match:Regex.Match(x.Text,@"^([\dЗзОоOoIІl]{1,3})([a-zа-я])$",RegexOptions.IgnoreCase))).Where(x=>x.match.Success).ToArray();
        var clearFamilies=lettered.Where(x=>Regex.IsMatch(x.match.Groups[1].Value,@"^\d+$")).GroupBy(x=>x.match.Groups[1].Value).Where(g=>g.Select(x=>x.match.Groups[2].Value.ToLowerInvariant()).Distinct().Count()>1).Select(g=>g.Key).ToHashSet();
        if(clearFamilies.Count<2)return [];
        // OCR lookalikes count only inside an established repeated scheme,
        // with an explicit numeric parent and multiple matching branches.
        lettered=lettered.Where(x=>Regex.IsMatch(x.match.Groups[1].Value,@"^\d+$")||labels.LastOrDefault(p=>p.Start<x.x.Start&&Regex.IsMatch(p.Text,@"^\d{1,3}$"))?.Text==Numeric(x.match.Groups[1].Value)).ToArray();
        var families=lettered.GroupBy(x=>Numeric(x.match.Groups[1].Value)).Where(g=>g.Select(x=>x.match.Groups[2].Value.ToLowerInvariant()).Distinct().Count()>1).Select(g=>g.Key).ToHashSet();
        foreach(var label in labels){var combined=Regex.Match(label.Text,@"^(\d{1,3})[a-zа-я]\s*=\s*(\d{1,3})[a-zа-я]$",RegexOptions.IgnoreCase);if(combined.Success){families.Add(combined.Groups[1].Value);families.Add(combined.Groups[2].Value);}}
        if(families.Count<2)return [];
        var accepted=lettered.Where(x=>Regex.IsMatch(x.match.Groups[1].Value,@"^\d+$")||families.Contains(Numeric(x.match.Groups[1].Value))).GroupBy(x=>Numeric(x.match.Groups[1].Value)+x.match.Groups[2].Value.ToLowerInvariant()).Select(g=>g.First().x.Start).ToHashSet();
        return labels.Where(x=>accepted.Contains(x.Start)||families.Contains(x.Text)||
            Regex.IsMatch(x.Text,@"^\d{1,3}[a-zа-я]\s*=\s*\d{1,3}[a-zа-я]$",RegexOptions.IgnoreCase)).Select(x=>x.Start).ToHashSet();
    }
    public static bool Quoted(string source,string quote)=>!string.IsNullOrWhiteSpace(quote)&&Regex.Replace(source,@"\s+"," ").Contains(Regex.Replace(quote.Trim(),@"\s+"," "),StringComparison.Ordinal);
    internal static void Evidence(FragmentEvidence[] evidence,IReadOnlyDictionary<string,string> source){
        if(evidence is not {Length:>0})throw new InvalidDataException("Граф фрагментов: отсутствует исходное свидетельство.");
        foreach(var e in evidence)if(!source.TryGetValue(e.Unit,out var s)||!Quoted(s,e.Quote))throw new InvalidDataException($"Граф фрагментов: цитата не найдена в источнике {e.Unit}: «{e.Quote[..Math.Min(180,e.Quote.Length)]}».");
    }
    internal static FragmentContract Validate(FragmentContract reply,FragmentUnit[] units,BookDocument book,string prefix,HashSet<string> oldIds){
        var ids=reply.Anchors.Select(a=>a.Id).ToHashSet();var sources=units.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]);
        if(ids.Count!=reply.Anchors.Length||ids.Any(string.IsNullOrWhiteSpace)||reply.Anchors.Any(a=>string.IsNullOrWhiteSpace(a.Text)||a.Weight is <1 or >10||a.Requires.Any(id=>!ids.Contains(id))||!new[]{"actual","reported","belief","dream","planned","uncertain"}.Contains(a.Status)))throw new InvalidDataException("Граф фрагментов: неверные опоры или ссылки.");
        foreach(var a in reply.Anchors)Evidence(a.Evidence,sources);
        foreach(var c in reply.Corrections){if(!oldIds.Contains(c.Id)||c.Verdict is not ("corrected" or "not_established"))throw new InvalidDataException("Неизвестное исправление исходного графа.");Evidence(c.Evidence,sources);}
        return reply with{Anchors=reply.Anchors.Select(a=>a with{Id=prefix+a.Id,Requires=a.Requires.Select(id=>prefix+id).ToArray()}).ToArray()};
    }
    public static async Task<(FragmentAnchor[] Anchors,FragmentDependency[] Links)> Build(BookDocument book,FragmentUnit[] units,SignificanceObject[] old,KinshipCitation[] citations,string folder,SignificanceSession session,CancellationToken token,IProgress<string>? progress,IProgress<ProcessingProgress>? measured){
        string root=Path.Combine(folder,"fragment-graph",FragmentProtocol.Policy);var quotes=citations.ToDictionary(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}");
        var batches=new List<FragmentUnit[]>();var current=new List<FragmentUnit>();int length=0;
        foreach(var u in units){if(current.Count>0&&length+u.End-u.Start>3200){batches.Add(current.ToArray());current.Clear();length=0;}current.Add(u);length+=u.End-u.Start;}if(current.Count>0)batches.Add(current.ToArray());
        int completed=0;
        var contracts=await ParallelWork.Map(batches,session.Parallelism,async batch=>{
            var contract=await Extract(batch,batch[0].Id);
            int done=Interlocked.Increment(ref completed);progress?.Report($"Проверка смысловых опор по оригиналу: {done}/{batches.Count}.");measured?.Report(new("Фрагменты: проверка графа по оригиналу",done,batches.Count,WorkflowPhase.Selection){Step="fragment-graph"});return contract;
        },token);
        async Task<FragmentContract> Extract(FragmentUnit[] batch,string key){
            token.ThrowIfCancellationRequested();int start=batch[0].Start,end=batch[^1].End;
            var claims=old.Where(o=>o.Kind is "event" or "cause" or "motivation"&&o.Sources.Any(id=>quotes[id].Start<end&&quotes[id].End>start)).Select(o=>new{o.Id,o.Kind,o.Text}).ToArray();
            var legacyInput=new{source=batch.Select(u=>new{u.Id,u.Start,u.End,u.Heading,text=book.Text[u.Start..u.End]}),oldClaims=claims};
            var evidenceIndex=new FragmentEvidenceIndex(batch.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]));
            var input=new{source=evidenceIndex.ForModel(paragraphs:false),oldClaims=claims};
            var deps=new{FragmentProtocol.Policy,Graph=FragmentProtocol.GraphIds,input};string path=Path.Combine(root,key+".json");
            if(Artifacts.TryRead<FragmentContract>(path,deps,_=>true,out var contract))return contract;
            // Keep already validated extraction: only the transport of evidence
            // changes, not the semantic contract or authoritative source.
            if(Artifacts.TryRead<FragmentContract>(path,new{FragmentProtocol.Policy,FragmentProtocol.Graph,input=legacyInput},_=>true,out var legacy)){
                var original=batch.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]);
                foreach(var a in legacy.Anchors)Evidence(a.Evidence,original);
                foreach(var c in legacy.Corrections)Evidence(c.Evidence,original);
                Artifacts.Write(path,legacy,deps);return legacy;
            }
            string splitPath=Path.Combine(root,key+".split.json");
            try{
                if(File.Exists(splitPath))return await Children(ResultStore.Read<FragmentUnit[][]>(splitPath));
                var raw=await FragmentRequests.Read(session,"fragment-graph-"+key,FragmentProtocol.GraphIds,input,r=>Validate(evidenceIndex.ResolveContract(r),batch,book,key+":",claims.Select(c=>c.Id).ToHashSet()));
                contract=Validate(evidenceIndex.ResolveContract(raw),batch,book,key+":",claims.Select(c=>c.Id).ToHashSet());Artifacts.Write(path,contract,deps);return contract;
            }catch(Exception e)when(SignificanceSession.Splittable(e)){
                FragmentUnit[][] children;
                if(batch.Length>1){int middle=batch.Length/2;children=[batch[..middle],batch[middle..]];}
                else{
                    var u=batch[0];if(u.End-u.Start<900)throw;
                    int middle=(u.Start+u.End)/2;int space=book.Text.IndexOf(' ',middle,u.End-middle);if(space>=0)middle=space+1;
                    if(middle>=u.End)throw;children=[[u with{End=middle}],[u with{Start=middle}]];
                }
                ResultStore.Write(splitPath,children);return await Children(children);
            }
            async Task<FragmentContract> Children(FragmentUnit[][] children){var result=new List<FragmentContract>();for(int n=0;n<children.Length;n++)result.Add(await Extract(children[n],key+"-"+n));var merged=new FragmentContract(result.SelectMany(c=>c.Anchors).ToArray(),result.SelectMany(c=>c.Corrections).ToArray());Artifacts.Write(path,merged,deps);return merged;}
        }
        var anchors=contracts.SelectMany(c=>c.Anchors).ToArray();var byId=anchors.ToDictionary(a=>a.Id);var allSources=units.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]);
        var aliases=anchors.Select((a,i)=>(a.Id,Alias:"n"+i)).ToDictionary(x=>x.Id,x=>x.Alias);var originals=aliases.ToDictionary(x=>x.Value,x=>x.Key);
        var evidenceIds=anchors.SelectMany(a=>a.Evidence).Distinct().Select((e,i)=>(e,id:"q"+i)).ToDictionary(x=>x.e,x=>x.id);var evidenceById=evidenceIds.ToDictionary(x=>x.Value,x=>x.Key);
        var linkLimit=new Lazy<Task<int>>(()=>session.InputLimit(FragmentProtocol.LinkIds));
        var groups=anchors.Chunk(28).ToArray();int linked=0;
        var linkGroups=await ParallelWork.Map(groups,session.Parallelism,async focus=>{
            var found=await ResolveLinks(focus,anchors,aliases[focus[0].Id]);int done=Interlocked.Increment(ref linked);
            progress?.Report($"Проверка межсценовых предпосылок: {done}/{groups.Length}.");return found;
        },token);
        var links=new FragmentLinks(linkGroups.SelectMany(g=>g).DistinctBy(l=>(l.From,l.Requires,l.Kind)).ToArray());ResultStore.Write(Path.Combine(root,"links.json"),links);
        async Task<FragmentDependency[]> ResolveLinks(FragmentAnchor[] focus,FragmentAnchor[] universe,string key){
            var legacyInput=new{index=universe.Select(a=>new{id=aliases[a.Id],a.Text,a.Status}),targets=focus.Select(a=>new{id=aliases[a.Id],a.Text,a.Status,requires=a.Requires.Select(id=>aliases[id]),a.Evidence}),
                instruction="Return links FROM targets only TO index only. Index summaries have been checked against the original independently; targets include their original quotations. Evidence must quote supplied target evidence. Links are preservation requirements, not assertions of new causal facts. Keep reasons concise. Do not repeat existing requires."};
            var input=new{index=universe.Select(a=>new{id=aliases[a.Id],a.Text,a.Status,evidence=a.Evidence.Select(e=>evidenceIds[e])}),targets=focus.Select(a=>new{id=aliases[a.Id],a.Text,a.Status,requires=a.Requires.Select(id=>aliases[id]),evidence=a.Evidence.Select(e=>new{id=evidenceIds[e],e.Unit,e.Quote})}),instruction="Links FROM targets TO index only. Index meanings independently checked against original. Cite q IDs from BOTH endpoints. No new direct causal assertions. Do not repeat existing requires."};
            var deps=new{FragmentProtocol.Policy,Prompt=FragmentProtocol.LinkIds,input};string path=Path.Combine(root,"link-batches",key+".json"),split=Path.Combine(root,"link-batches",key+".split.json");
            if(Artifacts.TryRead<FragmentLinks>(path,deps,_=>true,out var saved))return saved.Links;
            // Transport-only migration: previously accepted links already have
            // checked original quotes. Do not pay to re-emit their addresses.
            if(Artifacts.TryRead<FragmentLinks>(path,new{FragmentProtocol.Policy,FragmentProtocol.Link,input=legacyInput},_=>true,out var legacy)){
                foreach(var l in legacy.Links)Evidence(l.Evidence,allSources);Artifacts.Write(path,legacy,deps);return legacy.Links;
            }
            bool splitFocus=false;
            if(File.Exists(split))return await Children(ResultStore.Read<bool>(split));
            int count=await session.Count(FragmentProtocol.LinkIds,input);
            if(count>await linkLimit.Value)
            {
                if(universe.Length==1 && focus.Length==1)throw new StoryBudgetException(count,await linkLimit.Value);
                // Shorten the large index first. Splitting targets would send the same index twice.
                return await Children(universe.Length==1);
            }
            try{
                void Check(string raw){foreach(var l in RetellingProtocol.Parse<FragmentLinkProposals>(raw).Links){
                    // Splitting the large index must not make fully supplied
                    // target nodes illegal as prerequisites of other targets.
                    if(!focus.Any(a=>aliases[a.Id]==l.From)||!universe.Concat(focus).Any(a=>aliases[a.Id]==l.Requires)||l.From==l.Requires||l.Kind is not ("explanation" or "reference" or "setup" or "contrast")||string.IsNullOrWhiteSpace(l.Reason))throw new InvalidDataException("Граф: недопустимая связь "+l.From+" -> "+l.Requires+". from должен входить в targets; requires — в переданный index или targets; запрещена ссылка на себя; kind=explanation/reference/setup/contrast; reason непустой.");
                    if(l.Evidence.Any(e=>!evidenceById.ContainsKey(e))||!anchors.Single(a=>aliases[a.Id]==l.From).Evidence.Any(e=>l.Evidence.Contains(evidenceIds[e]))||!anchors.Single(a=>aliases[a.Id]==l.Requires).Evidence.Any(e=>l.Evidence.Contains(evidenceIds[e])))throw new InvalidDataException("Связь должна ссылаться на известные q ID свидетельств обоих указанных концов, а не на n ID опор.");
                }}
                string raw=await FragmentRequests.Read(session,"fragment-graph-links-"+key,FragmentProtocol.LinkIds,input,Check);
                var mapped=RetellingProtocol.Parse<FragmentLinkProposals>(raw).Links.Select(l=>new FragmentDependency(originals[l.From],originals[l.Requires],l.Kind,l.Reason,l.Evidence.Select(e=>evidenceById[e]).Distinct().ToArray())).ToArray();Artifacts.Write(path,new FragmentLinks(mapped),deps);return mapped;
            }catch(InvalidDataException)when(focus.Length>1){
                // A protocol repair may still mix target and index ownership.
                // Reduce only this failed target batch; never admit an invalid edge.
                splitFocus=true;
            }catch(Exception e)when(SignificanceSession.Splittable(e)){
                splitFocus=e is StoryBudgetException ? universe.Length==1 : focus.Length>1;
                if(focus.Length==1 && universe.Length==1)throw;
            }
            ResultStore.Write(split,splitFocus);
            return await Children(splitFocus);
            async Task<FragmentDependency[]> Children(bool divideTargets){
                var found=new List<FragmentDependency>();
                if(divideTargets){int n=focus.Length/2;found.AddRange(await ResolveLinks(focus[..n],universe,key+"a"));found.AddRange(await ResolveLinks(focus[n..],universe,key+"b"));}
                else{int n=universe.Length/2;found.AddRange(await ResolveLinks(focus,universe[..n],key+"a"));found.AddRange(await ResolveLinks(focus,universe[n..],key+"b"));}
                Artifacts.Write(path,new FragmentLinks(found.ToArray()),deps);return found.ToArray();
            }
        }
        anchors=anchors.Select(a=>a with{Requires=a.Requires.Concat(links.Links.Where(l=>l.From==a.Id).Select(l=>l.Requires)).Distinct().ToArray()}).ToArray();
        ResultStore.Write(Path.Combine(root,"verified-graph.json"),new FragmentVerifiedGraph(FragmentProtocol.Policy,anchors,links.Links,contracts.SelectMany(c=>c.Corrections).ToArray()));
        return(anchors,links.Links);
    }
    public static FragmentProjection Select(string mode,int sourceLength,FragmentUnit[] units,FragmentAnchor[] anchors,CancellationToken token,IEnumerable<string>? restored=null){
        int target=RetellingProtocol.Target(mode,sourceLength);var active=units.Select(u=>u.Id).ToHashSet();var decisions=new List<FragmentDecision>();
        var anchorById=anchors.ToDictionary(a=>a.Id);if(anchors.Any(a=>a.Requires.Any(id=>!anchorById.ContainsKey(id))))throw new InvalidDataException("Граф: неизвестная предпосылка.");
        var protectedIds=anchors.Where(a=>a.Core).Select(a=>a.Id).ToHashSet();var pending=new Queue<string>(protectedIds);
        while(pending.TryDequeue(out string? id))foreach(string need in anchorById[id].Requires)if(protectedIds.Add(need))pending.Enqueue(need);
        var protectedUnits=anchors.Where(a=>protectedIds.Contains(a.Id)).SelectMany(a=>a.Evidence).Select(e=>e.Unit).ToHashSet();
        protectedUnits.UnionWith(restored??[]);
        foreach(var u in units.Where(u=>u.Heading))protectedUnits.Add(u.Id);
        int Length(HashSet<string> set)=>units.Where(u=>set.Contains(u.Id)).Sum(u=>u.End-u.Start)+Math.Max(0,set.Count-1)*2;
        string[] Present(HashSet<string> set)=>anchors.Where(a=>a.Evidence.All(e=>set.Contains(e.Unit))).Select(a=>a.Id).ToArray();
        var candidates=units.GroupBy(u=>u.Group.Length==0?u.Id:u.Group).Select(g=>g.Select(u=>u.Id).ToArray()).ToList();
        // Leave room for syntactic compression. Selection cannot invent a bridge;
        // when a prerequisite is irreplaceable it retains the original support.
        int rawTarget=(int)Math.Min(sourceLength,target/.78);
        while(Length(active)>rawTarget){
            token.ThrowIfCancellationRequested();(string[] Removed,string[] Lost,HashSet<string> Next,double Loss)? best=null;
            foreach(var candidate in candidates.ToArray()){
                var removed=candidate.Where(active.Contains).ToHashSet();if(removed.Count==0){candidates.Remove(candidate);continue;}
                var next=active.Except(removed).ToHashSet();var present=Present(next).ToHashSet();
                bool changed;do{changed=false;foreach(var a in anchors.Where(a=>present.Contains(a.Id)&&a.Requires.Any(r=>!present.Contains(r)))){present.Remove(a.Id);foreach(var e in a.Evidence)if(next.Remove(e.Unit)){removed.Add(e.Unit);changed=true;}}
                    foreach(var group in units.Where(u=>removed.Contains(u.Id)&&u.Group.Length>0).Select(u=>u.Group).Distinct().ToArray())foreach(var u in units.Where(u=>u.Group==group&&next.Contains(u.Id))){next.Remove(u.Id);removed.Add(u.Id);changed=true;}
                    if(changed)present=Present(next).ToHashSet();}while(changed);
                var lost=anchors.Where(a=>a.Evidence.All(e=>active.Contains(e.Unit))&&!present.Contains(a.Id)).Select(a=>a.Id).ToArray();
                int before=Length(active),after=Length(next);
                if(removed.Overlaps(protectedUnits)||after<target||next.Count==0){decisions.Add(new(decisions.Count+1,removed.ToArray(),lost,protectedIds.Intersect(lost).ToArray(),before,after,"Удаление отклонено: обязательная опора/зависимость, заголовок или бюджет; сохранён оригинал."){Accepted=false});candidates.Remove(candidate);continue;}
                double loss=lost.Sum(id=>Math.Pow(anchorById[id].Weight,2)+(anchorById[id].Kind=="voice"?20:0))/Math.Max(1,before-after);
                if(best==null||loss<best.Value.Loss)best=(removed.ToArray(),lost,next,loss);
            }
            if(best==null)break;var choice=best.Value;
            decisions.Add(new(decisions.Count+1,choice.Removed,choice.Lost,protectedIds.ToArray(),Length(active),Length(choice.Next),"Транзакция: удалён необязательный подграф; все зависимости оставшихся опор покрыты исходными фрагментами. Новая причинность не создавалась."));active=choice.Next;
        }
        var kept=Present(active);var keptSet=kept.ToHashSet();
        // A retained heading must not become an empty section. Restore its
        // original body only when selection removed that whole section.
        for(int i=0;i<units.Length;i++)if(units[i].Heading){
            var body=units.Skip(i+1).TakeWhile(u=>!u.Heading).ToArray();
            if(body.Length>0&&!body.Any(u=>active.Contains(u.Id))){
                int before=Length(active);foreach(var u in body)active.Add(u.Id);
                decisions.Add(new(decisions.Count+1,[],[],[],before,Length(active),"Восстановлено тело раздела: сохранённый заголовок не должен вести в пустоту."){Accepted=false});
            }
        }
        bool restoredDependency;
        do{
            restoredDependency=false;var present=Present(active).ToHashSet();
            foreach(var a in anchors.Where(a=>present.Contains(a.Id)))foreach(string need in a.Requires.Where(id=>!present.Contains(id)))
                foreach(var e in anchorById[need].Evidence)if(active.Add(e.Unit))restoredDependency=true;
            foreach(var group in units.Where(u=>active.Contains(u.Id)&&u.Group.Length>0).Select(u=>u.Group).Distinct().ToArray())
                foreach(var u in units.Where(u=>u.Group==group))if(active.Add(u.Id))restoredDependency=true;
        }while(restoredDependency);
        kept=Present(active);keptSet=kept.ToHashSet();
        if(!protectedIds.IsSubsetOf(keptSet)||anchors.Where(a=>keptSet.Contains(a.Id)).Any(a=>a.Requires.Any(r=>!keptSet.Contains(r))))throw new InvalidDataException("Безопасный отбор потерял обязательную предпосылку.");
        // Incidental material in a kept unit is not another hard prose obligation.
        // The independent source audit still sees the entire original window.
        return new(FragmentProtocol.Policy,mode,target,units.Where(u=>active.Contains(u.Id)).Select(u=>u.Id).ToArray(),kept.Where(protectedIds.Contains).ToArray(),decisions.ToArray());
    }
}
