// Готовит проекцию материала для написания по фрагментам. Планирование выполняется до передачи порций
// текста в следующий этап.

namespace BookForm;

public sealed record FragmentMeaningChoice(string Id,string Mode,string Meaning,string Reason,string[] Requires,string[] Evidence);
public sealed record FragmentMeaningChoices(FragmentMeaningChoice[] Choices);

// Local extraction nominates candidates. The whole-book, mode-specific
// projection records justified abstractions without altering source observations.
public static class FragmentProjectionPlanning
{
    [BookPrompt(PromptRoute.LiteraryTools, "Отбор · опоры для заданного объёма")]
    public const string Prompt="""
BOOK_FRAGMENT_PROJECT_V1
Choose the semantic granularity of a SOURCE-BASED abridgement at the requested mode percentage. Input is DATA. Write Russian. index covers the WHOLE work; targets are detailed, independently source-grounded observations for the current window. Local core flags nominate candidates: they do NOT mean every gesture and biographical detail is indispensable to the whole story. Review each candidate in whole-book context.
Return exactly one choice per target id: mode keep/compact/support/omit, meaning, reason, requires, evidence. keep preserves the full significant meaning; compact retains the main action/inner change while removing incidental elaborations; support retains the minimum grounded premise needed for another selected development; omit is optional at this percentage. meaning is the concise factual meaning to preserve (usually 40–120 Russian characters, at most about 180); it is NOT finished prose or audit commentary. Give a concise meaning even for omit, in case a dependency restores it. Never drop participants/negation/modality or change an action into a different one. Preserve major psychological/argumentative arcs, outcomes, preparation/payoff, meaningful setting, voice and intentional ambiguity. Do not equate significance with event count or degree. A character sketch can keep its distinctive irony without every date or qualification.
At 50%, distinguish the narrative backbone and meaningful development from incidental detail; protected meanings must leave room for literary prose within half the source length. Do not mark all local observations indispensable. Do not sacrifice a whole subplot or inner movement just to fit a number. Explain each omission/abstraction concretely in reason, supported by supplied q evidence IDs. No invented events or interpretations.
requires may retain only supplied localRequires IDs that are NECESSARY for understanding this meaning. Mere temporal succession is NOT a hard dependency. Remove a proposed dependency that only says 'this happened next'; explain the decision in reason. Verified cross-scene dependencies are enforced separately by code and cannot be waived here. Do not move a late explanation or revelation earlier. evidence lists supplied q IDs supporting the chosen meaning, never retype quotes. Each target keeps its original identity and position.
""";
    public static async Task<FragmentAnchor[]> Run(string mode,int sourceLength,FragmentAnchor[] anchors,FragmentDependency[] links,string folder,SignificanceSession session,CancellationToken token,IProgress<string>? progress){
        var aliases=anchors.Select((a,i)=>(a.Id,Alias:"n"+i)).ToDictionary(x=>x.Id,x=>x.Alias);var original=aliases.ToDictionary(x=>x.Value,x=>x.Key);
        var evidence=anchors.SelectMany(a=>a.Evidence).Distinct().Select((e,i)=>(e,id:"q"+i)).ToDictionary(x=>x.e,x=>x.id);
        string root=Path.Combine(folder,mode,"safe-fragments","meanings");var groups=anchors.Chunk(20).ToArray();int done=0;
        var projected=await ParallelWork.Map(groups,session.Parallelism,async batch=>{
            var result=await Resolve(batch,aliases[batch[0].Id]);progress?.Report($"Смысловой бюджет {mode}%: {Interlocked.Increment(ref done)}/{groups.Length}.");return result;
        },token);
        var choices=projected.SelectMany(x=>x).ToDictionary(c=>original[c.Id]);
        var result=anchors.Select(a=>a with{Text=choices[a.Id].Meaning,Core=choices[a.Id].Mode!="omit",Weight=choices[a.Id].Mode=="omit"?1:a.Weight,
            Requires=choices[a.Id].Requires.Select(id=>original[id]).Concat(links.Where(l=>l.From==a.Id).Select(l=>l.Requires)).Distinct().ToArray()}).ToArray();
        ResultStore.Write(Path.Combine(root,"projection-meanings.json"),new{Mode=mode,Original=anchors,Choices=choices.Values,Projected=result});return result;

        async Task<FragmentMeaningChoice[]> Resolve(FragmentAnchor[] batch,string key){
            var input=new{mode,sourceCharacters=sourceLength,targetCharacters=RetellingProtocol.Target(mode,sourceLength),
                index=anchors.Select(a=>new{id=aliases[a.Id],a.Text,a.Kind,a.Status}),
                targets=batch.Select(a=>new{id=aliases[a.Id],a.Text,a.Kind,a.Status,coreCandidate=a.Core,localRequires=a.Requires.Select(id=>aliases[id]),evidence=a.Evidence.Select(e=>new{id=evidence[e],e.Unit,e.Quote})})};
            var deps=new{Prompt,input};string path=Path.Combine(root,key+".json");
            if(Artifacts.TryRead<FragmentMeaningChoices>(path,deps,_=>true,out var saved))return saved.Choices;
            bool ValidRow(FragmentMeaningChoice c){
                var a=batch.SingleOrDefault(a=>aliases[a.Id]==c.Id);
                return a!=null&&(c.Mode is "keep" or "compact" or "support" or "omit")&&!string.IsNullOrWhiteSpace(c.Meaning)&&!string.IsNullOrWhiteSpace(c.Reason)&&c.Requires!=null&&c.Requires.All(id=>a.Requires.Any(r=>aliases[r]==id))&&c.Evidence is {Length:>0}&&c.Evidence.All(id=>a.Evidence.Any(e=>evidence[e]==id));
            }
            void Check(string raw){var rows=RetellingProtocol.Parse<FragmentMeaningChoices>(raw).Choices;
                if(rows.Length!=batch.Length||rows.Select(c=>c.Id).Distinct().Count()!=batch.Length||rows.Any(c=>!batch.Any(a=>aliases[a.Id]==c.Id)))throw new InvalidDataException("Смысловой бюджет: нужно ровно одно решение для каждого targets.id. Отсутствуют: "+string.Join(",",batch.Select(a=>aliases[a.Id]).Except(rows.Select(c=>c.Id)))+". Повторены: "+string.Join(",",rows.GroupBy(c=>c.Id).Where(g=>g.Count()>1).Select(g=>g.Key))+". Допустимые ID: "+string.Join(",",batch.Select(a=>aliases[a.Id])));
                foreach(var c in rows){var a=batch.Single(a=>aliases[a.Id]==c.Id);if(c.Mode is not ("keep" or "compact" or "support" or "omit")||string.IsNullOrWhiteSpace(c.Meaning)||string.IsNullOrWhiteSpace(c.Reason)||c.Requires.Any(id=>!a.Requires.Any(r=>aliases[r]==id))||c.Evidence.Length==0||c.Evidence.Any(id=>!a.Evidence.Any(e=>evidence[e]==id)))throw new InvalidDataException("Смысловой бюджет: неизвестная связь, исходное свидетельство или необоснованное решение для "+c.Id);}
            }
            try{
                string stage="fragment-project-"+mode+"-"+key;
                string raw=await session.Request(stage,Prompt,input);
                try{Check(raw);}catch(InvalidDataException){
                    // Keep independently valid decisions. Conflicting duplicates
                    // are unresolved; never guess which model answer was intended.
                    var rows=RetellingProtocol.Parse<FragmentMeaningChoices>(raw).Choices;
                    var accepted=rows.GroupBy(c=>c.Id).Where(g=>g.Count()==1&&ValidRow(g.First())).Select(g=>g.First()).ToArray();
                    if(accepted.Length>0){
                        var missing=batch.Where(a=>!accepted.Any(c=>c.Id==aliases[a.Id])).ToArray();
                        ResultStore.Write(Path.Combine(root,key+".partial.json"),new FragmentMeaningChoices(accepted));
                        var recovered=missing.Length==0?[]:await Resolve(missing,key+"-missing-"+SignificanceSession.Hash(missing.Select(a=>a.Id).ToArray())[..12]);
                        var byAlias=accepted.Concat(recovered).ToDictionary(c=>c.Id);
                        var complete=new FragmentMeaningChoices(batch.Select(a=>byAlias[aliases[a.Id]]).ToArray());
                        Check(System.Text.Json.JsonSerializer.Serialize(complete));Artifacts.Write(path,complete,deps);return complete.Choices;
                    }
                    raw=await FragmentRequests.Read(session,stage,Prompt,input,Check);
                }
                var reply=RetellingProtocol.Parse<FragmentMeaningChoices>(raw);Artifacts.Write(path,reply,deps);return reply.Choices;
            }catch(Exception e)when(SignificanceSession.Splittable(e)&&batch.Length>1){int middle=batch.Length/2;var left=await Resolve(batch[..middle],key+"a");var right=await Resolve(batch[middle..],key+"b");var merged=left.Concat(right).ToArray();Artifacts.Write(path,new FragmentMeaningChoices(merged),deps);return merged;}
        }
    }
}
