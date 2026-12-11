using System.Text.RegularExpressions;

namespace BookForm;

public static class Nonfiction
{
    public const string Mode="nonfiction",Version="nonfiction-local-v2",LegacyVersion="nonfiction-v1";
    public static string Policy { get; } = SignificanceSession.Hash(new { Version, NonfictionEditor.Prompt });
    public const string GraphVersion = "nonfiction-graph-v1";
    public static string GraphPolicy { get; } = SignificanceSession.Hash(new
    {
        GraphVersion, NonfictionGraphEditorial.AnalyzePrompt, NonfictionGraphEditorial.VerifyPrompt, NonfictionGraphEditorial.WritePrompt
    });
    public const string PartsVersion = "nonfiction-parts-v1";
    // Existing workspaces and verified documents use this on-disk format identifier.
    // Model request caches version each prompt separately.
    public const string PartsPolicy = "c4acb682379cf95590a40a009ccdbf025092215968209ba3461e399c91b12cab";
    internal static bool HasShortReading(NonfictionDocument d) => d.Policy == Policy || d.Policy == GraphPolicy || d.Policy == PartsPolicy;
    public static string LegacyPolicy { get; } = SignificanceSession.Hash(new{Version=LegacyVersion,NonfictionProtocol.Extract,NonfictionProtocol.ExtractRescue,NonfictionProtocol.ExtractSemanticRepair,NonfictionProtocol.ExtractAudit,NonfictionProtocol.Link,NonfictionProtocol.LinkRepair,NonfictionProtocol.LinkAudit,NonfictionProtocol.Write,NonfictionProtocol.WriteAudit});
    public static string Folder(string root,BookDocument book,string identity)=>Path.Combine(root,"books",ResultStore.BookId(book),"chunks",ResultStore.Hash((NonfictionGraphPipeline.IsGraph(identity)?PartsVersion:Version)+NonfictionSourceIndex.Fingerprint(book)),"retelling-nonfiction",ResultStore.Hash(identity+(NonfictionGraphPipeline.IsGraph(identity)?PartsPolicy:Policy)));
    public static string RequestFolder(string root,BookDocument book,string identity)=>Path.Combine(root,"books",ResultStore.BookId(book),"nonfiction-request-cache",ResultStore.Hash(identity+Version));
    public static string Stamp(NonfictionDocument d)=>SignificanceSession.Hash(d with{VerificationHash=""});
    internal static string RelationLabel(string kind)=>kind switch{"supports"=>"Основание","challenges"=>"Возражение","qualifies"=>"Оговорка","causes"=>"Причина","correlates"=>"Корреляция","requires_definition"=>"Определение","contrasts"=>"Сопоставление","illustrates"=>"Пример","consequence"=>"Следствие","equivalent"=>"Повтор",_=>kind};
    public static string SourceLabel(NonfictionSource s)=>(s.Component=="notes"?"Примечания, ":"")+$"абз. {s.Paragraph}, предл. {s.Sentence}";
    public static Dictionary<string,string> Canonical(NonfictionDocument d){
        var claims=d.Claims.ToDictionary(c=>c.Id);var map=d.Claims.ToDictionary(c=>c.Id,c=>c.Id);var order=d.Claims.Select((c,i)=>(c.Id,i)).ToDictionary(x=>x.Id,x=>x.i);
        string Root(string id){string root=id;while(map[root]!=root)root=map[root];while(map[id]!=id){string next=map[id];map[id]=root;id=next;}return root;}
        foreach(var a in d.Arguments.Where(a=>a.Kind=="equivalent"&&a.Premises.Length==1)){
            var left=claims[a.Premises[0]];var right=claims[a.Conclusion];
            if(left.Kind!=right.Kind||left.Stance!=right.Stance||left.Conditions!=right.Conditions)continue;
            string x=Root(left.Id),y=Root(right.Id);if(x==y)continue;if(order[x]<order[y])map[y]=x;else map[x]=y;
        }
        return map.Keys.ToArray().ToDictionary(id=>id,Root);
    }
    public static NonfictionClaim[] ReadingClaims(NonfictionDocument d){var canonical=Canonical(d);var claims=d.Claims.ToDictionary(c=>c.Id);return d.Claims.GroupBy(c=>canonical[c.Id]).Select(g=>claims[g.Key] with{Evidence=g.SelectMany(c=>c.Evidence).Distinct().ToArray()}).ToArray();}
    public static NonfictionArgument[] ReadingArguments(NonfictionDocument d){var canonical=Canonical(d);return d.Arguments.Where(a=>a.Kind!="equivalent").Select(a=>a with{Premises=a.Premises.Select(id=>canonical[id]).Distinct().ToArray(),Conclusion=canonical[a.Conclusion]}).Where(a=>!a.Premises.Contains(a.Conclusion)).ToArray();}
    public static RetellingParagraph Paragraph(NonfictionBlock b,NonfictionDocument d)=>new NonfictionRenderer(d).Paragraph(b);
    public static RetellingResult Project(NonfictionDocument d,int sourceLength){
        var missing=d.ExtractionAudits.SelectMany(a=>a.Claims.Concat(a.Sources).Where(v=>v.Verdict is not ("supported" or "covered" or "nonsemantic")).Select(v=>v.Reason)).Concat(d.ExtractionAudits.SelectMany(a=>a.Issues)).Concat(d.Passages.SelectMany(p=>p.Audit.Blocks.Concat(p.Audit.Claims).Concat(p.Audit.Arguments).Where(v=>v.Verdict is not ("supported" or "rhetorical" or "present")).Select(v=>v.Reason))).Concat(d.Limitations).ToArray();
        var renderer=new NonfictionRenderer(d);
        var parts=d.Passages.Select(p=>new RetellingPart(p.Id,p.Title,0,p.Blocks.Select(renderer.Paragraph).ToArray(),[],true){IntegrityVerified=NonfictionValidation.Passed(p.Audit)}).ToArray();
        int count=parts.Sum(p=>p.Paragraphs.Length);
        bool checkedParts = d.SemanticParts == null || d.SemanticParts.All(p => p.Status is "accepted" or "no-thesis");
        bool passed=checkedParts&&missing.Length==0&&parts.Length>0&&d.Claims.Length>0;
        return new(d.Policy==PartsPolicy?PartsVersion:d.Policy==GraphPolicy?GraphVersion:d.Policy==LegacyPolicy?LegacyVersion:Version,d.BookId,d.SourceHash,Mode,sourceLength,0,parts.Length,parts.Length,passed,parts,[],[],missing){
            Nonfiction=d,IntegrityPolicy=d.Policy,Integrity=new(checkedParts,passed,count,count,[],[],missing.Select(m=>new IntegrityFinding("error",[],m,[])).ToArray())};
    }
    internal static bool KnownPolicy(string version,string policy) => version==PartsVersion && policy==PartsPolicy || version==Version && policy==Policy || version==LegacyVersion && policy==LegacyPolicy;
    public static bool Ready(RetellingResult? r){
        try{
            if(NonfictionUnchecked.IsResult(r)) return false;
            if(r is not {Mode:Mode,Complete:true,Nonfiction:{} d}||!KnownPolicy(r.Version,d.Policy)||r.IntegrityPolicy!=d.Policy||d.VerificationHash!=Stamp(d)||d.BookId!=r.BookId||d.SourceHash!=r.Fingerprint||d.Limitations.Length>0||d.Claims.Length==0||d.Passages.Length==0||d.ExtractionAudits.Any(a=>!NonfictionValidation.Passed(a)))return false;
            if(d.Policy==PartsPolicy&&!NonfictionPartsProjection.Valid(d))return false;
            if(d.Sources.Select(s=>s.Id).Distinct().Count()!=d.Sources.Length||!d.Coverage.Select(c=>c.Source).SequenceEqual(d.Sources.Select(s=>s.Id)))return false;
            NonfictionValidation.Verdicts(d.ExtractionAudits.SelectMany(a=>a.Claims).ToArray(),d.Claims.Select(c=>c.Id),["supported"]);
            NonfictionValidation.Verdicts(d.ExtractionAudits.SelectMany(a=>a.Sources).ToArray(),d.Sources.Select(s=>s.Id),["covered","nonsemantic"]);
            if(d.ArgumentAudits.Any(a=>a.Issues.Length>0))return false;
            var verdicts=d.ArgumentAudits.SelectMany(a=>a.Arguments).ToDictionary(v=>v.Id);
            if(d.Arguments.Any(a=>!verdicts.TryGetValue(a.Id,out var v)||v.Verdict!="supported"))return false;
            var claims=ReadingClaims(d);var arguments=ReadingArguments(d);var assigned=new List<string>();var linked=new List<string>();
            var allClaims=claims.ToDictionary(c=>c.Id);var allEdges=arguments.ToDictionary(a=>a.Id);
            foreach(var p in d.Passages){var targets=p.Audit.Claims.Select(v=>allClaims[v.Id]).ToArray();var required=p.Audit.Arguments.Select(v=>allEdges[v.Id]).ToArray();
                NonfictionValidation.Draft(new(p.Blocks),targets,claims,required,d.Sources,allowStandaloneDetails:d.Policy==PartsPolicy);NonfictionValidation.WritingAudit(p.Audit,new(p.Blocks),targets,required);
                if(!NonfictionValidation.Passed(p.Audit))return false;assigned.AddRange(targets.Select(c=>c.Id));linked.AddRange(required.Select(a=>a.Id));}
            if(!assigned.Order().SequenceEqual(claims.Select(c=>c.Id).Order())||!linked.Order().SequenceEqual(arguments.Select(a=>a.Id).Order()))return false;
            var renderer=new NonfictionRenderer(d);var expected=d.Passages.SelectMany(p=>p.Blocks.Select(renderer.Paragraph)).ToArray();var actual=r.Parts.SelectMany(p=>p.Paragraphs).ToArray();
            return r.Completed==r.Total&&r.Total==d.Passages.Length&&expected.Length==actual.Length&&expected.Zip(actual).All(pair=>pair.First.Text==pair.Second.Text&&pair.First.Sources.SequenceEqual(pair.Second.Sources))&&r.Integrity is{Complete:true,Passed:true};
        }catch(Exception e)when(e is InvalidDataException or ArgumentException or InvalidOperationException or NullReferenceException or KeyNotFoundException){return false;}
    }
    internal static string[] Terms(NonfictionClaim c)=>c.Concepts.Concat(Regex.Matches(c.Text.ToLowerInvariant(),@"[\p{L}]{5,}").Select(m=>m.Value)).Select(s=>s.ToLowerInvariant()).Distinct().ToArray();
}

// Resolve the immutable graph once when rendering a book, rather than for each block.
public sealed class NonfictionRenderer
{
    readonly Dictionary<string,NonfictionClaim> claims;
    readonly Dictionary<string,NonfictionSource> sources;
    readonly Dictionary<string,int> numbers;
    readonly Dictionary<string,NonfictionArgument> edges;
    readonly bool compact;
    public NonfictionRenderer(NonfictionDocument document){
        compact=Nonfiction.HasShortReading(document);edges=Nonfiction.ReadingArguments(document).ToDictionary(a=>a.Id);
        var reading=Nonfiction.ReadingClaims(document);claims=reading.ToDictionary(c=>c.Id);
        numbers=reading.Select((c,i)=>(c.Id,Number:i+1)).ToDictionary(x=>x.Id,x=>x.Number);sources=document.Sources.ToDictionary(s=>s.Id);
    }
    public RetellingParagraph Paragraph(NonfictionBlock block){
        var ids=compact ? block.Sources.OrderBy(id=>sources[id].Component,StringComparer.Ordinal).ThenBy(id=>sources[id].Start).ToArray() : block.Sources.Concat(block.Claims.SelectMany(id=>claims[id].Evidence)).Distinct().ToArray();
        string label=block.Kind switch{"thesis"=>$"Тезис Т{numbers[block.Claims[0]]}. ","explanation"=>"Обоснование и пояснение. ","example"=>"Пример. ","context"=>"Контекст. ","caveat"=>"Ограничение. ",_=>"Переход. "};
        label = block.DetailRole switch
        {
            "evidence" => "Обоснование. ", "mechanism" => "Механизм. ", "condition" => "Условие. ",
            "caveat" => "Оговорка. ", "objection" => "Возражение. ", "answer" => "Ответ. ",
            "definition" => "Определение. ", "transition" => "Подводка. ", _ => label
        };
        if(block.Origin=="cloud-editor")label="Подводка · Luna. ";
        if(block.Origin=="cloud-revision")label=$"Тезис Т{numbers[block.Claims[0]]} · редактура Luna. ";
        if(block.Origin=="local-editor") label=block.Kind=="thesis"?$"Тезис Т{numbers[block.Claims[0]]} · в редакции модели. ":"Вопрос редактора. ";
        string refs=ids.Length==0?"":" ["+string.Join("; ",ids.Select(id=>Nonfiction.SourceLabel(sources[id])).Distinct())+"]";
        if (compact && ids.Length>0) refs=" ["+string.Join(", ",ids.Select(id=>sources[id]).GroupBy(s=>(s.Component,s.Paragraph)).Select(g=>(g.Key.Component=="notes"?"Примечания ":"")+"§"+g.Key.Paragraph+"."+string.Join("/",g.Select(s=>s.Sentence).Distinct())))+"]";
        string links = compact && block.Arguments.Length>0 ? " ("+string.Join("; ",block.Arguments.Select(id=>{
            var edge=edges[id];return (edge.Origin=="local-editor"?"по версии редактора, ":"")+Nonfiction.RelationLabel(edge.Kind).ToLowerInvariant()+" · "+string.Join(" + ",edge.Premises.Select(p=>"Т"+numbers[p]))+" → Т"+numbers[edge.Conclusion];}))+")" : "";
        // References, roles and editorial findings remain metadata, never reading text.
        return new(block.Text,ids){FormatKind=block.Kind,IntegrityChecked=true,VariantId=block.Id,Covered=block.Claims};
    }

    internal static string DoubtSuffix(NonfictionBlock block) =>
        string.IsNullOrWhiteSpace(block.Doubt) ? "" : $" (Сомнение ИИ — {block.Doubt})";
}
