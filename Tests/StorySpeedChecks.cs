// Имитирует параллельное извлечение и отмену после предварительной выборки. При воспроизведении
// проверяет порядок и повторное использование уже полученных ответов.

using BookForm;
using System.Text.Json;

static class StorySpeedChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        var dictionary=KinshipDictionary.LoadDefault();
        string[] parts=["Анна вошла в дом.\n","Анна зажгла свет.\n","Анна открыла окно.\n","Анна села за стол.\n"];
        string text=string.Concat(parts);var structure=BookStructure.FromText(text);
        var book=new BookDocument("speed.txt","Fixture","Test",text,"",structure.Paragraphs,structure.Boundaries);
        int end=0;var chunks=parts.Select((p,i)=>{int start=end;end+=p.Length;return new TextChunk(i+1,start,end,end,"test",null,p,[]);}).ToArray();
        var plan=StoryText.Plan(book,chunks);
        var empty=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),dictionary.Hash,"Fixture","fake",KinshipAnalysis.ChunkHash(chunks),0,4,false,[],[],[]);
        await test("characters_parallel_order_reconciliation_and_cached_replay",async()=>{
            string path=Path.Combine(root,"parallel-characters");var fake=new Model();
            var graph=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(graph.Complete&&graph.Characters.Length==1&&graph.Characters[0].Mentions.Length==4,"Parallel local IDs were not reconciled");
            assert(fake.Peak==4&&fake.Extractions==4,"Main extraction did not use four workers");
            string folder=KinshipAnalysis.Folder(path,dictionary,"Fixture","fake");
            var journal=new StoryJournal(folder);
            assert(journal.Events.Where(e=>e.Main!=null).Select(e=>e.Main!.Work.Key).SequenceEqual(plan.Select(w=>w.Key)),"Out-of-order commit");
            fake.Reject=true;
            var replay=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(JsonSerializer.Serialize(graph)==JsonSerializer.Serialize(replay),"Replay differs from original ordered graph");
        });
        await test("characters_cancel_after_prefetch_resumes_paid_responses",async()=>{
            string path=Path.Combine(root,"parallel-characters-cancel");using var stop=new CancellationTokenSource();
            var fake=new Model{CancelReview=stop};
            try{await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,stop.Token);throw new Exception("Cancellation ignored");}
            catch(OperationCanceledException){}
            assert(fake.Extractions==4,"Window was not fully persisted before review");
            fake.CancelReview=null;
            var graph=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(graph.Complete&&graph.Characters.Length==1&&fake.Extractions==4,"Resume regenerated paid extraction or lost identities");
        });
        await test("identity_review_requires_new_evidence_not_chunk_repetition",()=>{
            var cite=new KinshipCitation(empty.BookId,1,1,1,1,0,4,"Анна");
            var people=new[]{new KinshipCharacter("p1","Анна","female",[cite]),new KinshipCharacter("p2","Анна","female",[cite])};
            var decision=new IdentityDecision("old","p1","p2","uncertain","Недостаточно",[cite],1,1){Outcome="uncertain"};
            var before=empty with{Characters=people,IdentityDecisions=[decision]};
            assert(StoryReviewCandidates.Discover(before,before).Length==0,"Historical ambiguity rescheduled");
            var repeated=decision with{Id="another",Explanation="Иная формулировка"};
            assert(StoryReviewCandidates.Discover(before,before with{IdentityDecisions=[decision,repeated]}).Length==0,"Same evidence charged twice");
            var fresh=decision with{Id="fresh",Evidence=[cite with{Start=5,End=9}]};
            assert(StoryReviewCandidates.Discover(before,before with{IdentityDecisions=[decision,fresh]}).Length==1,"New evidence ignored");
            var distinct=before with{IdentityDecisions=[decision with{Decision="different",Outcome="different"}]};
            assert(StoryReviewCandidates.Select(distinct,[new("p1","p2"),new("p2","p1")]).Length==0,"Cited distinction rechecked");
            return Task.CompletedTask;
        });
        await test("rescheduled_legacy_review_failure_keeps_graph_incomplete",async()=>{
            string path=Path.Combine(root,"legacy-review-deferred");using var stop=new CancellationTokenSource();var fake=new Model{CancelReview=stop};
            try{await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,stop.Token);}catch(OperationCanceledException){}
            fake.CancelReview=null;fake.DeferReviewSentence=plan[1].Lines[0].Sentence;
            var graph=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(!graph.Complete,"Superseded marker hid a relevant failed review");
            fake.DeferReviewSentence=0;
            graph=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(graph.Complete&&fake.Extractions==4,"Deferred review did not resume from cache");
        });
        await test("legacy_paid_identity_response_is_reused_after_scheduler_change",async()=>{
            string path=Path.Combine(root,"legacy-paid-identity");using var stop=new CancellationTokenSource();
            var fake=new Model{CancelReview=stop};
            try{await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,stop.Token);}catch(OperationCanceledException){}
            string folder=KinshipAnalysis.Folder(path,dictionary,"Fixture","fake");
            string state=Directory.GetFiles(Path.Combine(folder,"jobs"),"*.request-state.json").Single();
            var prepared=ResultStore.Read<StoryReviewPreparation>(state);
            string key=Path.GetFileName(state)[..^".request-state.json".Length];
            var delta=new StoryDelta([],[],prepared.Pairs.Select(p=>new StoryIdentity(p.Left,p.Right,"same","Тот же персонаж",[prepared.Work.Lines[0].Sentence])).ToArray());
            string response=Path.Combine(folder,key+"-"+ResultStore.Hash(prepared.System+"\n"+prepared.Input)[..12]+".response.json");
            ResultStore.Text(response,JsonSerializer.Serialize(delta));
            fake.CancelReview=null;fake.ForbiddenReviewSentence=prepared.Work.Lines[0].Sentence;
            var graph=await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fake",fake,null,null,default);
            assert(graph.Complete&&graph.Characters.Length==1&&fake.Extractions==4,"Legacy paid response was lost or replayed incorrectly");
        });
        await test("gpt_full_dictionary_and_passage_fit_without_character_estimate",async()=>{
            using var http=new HttpClient();using var model=new KinshipModel(http,"GPT API","gpt-6-luna","fixture");
            string system=StoryProtocol.Instructions+dictionary.Prompt;
            string input=JsonSerializer.Serialize(new{known=Array.Empty<object>(),current=new[]{new{sentence=1,text=string.Concat(Enumerable.Repeat("Анна встретила Бориса возле дома. ",150))}},context=Array.Empty<object>(),blocks=Array.Empty<object>()},new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
            int count=await model.CountAsync(system,input,default);
            int old=(int)Math.Ceiling((KinshipModel.CloudInstructions(system,input).Length+input.Length)/1.8)+64;
            assert(count<StoryProtocol.InputLimit&&old>StoryProtocol.InputLimit,"Full passage still spuriously split");
            assert(await model.CountAsync(system,input,default)==count,"Token count unstable");
            ResultStore.Write(Path.Combine(root,"token-budget-comparison.json"),new{OldEstimate=old,LocalTokens=count,Limit=StoryProtocol.InputLimit,DictionaryTerms=dictionary.Terms.Count,PassageCharacters=150*"Анна встретила Бориса возле дома. ".Length});
        });
    }

    sealed class Model:IKinshipModel
    {
        public int Parallelism=>4;
        public int Extractions,Peak;
        int active;
        public bool Reject;
        public int ForbiddenReviewSentence;
        public int DeferReviewSentence;
        public CancellationTokenSource? CancelReview;
        readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public async Task<string> ExtractAsync(string system,string input,CancellationToken token)
        {
            if(Reject)throw new Exception("Cached run made a model call");
            using var doc=JsonDocument.Parse(input);var d=doc.RootElement;
            if(system==StoryFactReview.Instructions){
                // This fixture contains one named protagonist in four contiguous actions.
                // The separate review is mocked too; production must not bypass it.
                return JsonSerializer.Serialize(new StoryFactReviewReply(d.GetProperty("claims").EnumerateArray().Select(c=>new StoryFactVerdict(c.GetProperty("Id").GetString()!,"supported","Один персонаж в последовательных действиях",[d.GetProperty("source")[0].GetProperty("Sentence").GetInt32()])).ToArray()));
            }
            if(system.StartsWith("STORY_DELTA_V5",StringComparison.Ordinal)){
                int now=Interlocked.Increment(ref active);int old;
                do{old=Peak;if(now<=old)break;}while(Interlocked.CompareExchange(ref Peak,now,old)!=old);
                if(Interlocked.Increment(ref Extractions)==4)ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
                int sentence=d.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                await Task.Delay((5-sentence)*10,token);Interlocked.Decrement(ref active);
                return JsonSerializer.Serialize(new StoryDelta([new("n1","Анна","female","героиня","central","Действует",[sentence],[])],[],[]));
            }
            if(system==StoryProtocol.IdentityInstructions){
                if(CancelReview is {} stop){stop.Cancel();token.ThrowIfCancellationRequested();}
                int sentence=d.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                if(sentence==ForbiddenReviewSentence)throw new Exception("Regenerated an already paid identity response");
                if(sentence==DeferReviewSentence)throw new IOException("Synthetic temporary failure");
                return JsonSerializer.Serialize(new StoryDelta([],[],d.GetProperty("pairs").EnumerateArray().Select(p=>new StoryIdentity(p.GetProperty("Left").GetString()!,p.GetProperty("Right").GetString()!,"same","Тот же персонаж",[sentence])).ToArray()));
            }
            if(system==StoryProtocol.ImportanceInstructions){
                var ids=d.GetProperty("characters").EnumerateArray().Select(p=>p.GetProperty("card").GetProperty("Id").GetString()!).ToArray();
                return JsonSerializer.Serialize(new ImportanceReply(ids.Select(id=>new ImportanceChoice(id,"main","Действует")).ToArray()));
            }
            throw new Exception("Unexpected protocol: "+system[..Math.Min(40,system.Length)]);
        }
    }
}
