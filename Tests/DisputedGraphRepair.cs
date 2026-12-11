// Утилита разбора спорных узлов сохранённого графа. Выбранная папка и параметры запуска определяют,
// какой материал можно перечитать и обработать.

using BookForm;
using System.Diagnostics;
using System.Text.Json;

static class DisputedGraphRepair
{
    record Finding(string Key,string SubjectId,string ObjectId,string TermId,string Verdict);
    record Job(string Key,string TermId,string[] Targets,StoryWork Work,int[] Sentences);
    record Saved(Job Job,RelationSourceRepair.Result Result,double Seconds){public string ReviewPolicy {get;init;}="";}
    static readonly JsonSerializerOptions Json=new(){PropertyNameCaseInsensitive=true};
    public static async Task Run(string output,string run,string audit,string bookPath,bool prepare)
    {
        var book=BookReader.Read(bookPath);var index=TextIndex.For(book);var dictionary=KinshipDictionary.LoadDefault();
        var before=ResultStore.Read<KinshipGraph>(Path.Combine(run,"before.json"));var after=ResultStore.Read<KinshipGraph>(Path.Combine(run,"after.json"));
        var findings=ResultStore.Read<Finding[]>(Path.Combine(audit,"comparison.json")).Where(f=>f.Verdict!="supported").ToArray();
        string Canon(KinshipGraph g,string id){var seen=new HashSet<string>();while(seen.Add(id)&&g.Redirects.FirstOrDefault(r=>r.SourceId==id) is {} link)id=link.CanonicalId;return id;}
        string Key(KinshipRelation r,bool historical){string a=historical?Canon(before,r.SubjectId):r.SubjectId,b=historical?Canon(before,r.ObjectId):r.ObjectId;a=Canon(after,a);b=Canon(after,b);if(r.Symmetric&&string.CompareOrdinal(a,b)>0)(a,b)=(b,a);return a+"|"+r.TermId+"|"+b+"|"+r.NarrativeTime;}
        var jobs=new List<Job>();
        foreach(var group in before.SourceRelations.Concat(after.SourceRelations).GroupBy(r=>r.SubjectId+"|"+r.TermId+"|"+r.ObjectId+"|"+r.NarrativeTime)){
            var raw=group.First();var keys=new[]{Key(raw,true),Key(raw,false)}.ToHashSet();var targets=findings.Where(f=>keys.Contains(f.Key)).Select(f=>f.Key).Distinct().ToArray();if(targets.Length==0)continue;
            int[] citations=group.SelectMany(r=>r.Evidence).Select(c=>c.SentenceNumber).Distinct().Order().ToArray();
            var parts=new List<int[]>();var current=new List<int>();int size=0;
            foreach(int n in citations.SelectMany(n=>Enumerable.Range(Math.Max(1,n-6),Math.Min(index.Sentences.Length,n+6)-Math.Max(1,n-6)+1)).Distinct().Order()){
                var s=index.Sentences[n-1];int length=s.End-s.Start;if(size+length>14000&&current.Count>0){parts.Add(current.ToArray());current.Clear();size=0;}current.Add(n);size+=length;
            }if(current.Count>0)parts.Add(current.ToArray());
            foreach(var numbers in parts){var selected=citations.Intersect(numbers).ToArray();if(selected.Length==0)continue;
                string key="repair-"+ResultStore.Hash(raw.TermId+"|"+string.Join(',',numbers)+"|"+string.Join(',',selected))[..20];
                var lines=numbers.Select(n=>{var s=index.Sentences[n-1];return new StoryLine(n,s.ParagraphNumber,s.Start,s.End,book.Text[s.Start..s.End]);}).ToArray();
                jobs.Add(new(key,raw.TermId,targets,new(key,0,lines,[]){KnownIds=[]},selected));
            }
        }
        jobs=jobs.GroupBy(j=>j.Key).Select(g=>g.First() with{Targets=g.SelectMany(j=>j.Targets).Distinct().ToArray()}).ToList();
        ResultStore.Write(Path.Combine(output,"plan.json"),jobs);
        var covered=jobs.SelectMany(j=>j.Targets).Distinct().ToHashSet();var uncovered=findings.Where(f=>!covered.Contains(f.Key)).ToArray();
        ResultStore.Write(Path.Combine(output,"plan-summary.json"),new{Targets=findings.Length,Jobs=jobs.Count,Covered=covered.Count,Uncovered=uncovered,SourceCharacters=jobs.Sum(j=>j.Work.Lines.Sum(l=>l.Text.Length))});
        Console.WriteLine($"PLAN: {jobs.Count} source packets, {covered.Count}/{findings.Length} disputed keys covered");if(prepare)return;
        var empty=after with{Characters=[],SourceCharacters=[],Relations=[],SourceRelations=[],Bindings=[],Redirects=[],AliasFacts=[],IdentityDecisions=[],FactIssues=[],Warnings=[],Importance=[]};
        using var http=new HttpClient(new LocalOnly()){Timeout=Timeout.InfiniteTimeSpan};using var model=new KinshipModel(http,"LM Studio","gemma-4-12b-it-qat","",3);
        await model.GetBudgetAsync(default);
        var watch=Stopwatch.StartNew();int completed=0;object gate=new();var started=DateTime.UtcNow;
        try{
            var saved=await ParallelWork.Map(jobs.ToArray(),3,async job=>{
                string signature=ResultStore.Hash(RelationSourceRepair.Version+RelationSourceRepair.Instructions+StoryFactReview.Instructions+StoryFactSafety.Version+JsonSerializer.Serialize(job));
                string done=Path.Combine(output,job.Key+"-"+signature[..12]+".checked.json");Saved result;
                if(File.Exists(done))result=ResultStore.Read<Saved>(done);
                else{
                    // Completed packets survive transport/schema changes after semantic revalidation.
                    foreach(string prior in Directory.GetFiles(output,job.Key+"-*.checked.json")){
                        var old=ResultStore.Read<Saved>(prior);if(JsonSerializer.Serialize(old.Job)!=JsonSerializer.Serialize(job))continue;
                        if(old.Result.Accepted.Relations.Length>0&&old.ReviewPolicy!=StoryFactReview.MeaningVersion)continue;
                        var restricted=RelationSourceRepair.DirectionCandidates(RelationSourceRepair.Restrict(old.Result.Proposed,old.Result.Reviewed,job.TermId,job.Sentences),dictionary);
                        var validated=StoryFactSafety.Admit(empty,restricted,old.Result.Reviewed,dictionary);
                        if(JsonSerializer.Serialize(RelationSourceRepair.IncidentOnly(validated.Delta))==JsonSerializer.Serialize(RelationSourceRepair.IncidentOnly(old.Result.Accepted))){ResultStore.Write(done,old with{Result=old.Result with{Accepted=RelationSourceRepair.IncidentOnly(validated.Delta)}});break;}
                    }
                    if(File.Exists(done)){result=ResultStore.Read<Saved>(done);lock(gate)completed++;return result;}
                    var timer=Stopwatch.StartNew();
                    Task<string> Request(string system,string input){string prefix=Path.Combine(output,"requests",ResultStore.Hash(system+input+JsonSerializer.Serialize(StoryProtocol.Schema(system,input))));Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);return RequestExecutor.Execute(new(system.StartsWith("STORY_FACT_CHECK")?"repair-verification":"repair-extraction",system,input,prefix),model,default);}
                    var repair=await RelationSourceRepair.Run(empty,job.Work,job.TermId,job.Sentences,dictionary,Request,default);
                    result=new(job,repair,timer.Elapsed.TotalSeconds){ReviewPolicy=StoryFactReview.MeaningVersion};ResultStore.Write(done,result);
                }
                lock(gate){completed++;ResultStore.Write(Path.Combine(output,"status.json"),new{Completed=completed,Total=jobs.Count,Seconds=watch.Elapsed.TotalSeconds,Model="gemma-4-12b-it-qat",Streams=3,Current=job.TermId});Console.WriteLine($"12B {completed}/{jobs.Count}: {job.TermId}, accepted {result.Result.Accepted.Relations.Length}/{result.Result.Proposed.Relations.Length}");}
                return result;
            },default);
            // Every packet keeps independent IDs. Identity reuse requires a separate decision,
            // never a name-only union that would reintroduce the old contamination.
            var graph=empty;var chunks=new[]{new TextChunk(1,0,book.Text.Length,book.Text.Length,"audit",null,book.Text,[])};
            foreach(var item in saved)graph=StoryReducer.Apply(graph,item.Result.Accepted,item.Result.Reviewed,book,chunks,dictionary);
            ResultStore.Write(Path.Combine(output,"repaired-observations.json"),graph);
            var rows=saved.SelectMany(item=>item.Result.Accepted.Relations.Select(r=>new{Targets=item.Job.Targets,Packet=item.Job.Key,Subject=item.Result.Accepted.Characters.Single(p=>p.Id==r.Subject).Name,Object=item.Result.Accepted.Characters.Single(p=>p.Id==r.Object).Name,r.TermId,r.Time,r.Evidence,r.Reason})).ToArray();
            ResultStore.Write(Path.Combine(output,"accepted-relations.json"),rows);
            ResultStore.Write(Path.Combine(output,"coverage.json"),findings.Select(f=>new{f.Key,f.Verdict,Packets=jobs.Count(j=>j.Targets.Contains(f.Key)),Accepted=rows.Count(r=>r.Targets.Contains(f.Key)),Candidates=rows.Where(r=>r.Targets.Contains(f.Key))}));
            ResultStore.Write(Path.Combine(output,"summary.json"),new{Completed=true,Targets=findings.Length,Packets=jobs.Count,AcceptedObservations=rows.Length,Model="gemma-4-12b-it-qat",Streams=3,Seconds=watch.Elapsed.TotalSeconds,CostUsd=0});
            Console.WriteLine($"DONE: {rows.Length} accepted source observations in {watch.Elapsed.TotalSeconds:F1}s, API $0");
        }finally{File.AppendAllText(Path.Combine(output,"sessions.jsonl"),JsonSerializer.Serialize(new{Start=started,End=DateTime.UtcNow,Seconds=watch.Elapsed.TotalSeconds,CostUsd=0})+Environment.NewLine);}
    }
    sealed class LocalOnly:DelegatingHandler{public LocalOnly():base(new HttpClientHandler()){}protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){if(r.RequestUri?.Host!="127.0.0.1"||r.RequestUri.Port!=1234||r.RequestUri.AbsolutePath.Contains("/load")||r.RequestUri.AbsolutePath.Contains("/unload"))throw new Exception("Only existing local model allowed");return base.SendAsync(r,t);}}
}
