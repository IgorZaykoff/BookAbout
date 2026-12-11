namespace BookForm;

public static class NonfictionValidation
{
    static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok,string message){if(!ok)throw new InvalidDataException("Научпоп: "+message);}
    static bool Text(string? s)=>!string.IsNullOrWhiteSpace(s);
    static void Ids(IEnumerable<string> ids,string scope){var a=ids.ToArray();Need(a.All(Text)&&a.Distinct().Count()==a.Length,"пустые или повторные идентификаторы: "+scope);}
    static void Refs(string[]? refs,ISet<string> allowed,bool required,string scope){Need(refs!=null&&(!required||refs.Length>0)&&refs.Distinct().Count()==refs.Length&&refs.All(allowed.Contains),"недопустимые ссылки: "+scope);}
    public static void Extraction(NonfictionExtraction x,NonfictionSource[] targets,NonfictionSource[] source){
        Need(x.Claims!=null&&x.Coverage!=null,"неполное извлечение");Ids(x.Claims.Select(c=>c.Id),"тезисы");
        var available=source.Select(s=>s.Id).ToHashSet();var owned=targets.Select(s=>s.Id).ToHashSet();var claims=x.Claims.Select(c=>c.Id).ToHashSet();
        foreach(var c in x.Claims){Need(Text(c.Text)&&c.Kind is "definition" or "observation" or "explanation" or "hypothesis" or "conclusion" or "recommendation","вид или текст тезиса");
            Need(c.Stance is "author" or "reported" or "rejected" or "hypothetical" or "uncertain"&&c.Conditions!=null&&c.Concepts!=null,"позиция или условия тезиса");Refs(c.Evidence,available,true,c.Id);Need(c.Evidence.Any(owned.Contains),"тезис не принадлежит текущему фрагменту");}
        Need(x.Coverage.Select(c=>c.Source).SequenceEqual(targets.Select(s=>s.Id)),"каждый исходный адрес должен быть учтён ровно один раз");
        foreach(var row in x.Coverage){Need(row.Role is "claims" or "repetition" or "rhetoric" or "structure" or "unresolved","роль фрагмента");Refs(row.Claims,claims,row.Role is "claims" or "repetition",row.Source);
            Need(row.Role is "claims"||Text(row.Reason),"нет причины исключения/неопределённости");
            foreach(var id in row.Claims)Need(x.Claims.Single(c=>c.Id==id).Evidence.Contains(row.Source),"учёт покрытия не подтверждён указанным фрагментом");}
        Need(x.Claims.All(c=>x.Coverage.Any(r=>r.Claims.Contains(c.Id))),"тезис не связан с учётом оригинала");
    }
    internal static NonfictionExtraction KeepOwnedClaims(NonfictionExtraction extraction,NonfictionSource[] targets,NonfictionSource[] source){
        if(extraction.Claims==null||extraction.Coverage==null)return extraction;
        var owned=targets.Select(row=>row.Id).ToHashSet();
        var available=source.Select(row=>row.Id).ToHashSet();
        var referenced=extraction.Coverage.SelectMany(row=>row.Claims??[]).ToHashSet();
        var unique=extraction.Claims.GroupBy(claim=>claim.Id).Where(group=>group.Count()==1).Select(group=>group.Key).ToHashSet();
        var claims=extraction.Claims.Where(claim=>!CanDiscard(claim)).ToArray();
        return claims.Length==extraction.Claims.Length?extraction:extraction with{Claims=claims};

        bool CanDiscard(NonfictionClaim claim)=>unique.Contains(claim.Id)&&!referenced.Contains(claim.Id)&&
            claim.Evidence is {Length:>0}&&claim.Evidence.All(id=>available.Contains(id)&&!owned.Contains(id));
    }
    public static void Verdicts(NonfictionVerdict[]? rows,IEnumerable<string> expected,string[] admitted){
        Need(rows!=null,"нет результатов проверки");Ids(rows.Select(r=>r.Id),"проверка");
        Need(rows.Select(r=>r.Id).ToHashSet().SetEquals(expected),"проверка должна охватывать все и только назначенные элементы");
        Need(rows.All(r=>admitted.Contains(r.Verdict)&&Text(r.Reason)),"неверный вердикт или пустое основание");
    }
    public static void ExtractionAudit(NonfictionExtractionAudit a,NonfictionExtraction x,NonfictionSource[] targets){
        CheckExtractionAuditShape(a,x,targets);
        foreach(var row in a.Sources){
            string? conflict=CoverageConflict(row,x.Coverage.Single(c=>c.Source==row.Id));
            Need(conflict==null,conflict??"");
        }
    }
    static void CheckExtractionAuditShape(NonfictionExtractionAudit a,NonfictionExtraction x,NonfictionSource[] targets){
        Verdicts(a.Claims,x.Claims.Select(c=>c.Id),["supported","partial","unsupported","uncertain"]);
        Verdicts(a.Sources,targets.Select(s=>s.Id),["covered","nonsemantic","missing","uncertain"]);Need(a.Issues!=null,"нет замечаний извлечения");
    }
    static string? CoverageConflict(NonfictionVerdict verdict,NonfictionCoverage coverage)=>verdict.Verdict switch{
        "covered" when coverage.Claims.Length==0=>"покрытие без тезиса",
        "nonsemantic" when coverage.Role is not ("rhetoric" or "structure")=>"содержательный фрагмент объявлен пустым",
        _=>null
    };
    internal static NonfictionExtractionAudit ResolveCoverageConflicts(NonfictionExtractionAudit audit,NonfictionExtraction extraction,NonfictionSource[] targets){
        CheckExtractionAuditShape(audit,extraction,targets);
        var ledger=extraction.Coverage.ToDictionary(row=>row.Source);
        var issues=audit.Issues.ToList();
        var sources=audit.Sources.Select(row=>{
            var coverage=ledger[row.Id];
            string? conflict=CoverageConflict(row,coverage);
            if(conflict==null)return row;
            issues.Add($"{row.Id} — {conflict}. Сверьте с оригиналом роль источника и его связь с тезисами.");
            return row with{Verdict="uncertain",Reason=$"{conflict} (роль {coverage.Role}, вердикт {row.Verdict}). {row.Reason}"};
        }).ToArray();
        return audit with{Sources=sources,Issues=issues.ToArray()};
    }
    public static bool Passed(NonfictionExtractionAudit a)=>a.Claims.All(c=>c.Verdict=="supported")&&a.Sources.All(s=>s.Verdict is "covered" or "nonsemantic")&&a.Issues.Length==0;
    public static void Arguments(NonfictionArguments reply,NonfictionClaim[] targets,NonfictionClaim[] candidates,NonfictionSource[] source){
        Need(reply.Arguments!=null,"нет списка аргументов");Ids(reply.Arguments.Select(a=>a.Id),"аргументы");var ids=candidates.ToDictionary(c=>c.Id);var allowed=source.Select(s=>s.Id).ToHashSet();
        foreach(var a in reply.Arguments){Need(targets.Any(c=>c.Id==a.Conclusion)&&Text(a.Reason)&&a.Conditions!=null,"неверное заключение или основание");
            Refs(a.Premises,ids.Keys.ToHashSet(),true,a.Id);Need(!a.Premises.Contains(a.Conclusion),"аргумент ссылается на себя");
            Need(a.Kind is "supports" or "challenges" or "qualifies" or "causes" or "correlates" or "requires_definition" or "contrasts" or "equivalent" or "illustrates","вид отношения");
            Need(a.Kind!="equivalent"||a.Premises.Length==1,"эквивалентность требует двух тезисов");Refs(a.Evidence,allowed,true,a.Id);
            Need(a.Premises.Append(a.Conclusion).All(id=>ids[id].Evidence.Intersect(a.Evidence).Any()),"нужны источники каждого конца отношения");}
    }
    public static void Draft(NonfictionDraft d,NonfictionClaim[] targets,NonfictionClaim[] context,NonfictionArgument[] arguments,NonfictionSource[] source,bool allowStandaloneDetails=false){
        Need(d.Blocks!=null&&d.Blocks.Length>0,"пустое изложение");Ids(d.Blocks.Select(b=>b.Id),"блоки");var claims=targets.Concat(context).Select(c=>c.Id).ToHashSet();var refs=source.Select(s=>s.Id).ToHashSet();var edges=arguments.Select(a=>a.Id).ToHashSet();
        foreach(var b in d.Blocks){Need(Text(b.Text)&&b.Kind is "thesis" or "explanation" or "example" or "caveat" or "context" or "transition","тип или текст блока");Refs(b.Claims,claims,b.Kind!="transition"&&!allowStandaloneDetails,b.Id);Refs(b.Sources,refs,allowStandaloneDetails||b.Kind!="transition"||b.Claims.Length>0,b.Id);Refs(b.Arguments,edges,false,b.Id);
            Need(b.Arguments.Length==0||b.Sources.Length>0&&b.Claims.Length>0,"аргумент без опор");
            if(b.Kind=="thesis")Need(b.Claims.Length==1&&targets.Any(c=>c.Id==b.Claims[0]),"тезис должен выражать одно назначенное полное утверждение");}
        Need(d.Blocks.Where(b=>b.Kind=="thesis").SelectMany(b=>b.Claims).Order().SequenceEqual(targets.Select(c=>c.Id).Order()),"потерян или повторён назначенный тезис");
        Need(edges.SetEquals(d.Blocks.SelectMany(b=>b.Arguments)),"не все назначенные аргументы выражены");
    }
    public static void ArgumentAudit(NonfictionArgumentAudit audit,NonfictionArgument[] arguments){
        Verdicts(audit.Arguments,arguments.Select(a=>a.Id),["supported","unsupported","uncertain"]);
        Need(audit.Issues!=null&&audit.Issues.All(Text),"неверные замечания полноты связей");
    }
    public static void WritingAudit(NonfictionWritingAudit a,NonfictionDraft d,NonfictionClaim[] claims,NonfictionArgument[] arguments){
        Verdicts(a.Blocks,d.Blocks.Select(b=>b.Id),["supported","rhetorical","unsupported","uncertain"]);
        Verdicts(a.Claims,claims.Select(c=>c.Id),["present","missing","contradicted"]);Verdicts(a.Arguments,arguments.Select(e=>e.Id),["present","missing","contradicted"]);
        foreach(var v in a.Blocks.Where(v=>v.Verdict=="rhetorical")){var b=d.Blocks.Single(b=>b.Id==v.Id);Need(b.Kind=="transition"&&b.Claims.Length==0&&b.Sources.Length==0&&b.Arguments.Length==0,"фактический блок нельзя принять как риторику");}
    }
    public static bool Passed(NonfictionWritingAudit a)=>a.Blocks.All(v=>v.Verdict is "supported" or "rhetorical")&&a.Claims.All(v=>v.Verdict=="present")&&a.Arguments.All(v=>v.Verdict=="present");
}
