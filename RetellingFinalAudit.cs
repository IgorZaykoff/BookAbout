// Проверяет готовый текст по окнам и по дальним связям событий. Последовательная память окна и
// независимые проверки имеют разные требования к порядку выполнения.

using System.Text.Json;
namespace BookForm;

public static class RetellingFinalAudit
{
    public const string EvidenceVersion="whole-paragraphs-v1";
    sealed record Passage(int Number,string Text,int Offset=0);
    // Окна связного текста обрабатываются с последовательной памятью. Дальние независимые отношения можно
    // проверять параллельно и затем собрать в общий отчёт.
    public static async Task<RetellingIntegrityReport> Run(RetellingResult result,NarrativeObligation[] obligations,string folder,
        Func<string,string,object,Task<string>> request,CancellationToken token,IProgress<ProcessingProgress>? progress,Action<RetellingIntegrityReport>? updated=null,int parallelism=1)
    {
        var paragraphs=result.Parts.SelectMany(p=>p.Paragraphs).ToArray();var all=paragraphs.Select((p,i)=>new Passage(i+1,p.Text)).ToArray();
        var checks=new List<CoherenceCheck>();var findings=new List<IntegrityFinding>();var known=new HashSet<string>();bool finished=false;
        var links=obligations.Where(r=>r.Kind is "cause" or "motivation").ToArray();
        int offset=0;foreach(var part in result.Parts){foreach(var issue in part.Issues.Where(x=>x.Severity is "error" or "uncertain"))
            findings.Add(new(issue.Severity,issue.Paragraph>0?[offset+issue.Paragraph]:[],"Проверка фрагмента: "+issue.Message,[]));offset+=part.Paragraphs.Length;}
        for(int i=0;i<paragraphs.Length;i++){
            var p=paragraphs[i];if(!p.IntegrityChecked){findings.Add(new("error",[i+1],"Абзац не прошёл допуск по обязательным фактам и предпосылкам.",[]));continue;}
            var available=known.Concat(p.Covered).ToHashSet();var absent=p.Needs.Where(id=>!available.Contains(id)).ToArray();
            if(absent.Length>0)findings.Add(new("error",[i+1],"Предпосылка отсутствует перед зависимым утверждением.",absent));known.UnionWith(p.Covered);
        }
        var missing=obligations.Where(r=>!known.Contains(r.Id)).Select(r=>r.Id).ToArray();
        foreach(var r in obligations.Where(r=>missing.Contains(r.Id)))findings.Add(new("error",[],"Не подтверждено обязательное содержание: "+r.Text,[r.Id]));
        var pieces=all.SelectMany(Split).ToArray();var windows=new List<Passage[]>();var batch=new List<Passage>();int length=0;
        foreach(var p in pieces){if(batch.Count>0&&length+p.Text.Length>6000){windows.Add(batch.ToArray());batch.Clear();length=0;}batch.Add(p);length+=p.Text.Length;}
        if(batch.Count>0)windows.Add(batch.ToArray());
        progress?.Report(new("Пересказ: итоговая проверка всего текста",0,windows.Count,WorkflowPhase.Verification){Step="review"});
        string memory="";
        for(int i=0;i<windows.Count;i++){
            var current=windows[i];var ids=current.Select(p=>p.Number).Distinct().ToArray();
            var relevant=ids.SelectMany(n=>paragraphs[n-1].Covered).ToHashSet();
            var input=new{kind="full_text_window",mode=result.Mode,current,previous=i>0?windows[i-1].TakeLast(1).ToArray():[],next=i+1<windows.Count?windows[i+1].Take(1).ToArray():[],previousSummary=memory,
                obligations=obligations.Where(r=>relevant.Contains(r.Id)).Select(r=>new{r.Id,r.Kind,r.Text}),
                sourceEvidence=result.Mode=="about"?SourceEvidence(result,current.Select(p=>p.Number).Distinct().ToArray()):Array.Empty<object>()};
            var check=await Check("window-"+(i+1),"window",ids,input);checks.Add(check);if(check.Complete)memory=check.Summary;
            Publish();progress?.Report(new("Пересказ: итоговая проверка всего текста",i+1,windows.Count,WorkflowPhase.Verification){Step="review"});
        }
        progress?.Report(new("Пересказ: проверка причинных связей",0,links.Length,WorkflowPhase.Verification){Step="review"});
        object progressGate=new();int linksDone=0;
        var linkChecks=await ParallelWork.Map(Enumerable.Range(0,(links.Length+3)/4).Select(n=>n*4).ToArray(),Math.Max(1,parallelism),async i=>{
            var group=links.Skip(i).Take(4).ToArray();var wanted=group.SelectMany(r=>r.Dependencies.Append(r.Id)).ToHashSet();
            var ids=Enumerable.Range(0,paragraphs.Length).Where(n=>paragraphs[n].Covered.Any(wanted.Contains)).Select(n=>n+1).ToArray();
            var input=new{kind="distant_causal_links",mode=result.Mode,links=group,passages=ids.Select(n=>new{Number=n,Text=Excerpt(paragraphs[n-1].Text),IsExcerpt=paragraphs[n-1].Text.Length>3000})};
            var check=await Check("links-"+i,"links",ids,input);
            lock(progressGate){linksDone+=group.Length;progress?.Report(new("Пересказ: проверка причинных связей",linksDone,links.Length,WorkflowPhase.Verification){Step="review"});}return check;
        },token);
        checks.AddRange(linkChecks);Publish();progress?.Report(new("Пересказ: проверка причинных связей",links.Length,links.Length,WorkflowPhase.Verification){Step="review"});
        var level=checks.Where(c=>c.Kind=="window"&&c.Complete).ToArray();int depth=0;
        while(level.Length>1){
            var next=new List<CoherenceCheck>();progress?.Report(new("Пересказ: сквозная связность",0,level.Length,WorkflowPhase.Verification){Step="review"});
            int synthesisDone=0;
            void Completed(int count){lock(progressGate){synthesisDone+=count;progress?.Report(new("Пересказ: сквозная связность",synthesisDone,level.Length,WorkflowPhase.Verification){Step="review"});}}
            var combined=await ParallelWork.Map(Enumerable.Range(0,(level.Length+3)/4).Select(n=>n*4).ToArray(),Math.Max(1,parallelism),async i=>{
                var group=level.Skip(i).Take(4).ToArray();if(group.Length==1){Completed(1);return (Check:group[0],New:false);}
                var ids=group.SelectMany(c=>c.Paragraphs).Distinct().Order().ToArray();
                var input=new{kind="whole_book_synthesis",mode=result.Mode,spans=group.Select(c=>new{First=c.Paragraphs.Min(),Last=c.Paragraphs.Max(),c.Summary,c.Issues})};
                var check=await Check($"synthesis-{depth}-{i}","synthesis",ids,input);Completed(group.Length);return (Check:check,New:true);
            },token);
            foreach(var row in combined){next.Add(row.Check);if(row.New)checks.Add(row.Check);}Publish();progress?.Report(new("Пересказ: сквозная связность",level.Length,level.Length,WorkflowPhase.Verification){Step="review"});
            if(next.Any(c=>!c.Complete))break;level=next.ToArray();depth++;
        }
        finished=true;return Publish();

        RetellingIntegrityReport Publish(){
            int count=checks.Where(c=>c.Kind=="window"&&c.Complete).SelectMany(c=>c.Paragraphs).Distinct().Count();
            bool complete=finished&&checks.Count(c=>c.Kind=="window")==windows.Count&&count==paragraphs.Length&&checks.All(c=>c.Complete)
                &&checks.Count(c=>c.Kind=="links")==((links.Length+3)/4);
            var issues=findings.Concat(checks.SelectMany(c=>c.Issues)).ToArray();
            var report=new RetellingIntegrityReport(complete,complete&&missing.Length==0&&issues.Length==0,count,paragraphs.Length,missing,checks.ToArray(),issues);
            ResultStore.Write(Path.Combine(folder,"integrity","report.json"),report);updated?.Invoke(report);return report;
        }
        async Task<CoherenceCheck> Check(string key,string kind,int[] ids,object input){
            token.ThrowIfCancellationRequested();string hash=ResultStore.Hash(JsonSerializer.Serialize(input)),path=Path.Combine(folder,"integrity",key+"-"+hash[..16]+".json");
            int attempt=0;
            if(File.Exists(path)){
                var saved=ResultStore.Read<CoherenceCheck>(path);if(saved.Complete)return saved;
                ResultStore.Write(Path.Combine(folder,"integrity","history",key+"-"+ResultStore.Hash(JsonSerializer.Serialize(saved))[..16]+".json"),saved);
                string retryPath=path+".attempt.json";attempt=File.Exists(retryPath)?ResultStore.Read<int>(retryPath)+1:1;ResultStore.Write(retryPath,attempt);
            }
            CoherenceCheck check;
            try{
                var reply=RetellingProtocol.Parse<CoherenceReply>(await request("final-"+key+(attempt==0?"":"-retry-"+attempt),RetellingIntegrityProtocol.Final,input));
                if(reply.Issues==null||string.IsNullOrWhiteSpace(reply.Summary))throw new JsonException("Неполный ответ итоговой проверки.");
                var issues=reply.Issues.Select(x=>x with{Paragraphs=(x.Paragraphs??[]).Where(n=>n>=1&&n<=paragraphs.Length).Distinct().ToArray(),Obligations=x.Obligations??[]}).ToArray();
                check=new(key,kind,ids,reply.Summary,issues,true);
            }catch(Exception ex)when(ex is IOException or InvalidDataException or JsonException or System.Net.Http.HttpRequestException||ex is OperationCanceledException&&!token.IsCancellationRequested){
                check=new(key,kind,ids,"",[new("uncertain",ids,"Итоговая проверка не завершена: "+AppLog.Redact(ex.Message),[])],false);
            }
            ResultStore.Write(path,check);return check;
        }
    }
    static IEnumerable<Passage> Split(Passage p){
        int at=0;while(at<p.Text.Length){int end=Math.Min(p.Text.Length,at+3000);if(end<p.Text.Length){int space=p.Text.LastIndexOf(' ',end-1,end-at);if(space>at)end=space+1;}
            yield return p with{Text=p.Text[at..end],Offset=at};at=end;}
    }
    static string Excerpt(string text)=>text.Length<=3000?text:text[..1500]+"\n[пропущена середина абзаца]\n"+text[^1500..];
    static object[] SourceEvidence(RetellingResult result,int[] numbers){
        var paragraphs=result.Parts.SelectMany(p=>p.Paragraphs).ToArray();var rows=new List<object>();int quota=6000/Math.Max(1,numbers.Length);
        foreach(int n in numbers){var p=paragraphs[n-1];int used=0;var words=System.Text.RegularExpressions.Regex.Matches(p.Text.ToLowerInvariant(),@"\p{L}{4,}").Select(m=>m.Value[..Math.Min(5,m.Value.Length)]).ToHashSet();
            // A high-scoring sentence may depend on the preceding speaker, intention or request.
            // Keep each available source paragraph together rather than selecting isolated matches.
            var passages=RetellingPlanning.Evidence(result,p.Sources).GroupBy(c=>c.ParagraphNumber).Select(g=>new{Paragraph=g.Key,First=g.MinBy(c=>c.Start)!,Text=string.Concat(g.OrderBy(c=>c.Start).Select(c=>c.Quote))});
            foreach(var c in passages.OrderByDescending(c=>words.Count(w=>c.Text.Contains(w,StringComparison.OrdinalIgnoreCase))/Math.Sqrt(Math.Max(1,c.Text.Length))).ThenBy(c=>c.First.Start)){
                if(used+c.Text.Length>quota)continue;rows.Add(new{paragraph=n,c.First.ChunkNumber,ParagraphNumber=c.Paragraph,c.First.SentenceNumber,text=c.Text});used+=c.Text.Length;
            }
        }
        return rows.ToArray();
    }
}
