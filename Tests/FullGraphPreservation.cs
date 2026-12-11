// Проверяет перенос материалов полного графа на переданной книге. Подготовленные ответы помогают
// обнаружить повторную работу и изменения сохранённого материала.

using BookForm;
using System.Diagnostics;
using System.Text.Json;

static class FullGraphPreservation
{
    record Decision(string Key,string Kind,string Verdict,string Reason,int[] Evidence,double Seconds);
    record Candidate(string Key,string Kind,object Observation,KinshipCitation[] Evidence,string[] People,KinshipRelation? Relation=null);
    static readonly JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNameCaseInsensitive=true};
    public static async Task Run(string output,string runFolder,string bookFile)
    {
        var book=BookReader.Read(bookFile);var index=TextIndex.For(book);var dictionary=KinshipDictionary.LoadDefault();
        var before=ResultStore.Read<KinshipGraph>(Path.Combine(runFolder,"before.json"));var after=ResultStore.Read<KinshipGraph>(Path.Combine(runFolder,"after.json"));
        if(before.BookId!=index.BookId||after.BookId!=index.BookId)throw new Exception("Wrong source book");
        string Canon(string id){var seen=new HashSet<string>();while(seen.Add(id)&&after.Redirects.FirstOrDefault(r=>r.SourceId==id) is {} redirect)id=redirect.CanonicalId;return id;}
        string RelationKey(KinshipRelation r){string a=Canon(r.SubjectId),b=Canon(r.ObjectId);if(r.Symmetric&&string.CompareOrdinal(a,b)>0)(a,b)=(b,a);return a+"|"+r.TermId+"|"+b+"|"+r.NarrativeTime;}
        var people=after.Characters.Concat(before.Characters).GroupBy(p=>Canon(p.Id)).ToDictionary(g=>g.Key,g=>(g.FirstOrDefault(p=>p.Id==g.Key)??g.First()) with{Id=g.Key});
        var candidates=new List<Candidate>();
        foreach(var p in people.Values){
            var mentions=p.Mentions.OrderBy(c=>c.Start).DistinctBy(c=>c.SentenceNumber).ToArray();
            var selected=mentions.Length<=8?mentions:Enumerable.Range(0,8).Select(i=>mentions[(int)((long)i*(mentions.Length-1)/7)]).ToArray();
            candidates.Add(new("person-"+p.Id,"person",new{p.Id,p.Name,Kind="person",Mentions=selected.Select(c=>c.SentenceNumber)},selected,[p.Id]));
        }
        var oldKeys=before.Relations.Select(RelationKey).ToHashSet();var newKeys=after.Relations.Select(RelationKey).ToHashSet();
        foreach(var group in before.Relations.Concat(after.Relations).GroupBy(RelationKey)){
            var r=group.Last();string a=Canon(r.SubjectId),b=Canon(r.ObjectId);
            var evidence=group.SelectMany(r=>r.Evidence).DistinctBy(c=>c.SentenceNumber).OrderBy(c=>c.Start).ToArray();
            var relation=r with{SubjectId=a,ObjectId=b,Evidence=evidence};
            candidates.Add(new("relation-"+ResultStore.Hash(group.Key)[..24],"relation",new{Subject=a,Object=b,r.TermId,Certainty=r.Status,Time=r.NarrativeTime,Evidence=evidence.Select(c=>c.SentenceNumber)},evidence,[a,b],relation));
        }
        using var http=new HttpClient(new LocalOnly()){Timeout=Timeout.InfiniteTimeSpan};using var model=new KinshipModel(http,"LM Studio","gemma-4-12b-it-qat","",3);
        await model.GetBudgetAsync(default);
        var watch=Stopwatch.StartNew();int completed=0;object gate=new();
        var decisions=await ParallelWork.Map(candidates.ToArray(),3,async candidate=>{
            string reviewInstructions=StoryFactReview.Instructions+(candidate.Kind=="person"?"\nThis claim checks EXISTENCE of a narrative individual bearing the supplied name: supported if at least one supplied passage establishes that individual. The list of historical mentions can be contaminated: unrelated later mentions do not disprove existence. Do not claim that all mentions belong to this individual. Cite only the passages that establish the individual; a location or ordinary crowd still is not an individual.\n":"");
            string signature=ResultStore.Hash(reviewInstructions+index.BookId+dictionary.Hash+JsonSerializer.Serialize(candidate,Json)+JsonSerializer.Serialize(candidate.People.Where(people.ContainsKey).Select(id=>people[id]),Json));
                        string done=Path.Combine(output,candidate.Key+"-"+signature[..12]+".decision.json");if(File.Exists(done)){lock(gate)completed++;return ResultStore.Read<Decision>(done);}
            // These prompt changes broaden nonhuman actors and distinguish existence from mention continuity.
            // Positive decisions under the narrower definition remain usable; negatives are rechecked.
            foreach(string priorInstructions in new[]{StoryFactReview.Instructions,StoryFactReview.PreNonhumanInstructions}){
            string priorSignature=ResultStore.Hash(priorInstructions+index.BookId+dictionary.Hash+JsonSerializer.Serialize(candidate,Json)+JsonSerializer.Serialize(candidate.People.Where(people.ContainsKey).Select(id=>people[id]),Json));
            string priorPath=Path.Combine(output,candidate.Key+"-"+priorSignature[..12]+".decision.json");
            if(File.Exists(priorPath)){var prior=ResultStore.Read<Decision>(priorPath);if(prior.Verdict=="supported"){ResultStore.Write(done,prior);lock(gate)completed++;return prior;}}
            }
            var timer=Stopwatch.StartNew();var anchors=candidate.People.Where(people.ContainsKey).SelectMany(id=>people[id].Mentions.Take(1).Concat(people[id].Mentions.TakeLast(1))).Select(c=>c.SentenceNumber);
            var numbers=candidate.Evidence.SelectMany(c=>Enumerable.Range(Math.Max(1,c.SentenceNumber-2),Math.Min(index.Sentences.Length,c.SentenceNumber+2)-Math.Max(1,c.SentenceNumber-2)+1)).Concat(anchors).Distinct().Order().ToArray();
            // All cited passages remain available. Long evidence is checked in bounded
            // packets until support is found; uncertain evidence is never called false.
            var packets=new List<int[]>();var part=new List<int>();int size=0;
            foreach(int n in numbers){var sentence=index.Sentences[n-1];int length=sentence.End-sentence.Start;if(size+length>14000&&part.Count>0){packets.Add(part.ToArray());part.Clear();size=0;}part.Add(n);size+=length;}if(part.Count>0)packets.Add(part.ToArray());
            var replies=new List<StoryFactVerdict>();int packet=0;
            foreach(var group in packets){
                string input=JsonSerializer.Serialize(new{claims=new[]{new{Id=candidate.Key,Kind=candidate.Kind,Reason="Independent preservation audit; classify from original, not from previous verdicts",Observation=candidate.Observation}},
                    people=candidate.People.Where(people.ContainsKey).Select(id=>new{Id=id,people[id].Name,Aliases=after.AliasFacts.Where(a=>a.CharacterId==id&&a.Certainty=="explicit"&&a.Scope=="global").Select(a=>a.Text).Distinct(),anchors=people[id].Mentions.Take(1).Concat(people[id].Mentions.TakeLast(1)).Select(c=>c.SentenceNumber)}),
                    source=group.Concat(anchors).Distinct().Order().Select(n=>{var s=index.Sentences[n-1];return new{Sentence=n,Text=book.Text[s.Start..s.End]};}),
                    terms=candidate.Relation is {} relation&&dictionary.Terms.TryGetValue(relation.TermId,out var term)?new[]{term}:Array.Empty<KinshipTerm>()},Json);
                string prefix=Path.Combine(output,candidate.Key+"-"+packet++ +"-"+ResultStore.Hash(reviewInstructions+input+JsonSerializer.Serialize(StoryFactReview.Schema(input)))[..12]);
                string raw=await RequestExecutor.Execute(new("graph-preservation",reviewInstructions,input,prefix),model,default);
                var reply=StoryFactReview.ReadReply(raw);
                if(reply.Checks.Length!=1||reply.Checks[0].Id!=candidate.Key||reply.Checks[0].Verdict is not ("supported" or "contradicted" or "uncertain"))throw new Exception("Wrong audit target");
                var check=reply.Checks[0];var allowed=group.Concat(anchors).ToHashSet();if(check.Evidence.Any(n=>!allowed.Contains(n))||check.Verdict=="supported"&&check.Evidence.Length==0)throw new Exception("Invalid audit evidence");
                replies.Add(check);if(check.Verdict=="supported")break;
            }
            var best=replies.FirstOrDefault(v=>v.Verdict=="supported")??replies.FirstOrDefault(v=>v.Verdict=="uncertain")??replies.FirstOrDefault();
            var result=new Decision(candidate.Key,candidate.Kind,best?.Verdict??"uncertain",best?.Reason??"Нет исходных цитат",best?.Evidence??[],timer.Elapsed.TotalSeconds);ResultStore.Write(done,result);
            lock(gate){completed++;Console.WriteLine($"12B preservation {completed}/{candidates.Count}: {candidate.Key} {result.Verdict}");ResultStore.Write(Path.Combine(output,"status.json"),new{Completed=completed,Total=candidates.Count,Seconds=watch.Elapsed.TotalSeconds,Current=candidate.Key,Model="gemma-4-12b-it-qat",Streams=3});}
            return result;
        },default);
        var verdicts=decisions.ToDictionary(d=>d.Key);var rejectedPeople=decisions.Where(d=>d.Kind=="person"&&d.Verdict=="contradicted").Select(d=>d.Key[7..]).ToHashSet();
        var confirmed=new List<KinshipRelation>();var uncertain=new List<KinshipRelation>();var comparison=new List<object>();
        foreach(var c in candidates.Where(c=>c.Relation!=null)){
            var r=c.Relation!;var d=verdicts[c.Key];bool endpoints=people.ContainsKey(r.SubjectId)&&people.ContainsKey(r.ObjectId)&&!rejectedPeople.Contains(r.SubjectId)&&!rejectedPeople.Contains(r.ObjectId)&&r.SubjectId!=r.ObjectId;
                        string verdict=endpoints?d.Verdict:"uncertain";
            string witnessText=string.Join(" ",d.Evidence.Where(n=>n>=1&&n<=index.Sentences.Length).SelectMany(n=>Enumerable.Range(Math.Max(1,n-2),Math.Min(index.Sentences.Length,n+2)-Math.Max(1,n-2)+1)).Distinct().Select(n=>{var sentence=index.Sentences[n-1];return book.Text[sentence.Start..sentence.End];}));
            bool NamedWitness(string id){
                if(!people.TryGetValue(id,out var person))return false;
                var names=after.AliasFacts.Where(a=>Canon(a.CharacterId)==id&&a.Scope=="global"&&a.Certainty=="explicit").Select(a=>a.Text).Append(person.Name).Where(n=>!string.IsNullOrWhiteSpace(n)&&char.IsUpper(n.Trim()[0])).Distinct().ToArray();
                if(names.Length==0)return true; // Contextual unnamed actors remain subject to model review.
                return names.Any(name=>StoryFactSafety.ContainsName(witnessText,name)||name.Contains(' ')&&!System.Text.RegularExpressions.Regex.IsMatch(name.Split(' ')[0],"(ая|яя|ый|ий|ой)$")&&StoryFactSafety.ContainsName(witnessText,name.Split(' ')[0]));
            }
            bool namedWitness=endpoints&&NamedWitness(r.SubjectId)&&NamedWitness(r.ObjectId);
                        bool identityUnresolved=endpoints&&new[]{"parent","child","sibling","spouse"}.Any(prefix=>r.TermId.StartsWith(prefix,StringComparison.Ordinal))&&
                !string.IsNullOrWhiteSpace(people[r.SubjectId].Name)&&!string.IsNullOrWhiteSpace(people[r.ObjectId].Name)&&char.IsUpper(people[r.SubjectId].Name[0])&&char.IsUpper(people[r.ObjectId].Name[0])&&
                (StoryFactSafety.ContainsName(people[r.SubjectId].Name,people[r.ObjectId].Name)||StoryFactSafety.ContainsName(people[r.ObjectId].Name,people[r.SubjectId].Name));
            if(verdict=="supported"&&(!namedWitness||identityUnresolved))verdict="uncertain";
            comparison.Add(new{Key=RelationKey(r),WasInOriginal=oldKeys.Contains(RelationKey(r)),WasInFirstPass=newKeys.Contains(RelationKey(r)),r.SubjectId,Subject=people.GetValueOrDefault(r.SubjectId)?.Name,r.TermId,r.ObjectId,Object=people.GetValueOrDefault(r.ObjectId)?.Name,Verdict=verdict,d.Reason,d.Evidence,EndpointsAccepted=endpoints,NamedWitness=namedWitness,IdentityUnresolved=identityUnresolved,AdmissionNote=verdict!=d.Verdict?"Недостаточно привязки участников к цитатам: сохранено как неоднозначное наблюдение.":""});
            if(endpoints&&verdict=="supported")confirmed.Add(r with{Status="explicit"});else if(endpoints&&verdict=="uncertain")uncertain.Add(r with{Status="ambiguous"});
        }
        ResultStore.Write(Path.Combine(output,"comparison.json"),comparison);
        ResultStore.Write(Path.Combine(output,"vertex-audit.json"),decisions.Where(d=>d.Kind=="person").Select(d=>new{Id=d.Key[7..],people[d.Key[7..]].Name,d.Verdict,d.Reason,d.Evidence}));
        // A separate candidate artifact: never overwrite the library with an incomplete audit.
        var retained=people.Values.Where(p=>!rejectedPeople.Contains(p.Id)).ToArray();var retainedIds=retained.Select(p=>p.Id).ToHashSet();
        var sourcePeople=after.SourceCharacters.Concat(before.SourceCharacters.Select(p=>p with{Aliases=[],Description=""})).DistinctBy(p=>p.Id).Where(p=>retainedIds.Contains(Canon(p.Id))).ToArray();
        var sourceIds=sourcePeople.Select(p=>p.Id).ToHashSet();
        var auditIssues=decisions.Where(d=>d.Verdict!="supported").Select(d=>new StoryFactIssue("audit-"+d.Key,"whole-graph",d.Kind,d.Reason,JsonSerializer.Serialize(candidates.First(c=>c.Key==d.Key).Observation,Json)){Verdict=d.Verdict,ReviewReason=d.Reason});
        ResultStore.Write(Path.Combine(output,"audited-graph.json"),after with{Characters=retained,SourceCharacters=sourcePeople,Relations=confirmed.Concat(uncertain).ToArray(),SourceRelations=confirmed.Concat(uncertain).ToArray(),
            Redirects=after.Redirects.Where(r=>sourceIds.Contains(r.SourceId)&&sourceIds.Contains(r.CanonicalId)).ToArray(),AliasFacts=after.AliasFacts.Where(a=>sourceIds.Contains(a.CharacterId)).ToArray(),Bindings=after.Bindings.Where(b=>sourceIds.Contains(b.PersonId)).ToArray(),IdentityDecisions=after.IdentityDecisions.Where(d=>sourceIds.Contains(d.LeftId)&&sourceIds.Contains(d.RightId)).ToArray(),
            FactIssues=after.FactIssues.Concat(auditIssues).ToArray(),Importance=after.Importance.Where(i=>retainedIds.Contains(i.CharacterId)).ToArray(),Complete=false,ImportanceFinal=false});
        ResultStore.Write(Path.Combine(output,"summary.json"),new{Completed=true,Seconds=watch.Elapsed.TotalSeconds,CostUsd=0,Persons=people.Count,RejectedPersons=rejectedPeople.Count,RelationCandidates=comparison.Count,Confirmed=confirmed.Count,Uncertain=uncertain.Count,Total=candidates.Count});
        Console.WriteLine($"AUDIT DONE {watch.Elapsed.TotalSeconds:F1}s, {confirmed.Count} confirmed, {uncertain.Count} uncertain; API $0");
    }
    sealed class LocalOnly:DelegatingHandler{public LocalOnly():base(new HttpClientHandler()){}protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){if(r.RequestUri?.Host!="127.0.0.1"||r.RequestUri.Port!=1234||r.RequestUri.AbsolutePath.Contains("/load")||r.RequestUri.AbsolutePath.Contains("/unload"))throw new Exception("Only local inference on the loaded model is allowed");return base.SendAsync(r,t);}}
}
