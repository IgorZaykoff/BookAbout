// Сопоставляет варианты абзаца с их смысловым покрытием и замечаниями. Выбор текста учитывает полноту,
// а затем применимость к целевому объёму.

using System.Text.Json;
using System.Text.RegularExpressions;
namespace BookForm;

public static class RetellingVariantGate
{
    public static NarrativeCandidate[][] Read(string raw,bool ignoreEmptyParagraphs=false){
        using var doc=JsonDocument.Parse(raw);var rows=doc.RootElement.GetProperty("paragraphs").EnumerateArray().ToArray();
        var result=rows.Select((row,i)=>new[]{"text","compact","expanded"}.Where(k=>row.TryGetProperty(k,out var p)&&p.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(p.GetString()))
            .Select(k=>new NarrativeCandidate($"p{i+1}-{k}",i+1,row.GetProperty(k).GetString()!.Trim().ReplaceLineEndings("\n"),row.TryGetProperty("sources",out var a)?a.EnumerateArray().Select(x=>x.GetString()!).Distinct().ToArray():[])).DistinctBy(x=>x.Text).ToArray()).ToArray();
        result=result.Select(group=>group.Select(c=>c with{Text=SourceAnnotations.Clean(c.Text,c.Sources)}).ToArray()).ToArray();
        if(result.Any(g=>g.Any(c=>string.IsNullOrWhiteSpace(c.Text))))throw new JsonException("Абзац содержит только служебные ссылки, без текста.");
        if(ignoreEmptyParagraphs)result=result.Where(x=>x.Length>0).ToArray();
        if(result.Length==0||result.Any(x=>x.Length==0))throw new JsonException("Пустые варианты абзацев пересказа.");return result;
    }
    // A discretionary hyphen is formatting inside a word, not a word boundary.
    // Normalize only for comparison: source offsets and original text stay intact.
    static string Words(string text)=>string.Join(" ",Regex.Matches(text.Replace("\u00ad", "").ToLowerInvariant().Replace('ё','е'),@"\p{L}+").Select(m=>m.Value));
    // Conservative noun/adjective inflections only, after the independent semantic verdict.
    // Keep token order and negation; never use edit distance or approximate name matching.
    static readonly string[] Endings=["","а","я","у","ю","е","и","ы","ом","ем","ой","ей","ою","ею","ам","ям","ах","ях","ами","ями","ый","ий","ая","яя","ое","ее","ого","его","ому","ему","ым","им","ую","юю","ые","ие","ых","их","ыми","ими"];
    static bool SameWord(string a,string b){
        if(a==b)return true;if(a.Length<4||b.Length<4||!Regex.IsMatch(a+b,@"^[а-я]+$"))return false;
        int prefix=0;while(prefix<Math.Min(a.Length,b.Length)&&a[prefix]==b[prefix])prefix++;
        for(int n=prefix;n>=4;n--)if(Endings.Contains(a[n..])&&Endings.Contains(b[n..]))return true;
        return false;
    }
    public static bool Supports(string text,string quote,bool sentenceSpans=false){
        var original=Words(text).Split(' ',StringSplitOptions.RemoveEmptyEntries);int cursor=0;
        // Auditors may quote several exact spans with an explicit omission mark.
        // A whole-document auditor may also join exact sentences without an ellipsis.
        // Optional sentence gaps never permit skipped words inside a quoted sentence.
        // Each span must still occur verbatim by words, in order, in this candidate.
        var spans=Regex.Split(quote,sentenceSpans?@"\.{3,}|…+|(?<=[.!?])\s+":@"\.{3,}|…+").Select(Words).Where(s=>s.Length>0).ToArray();
        if(spans.Length==0)return false;
        foreach(string span in spans){var words=span.Split(' ');int at=-1;for(int i=cursor;i+words.Length<=original.Length;i++)if(words.Select((w,n)=>SameWord(original[i+n],w)).All(x=>x)){at=i;break;}if(at<0)return false;cursor=at+words.Length;}
        return true;
    }
    public static NarrativeChoice Evaluate(NarrativeCandidate candidate,VariantVerdict? verdict,NarrativeObligation[] required,HashSet<string> known,HashSet<string> sources,bool sentenceSpans=false){
        var problems=new List<string>();var covered=new List<string>();
        if(verdict==null)problems.Add("Нет отдельной проверки этого варианта.");
        else{
            problems.AddRange(verdict.Problems??[]);
            foreach(var r in required){var rows=(verdict.Coverage??[]).Where(c=>c.Requirement==r.Id).ToArray();
                if(r.Kind!="unresolved"&&rows.Length==1&&rows[0].Status=="present"&&Supports(candidate.Text,rows[0].Quote??"",sentenceSpans))covered.Add(r.Id);
                else problems.Add($"Не подтверждено обязательство {r.Id}: {r.Text}");
            }
            if((verdict.Requires??[]).Any(x=>!known.Contains(x)))problems.Add("Проверка указала неизвестную предпосылку.");
        }
        if(candidate.Sources.Length==0||candidate.Sources.Any(x=>!sources.Contains(x)))problems.Add("Некорректные ссылки на источники.");
        // Graph prerequisites are required as well as the auditor's inferred discourse dependencies.
        var needs=(verdict?.Requires??[]).Concat(required.SelectMany(r=>r.Dependencies)).Distinct().ToArray();
        return new(candidate,covered.ToArray(),needs,problems.Distinct().ToArray(),verdict!=null);
    }
    public static RetellingDraft Choose(NarrativeChoice[][] groups,int target,string[] available){
        var states=new List<(RetellingParagraph[] Text,HashSet<string> Covered,int Length)>{([],available.ToHashSet(),0)};
        var diagnostics=new List<RetellingIssue>();
        for(int i=0;i<groups.Length;i++){
            var next=new List<(RetellingParagraph[] Text,HashSet<string> Covered,int Length)>();
            foreach(var state in states)foreach(var c in groups[i].Where(c=>c.Checked&&c.Problems.Length==0)){
                var known=state.Covered.Concat(c.Covered).ToHashSet();if(c.Needs.Any(n=>!known.Contains(n)))continue;
                var p=new RetellingParagraph(c.Candidate.Text,c.Candidate.Sources){VariantId=c.Candidate.Id,Covered=c.Covered,Needs=c.Needs,IntegrityChecked=true};
                next.Add(([..state.Text,p],known,state.Length+(i==0?0:2)+p.Text.Length));
            }
            if(next.Count==0){
                // Preserve a diagnostic draft, never label it as an admissible length choice.
                foreach(var state in states){var c=groups[i].OrderByDescending(c=>c.Covered.Length).ThenBy(c=>c.Problems.Length+c.Needs.Count(n=>!state.Covered.Contains(n)&&!c.Covered.Contains(n))).ThenBy(c=>Math.Abs(c.Candidate.Text.Length-target/groups.Length)).First();
                    var p=new RetellingParagraph(c.Candidate.Text,c.Candidate.Sources){VariantId=c.Candidate.Id,Covered=c.Covered,Needs=c.Needs,IntegrityChecked=false};
                    next.Add(([..state.Text,p],new(state.Covered),state.Length+(i==0?0:2)+p.Text.Length));
                }
                var details=groups[i].SelectMany(c=>c.Problems).Distinct().Take(6);
                diagnostics.Add(new(i+1,"error","Нет допустимого варианта. "+string.Join("; ",details)+" Проверьте также предпосылки Requires. Диагностический текст сохранён; требуется редакция."));
            }
            double desired=(double)target*(i+1)/groups.Length;
            states=next.GroupBy(s=>s.Length+"|"+string.Join(";",s.Covered.Order())).Select(g=>g.First()).OrderBy(s=>s.Text.Count(p=>!p.IntegrityChecked)).ThenBy(s=>Math.Abs(s.Length-desired)).Take(4096).ToList();
        }
        var best=states.OrderBy(s=>s.Text.Count(p=>!p.IntegrityChecked)).ThenBy(s=>Math.Abs(s.Length-target)).First();
        return new(best.Text){IntegrityIssues=diagnostics.ToArray()};
    }
    public static async Task<RetellingDraft> Select(string raw,int target,string key,string folder,object original,
        NarrativeObligation[][] assignments,NarrativeObligation[] catalog,string[] available,HashSet<string> sourceIds,
        Func<string,string,object,Task<string>> request,CancellationToken token,int parallelism=1)
    {
        var candidates=Read(raw);var known=catalog.Select(r=>r.Id).Concat(available).ToHashSet();
        if(candidates.Length!=assignments.Length)throw new JsonException("Число абзацев не соответствует смысловому плану.");
        var groups=await ParallelWork.Map(Enumerable.Range(0,candidates.Length).ToArray(),Math.Max(1,parallelism),async i=>{
            token.ThrowIfCancellationRequested();var input=new{original,requirements=assignments[i].Select(r=>new{id=r.Id,r.Kind,r.Text,r.Dependencies}),
                available=catalog.Where(r=>available.Contains(r.Id)).Select(r=>new{id=r.Id,r.Text}),candidates=candidates[i].Select(c=>new{id=c.Id,text=c.Text,required=assignments[i].Select(r=>r.Id).ToArray()})};
            VariantAudit? audit=null;string? failure=null;
            try{audit=RetellingProtocol.Parse<VariantAudit>(await request(key+"-audit-p"+(i+1),RetellingIntegrityProtocol.Audit,input));}
            catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or System.Net.Http.HttpRequestException||ex is OperationCanceledException&&!token.IsCancellationRequested){failure=ex.Message;}
            var choices=candidates[i].Select(c=>{
                var verdicts=(audit?.Variants??[]).Where(v=>v.Id==c.Id).ToArray();return Evaluate(c,verdicts.Length==1?verdicts[0]:null,assignments[i],known,sourceIds);
            }).ToArray();
            string hash=ResultStore.Hash(JsonSerializer.Serialize(new{input,choices}));ResultStore.Write(Path.Combine(folder,"gates",key+"-p"+(i+1)+"-"+hash[..16]+".json"),new{Candidates=candidates[i],Required=assignments[i],Audit=audit,Choices=choices,Failure=failure});
            return choices;
        },token);
        var selected=Choose(groups,target,available);
        ResultStore.Write(Path.Combine(folder,"selections",key+"-"+ResultStore.Hash(JsonSerializer.Serialize(selected))[..16]+".json"),new{Target=target,Available=available,Selected=selected});return selected;
    }
}
