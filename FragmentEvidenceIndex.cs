// Подбирает контекст вокруг свидетельства и разрешает ссылки в координаты оригинала. Проверка
// соответствия работает с конкретным диапазоном книги.

using System.Text.RegularExpressions;
namespace BookForm;

// Source text remains authoritative. A model selects an address rather than
// having to reproduce punctuation, soft hyphens or spelling from an FB2.
internal sealed class FragmentEvidenceIndex
{
    internal sealed record Quote(string Id,string Unit,string Text){public int Paragraph{get;init;}}
    readonly Dictionary<string,Quote> byId;
    internal Quote[] Quotes{get;}
    FragmentEvidenceIndex(Quote[] quotes){Quotes=quotes;byId=quotes.ToDictionary(q=>q.Id);}
    internal FragmentEvidenceIndex Subset(IEnumerable<string> ids){var selected=ids.ToHashSet();return new(Quotes.Where(q=>selected.Contains(q.Id)).ToArray());}
    internal FragmentEvidenceIndex Context(IEnumerable<string> targetIds,int surroundingCharacters){
        var targets=targetIds.ToHashSet();if(targets.Count==0||targets.Any(id=>!byId.ContainsKey(id)))throw new InvalidDataException("Context requires existing source addresses.");
        int first=Array.FindIndex(Quotes,q=>targets.Contains(q.Id)),last=Array.FindLastIndex(Quotes,q=>targets.Contains(q.Id));
        bool SameParagraph(Quote a,Quote b)=>a.Unit==b.Unit&&a.Paragraph==b.Paragraph;
        // Never cut the requested span or its speech paragraph; addresses and
        // order remain those of the full original index.
        while(first>0&&SameParagraph(Quotes[first-1],Quotes[first]))first--;
        while(last+1<Quotes.Length&&SameParagraph(Quotes[last],Quotes[last+1]))last++;
        int used=0;while(first>0&&used<surroundingCharacters){used+=Quotes[--first].Text.Length;}
        used=0;while(last+1<Quotes.Length&&used<surroundingCharacters){used+=Quotes[++last].Text.Length;}
        return new(Quotes[first..(last+1)]);
    }
    internal FragmentEvidenceIndex ContextAround(IEnumerable<string> targetIds,int surroundingCharacters){
        // Distant evidence citations need their own context islands, not all
        // unrelated intervening prose. Keep every requested paragraph, stable
        // address and source order; only the surroundings may be reduced.
        var targets=targetIds.Distinct().ToArray();
        if(targets.Length==0)throw new InvalidDataException("Context requires existing source addresses.");
        return Subset(targets.SelectMany(id=>Context([id],surroundingCharacters).Quotes.Select(q=>q.Id)));
    }
    internal FragmentEvidenceIndex(IReadOnlyDictionary<string,string> sources,string prefix="q"){
        var rows=new List<Quote>();
        foreach(var (unit,text) in sources){
            int start=0,paragraph=0;
            foreach(Match boundary in Regex.Matches(text,@"(?<=[.!?…])\s+|\r?\n+")){
                Add(text[start..boundary.Index]);start=boundary.Index+boundary.Length;if(boundary.Value.Contains('\n'))paragraph++;
            }
            Add(text[start..]);
            void Add(string value){value=value.Trim();if(value.Length>0)rows.Add(new(prefix+rows.Count,unit,value){Paragraph=paragraph});}
        }
        Quotes=rows.ToArray();byId=Quotes.ToDictionary(q=>q.Id);
    }
    internal object[] ForModel(IReadOnlyDictionary<string,string>? scopes=null,bool paragraphs=true,ISet<string>? only=null)=>Quotes.Where(q=>only==null||only.Contains(q.Unit)).GroupBy(q=>q.Unit).Select(g=>(object)new{id=g.Key,scope=scopes?.GetValueOrDefault(g.Key,"current")??"current",quotes=g.Select(q=>paragraphs?(object)new{id=q.Id,text=q.Text,paragraph=q.Paragraph}:new{id=q.Id,text=q.Text}).ToArray()}).ToArray();
    internal FragmentAudit Resolve(string raw){
        var audit=RetellingProtocol.Parse<FragmentAudit>(raw);
        return audit with{Issues=audit.Issues.Select(f=>f with{Evidence=Resolve(f.Evidence)}).ToArray()};
    }
    internal FragmentAudit ResolveFidelity(string raw){
        var result=RetellingProtocol.Parse<FragmentFidelityResult>(raw);
        if(result.Issues==null)throw new InvalidDataException("Проверка точности должна вернуть массив issues (пустой, если замечаний нет).");
        return new([],result.Issues.Select(f=>f with{Evidence=Resolve(f.Evidence)}).ToArray());
    }
    internal FragmentAudit ResolveRoles(string raw,FragmentEvidenceIndex edited){
        var result=RetellingProtocol.Parse<FragmentRoleResult>(raw);
        if(result.Claims==null||!result.Claims.Select(c=>c.Edited).SequenceEqual(edited.Quotes.Select(q=>q.Id)))throw new InvalidDataException("Attribution claims must contain every edited t ID exactly once in source order.");
        var findings=new List<FragmentFinding>();
        foreach(var claim in result.Claims){
            if(claim.Verdict is not ("supported" or "changed" or "not_applicable")||string.IsNullOrWhiteSpace(claim.Reason)||claim.Evidence==null)throw new InvalidDataException("Invalid attribution verdict/reason/evidence.");
            var evidence=Resolve(claim.Evidence);
            if(claim.Verdict!="not_applicable"&&(evidence.Length==0||string.IsNullOrWhiteSpace(claim.SourceActor)||string.IsNullOrWhiteSpace(claim.EditedActor)))throw new InvalidDataException("A personal attribution requires original evidence and both actors.");
            if(claim.Verdict=="changed"){
                var quote=edited.byId[claim.Edited];findings.Add(new([quote.Unit],"fidelity",$"«{quote.Text}»: {claim.Reason} Оригинал: {claim.SourceActor}. Пересказ: {claim.EditedActor}.",evidence));
            }
        }
        return new([],findings.ToArray());
    }
    internal FragmentSourceRoles ResolveBindings(string raw){
        var roles=RetellingProtocol.Parse<FragmentSourceRoles>(raw);
        if(roles.Bindings==null)throw new InvalidDataException("Source roles must contain bindings.");
        return new(roles.Bindings.Select(b=>{
            var quote=Resolve([new(b.Unit,b.Quote)]).Single();var evidence=Resolve(b.Evidence);
            if(string.IsNullOrWhiteSpace(b.Actor)||evidence.Length==0||b.Certainty is not ("certain" or "ambiguous"))throw new InvalidDataException("Source role requires an actor, certainty and contextual evidence.");
            return b with{Quote=quote.Quote,Evidence=evidence};
        }).ToArray());
    }
    internal FragmentSourceRoles AddressBindings(IEnumerable<FragmentRoleBinding> bindings)=>new(bindings.Select(b=>b with{
        Quote=Quotes.First(q=>q.Unit==b.Unit&&q.Text==b.Quote).Id,
        Evidence=b.Evidence.Select(e=>new FragmentEvidence(e.Unit,Quotes.First(q=>q.Unit==e.Unit&&q.Text==e.Quote).Id)).ToArray()
    }).ToArray());
    internal FragmentContract ResolveContract(string raw){
        var contract=RetellingProtocol.Parse<FragmentContract>(raw);
        return contract with{Anchors=contract.Anchors.Select(a=>a with{Evidence=Resolve(a.Evidence)}).ToArray(),Corrections=contract.Corrections.Select(c=>c with{Evidence=Resolve(c.Evidence)}).ToArray()};
    }
    internal FragmentAudit ResolveCoverage(FragmentAudit audit)=>audit with{Coverage=audit.Coverage.Select(c=>{
        if(c.Status!="present")return c;
        if(!byId.TryGetValue(c.Quote,out var quote))throw new InvalidDataException("coverage.quote must be an existing t ID from editedEvidence, not retyped prose or a q source ID. Received: "+c.Quote+". Available IDs: "+string.Join(",",byId.Keys));
        return c with{Quote=quote.Text};
    }).ToArray()};
    internal FragmentFinding[] Address(IEnumerable<FragmentFinding> findings)=>findings.Select(f=>f with{Evidence=f.Evidence.Select(e=>{
        var quote=Quotes.FirstOrDefault(q=>q.Unit==e.Unit&&q.Text==e.Quote)??throw new InvalidDataException("Перепроверка получила свидетельство вне исходного индекса.");
        return new FragmentEvidence(quote.Unit,quote.Id);
    }).ToArray()}).ToArray();
    FragmentEvidence[] Resolve(FragmentEvidence[] evidence)=>evidence.Select(e=>{
            byId.TryGetValue(e.Quote,out var q);
            if(q==null){var exact=Quotes.Where(x=>x.Unit==e.Unit&&x.Text==e.Quote).ToArray();if(exact.Length==1)q=exact[0];}
            if(q==null||q.Unit!=e.Unit)throw new InvalidDataException("Свидетельство должно ссылаться на исходный q ID своего фрагмента, без перенумерации. Получено: "+e.Unit+" / "+e.Quote+". Доступные цитаты этого фрагмента: "+System.Text.Json.JsonSerializer.Serialize(Quotes.Where(x=>x.Unit==e.Unit).Select(x=>new{x.Id,x.Text}))+". "+(q!=null?"Указанный q ID принадлежит "+q.Unit+".":"Указанный q ID отсутствует."));
            return new FragmentEvidence(q.Unit,q.Text);
        }).Distinct().ToArray();
}
