// Для разных процентов проверяет размеры частей и повторное использование подготовки. При продолжении
// сохраняются уже обработанные правки и переходы.

using System.Text.Json;
using BookForm;

internal static class PlanVolumeChecks
{
    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string[] fragments=Enumerable.Range(0,3).Select(i=>string.Concat(Enumerable.Repeat($"Герой {i} вспоминал дорогу и своё обещание вернуться. ",15))+"\n").ToArray();
        string text=string.Concat(fragments);var structure=BookStructure.FromText(text);
        var book=new BookDocument("synthetic-plan.txt","Проверка плана","Тест",text,"",structure.Paragraphs,structure.Boundaries);
        int at=0;var chunks=fragments.Select((f,i)=>{int start=at;at+=f.Length;return new TextChunk(i+1,start,at,at,"fixture",null,f,[]);}).ToArray();
        var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"fixture","Fixture","fake",KinshipAnalysis.ChunkHash(chunks),3,3,true,[],[],[]){ImportanceFinal=true};
        var graph=new EventGraph(EventProtocol.Version,people.BookId,EventAnalysis.Fingerprint(people),people.ChunkHash,3,3,true,[],[],[],[],[],[],[],[]);
        string Folder(string name)=>RetellingAnalysis.Folder(Path.Combine(root,name),people,graph,"Fixture","fake");
        Task<RetellingResult> RunCase(string name,string mode,Model model,CancellationToken token=default,Action<RetellingResult>? update=null)=>RetellingAnalysis.Run(book,chunks,Path.Combine(root,name),people,graph,"Fixture","fake",mode,model,null,update,token);
        Dictionary<string,string> Preparation(string name)=>Directory.GetFiles(Path.Combine(Folder(name),"preparation"),"*.json").ToDictionary(p=>p,p=>ResultStore.Hash(File.ReadAllText(p)));
        void Unchanged(Dictionary<string,string> files)=>assert(files.All(p=>p.Value==ResultStore.Hash(File.ReadAllText(p.Key))),"Saved preparation changed");
        async Task<RetellingResult> Seed(string name,double factor)
        {
            var r=await RunCase(name,"50",new Model());
            var changed=r.Parts.Select(p=>p with{Paragraphs=p.Paragraphs.Select(q=>q with{Text=Model.Prose((int)(p.Target*factor))}).ToArray(),PredecessorHash=null,VolumePolicy=""}).ToArray();
            foreach(var part in changed)ResultStore.Write(Path.Combine(Folder(name),"50","parts",part.Key+".json"),part);
            r=r with{Parts=changed,Complete=true};ResultStore.Write(Path.Combine(Folder(name),"50","result.json"),r);return r;
        }
        await test("plan_v2_schema_has_one_version_and_advisory_layout",()=>{
            string input=JsonSerializer.Serialize(new{paragraphCount=7,source=new[]{new{id="r1"}}});
            foreach(var prompt in new[]{RetellingProtocol.Write,RetellingProtocol.Repair}){
                var schema=JsonSerializer.SerializeToElement(RetellingProtocol.Schema(prompt,input));
                var required=schema.GetProperty("properties").GetProperty("paragraphs").GetProperty("items").GetProperty("required").EnumerateArray().Select(x=>x.GetString()).ToArray();
                assert(required.SequenceEqual(new[]{"text","sources"}),"Unused alternatives still requested");
                ModelJsonShape.Validate(JsonSerializer.SerializeToElement(new{paragraphs=new[]{new{text="Один текст.",sources=new[]{"r1"}}}}),schema);
            }
            var old=JsonSerializer.SerializeToElement(RetellingProtocol.Schema(RetellingProtocol.LegacyWrite,input));
            assert(old.ToString().Contains("compact")&&old.ToString().Contains("expanded"),"Legacy response contract lost");
            return Task.CompletedTask;
        });
        await test("plan_all_percentages_fit_without_volume_calls_and_reuse_preparation",async()=>{
            var model=new Model();foreach(string mode in new[]{"25","50","75"}){
                var r=await RunCase("modes",mode,model);assert(r.Complete&&RetellingProtocol.InRange(mode,r.Actual,r.Target),"Not ready: "+mode);
                assert(r.Integrity is {Complete:true,Passed:true}&&r.Completed==r.Total&&r.Parts.All(p=>p.IntegrityVerified),"Integrity missing");
                int calls=model.Calls;model.Reject=true;await RunCase("modes",mode,model);model.Reject=false;assert(calls==model.Calls,"Completed replay made requests");
            }
            assert(model.Prepares==3&&model.Volumes==0&&model.Writes==9,"Extra generation/preparation");
        });
        await test("plan_ui_does_not_mark_legacy_out_of_range_result_ready",async()=>{
            var r=await RunCase("modes","50",new Model{Reject=true});
            var ready=typeof(BookSettingsForm).GetMethod("RetellingReady",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
            assert((bool)ready.Invoke(null,[r])!,"Valid result not ready");
            var invalid=r with{Target=r.Actual*2};assert(!(bool)ready.Invoke(null,[invalid])!,"Legacy Complete bypassed volume gate");
        });
        foreach(double factor in new[]{.6,1.4})await test("plan_saved_volume_"+factor+"_corrected_and_stops_when_whole_fits",async()=>{
            string name="saved-"+factor;var old=await Seed(name,factor);var prep=Preparation(name);var model=new Model{ForbidWrite=true};
            var r=await RunCase(name,"50",model);
            assert(r.Complete&&RetellingProtocol.InRange("50",r.Actual,r.Target),"Correction did not reach tolerance");
            assert(model.Volumes==2&&model.Writes==0&&model.Prepares==0,"Did not stop within tolerance or regenerated ready stages");
            assert(r.Parts.Last().Paragraphs[0].Text==old.Parts.Last().Paragraphs[0].Text,"Unneeded part edited");Unchanged(prep);
            assert(Directory.GetFiles(Path.Combine(Folder(name),"50","revisions"),"result-*.json").Length>0,"Old result not archived");
            model.Reject=true;await RunCase(name,"50",model);
        });
        foreach(bool badMeaning in new[]{false,true})await test("plan_failed_volume_preserves_text_and_never_repeats_"+badMeaning,async()=>{
            string name="failed-"+badMeaning;var old=await Seed(name,.5);var model=new Model{ForbidWrite=true,FailVolume=!badMeaning,BadVolumeMeaning=badMeaning};
            var r=await RunCase(name,"50",model);
            assert(!r.Complete&&r.Text==old.Text&&r.Integrity?.Passed==true,"Invalid correction accepted or original lost");
            assert(r.Warnings.Any(w=>w.StartsWith("Объём вне допуска:"))&&model.Volumes==3,"Failure not explicit or bounded");
            int calls=model.Calls;model.Reject=true;var again=await RunCase(name,"50",model);assert(!again.Complete&&model.Calls==calls,"Same failed volume retried");
        });
        await test("plan_volume_cancel_resume_reuses_corrected_part",async()=>{
            await Seed("cancel",.5);var model=new Model{ForbidWrite=true};using var cts=new CancellationTokenSource();
            try{await RunCase("cancel","50",model,cts.Token,r=>{if(r.Parts.Any(p=>p.VolumePolicy==RetellingVolume.PlanPolicy))cts.Cancel();});throw new Exception("Cancellation ignored");}catch(OperationCanceledException)when(cts.IsCancellationRequested){}
            assert(model.Volumes==1,"Unexpected work after cancellation");var r=await RunCase("cancel","50",model);
            assert(r.Complete&&model.Volumes==3&&model.Writes==0&&model.Prepares==0,"Resume repeated a completed edit");
        });
        await test("plan_changed_predecessor_checks_only_affected_transition",async()=>{
            const string name="changed-transition";var initial=await RunCase(name,"50",new Model());
            string folder=Folder(name);var first=initial.Parts[0];
            first=first with{Paragraphs=first.Paragraphs.Select(q=>q with{Text="ж"+q.Text[1..]}).ToArray()};
            ResultStore.Write(Path.Combine(folder,"50","parts",first.Key+".json"),first);
            ResultStore.Write(Path.Combine(folder,"50","result.json"),initial with{Complete=false,Integrity=null});
            var model=new Model{ForbidWrite=true};var restored=await RunCase(name,"50",model);
            assert(restored.Complete&&model.TransitionReviews==1&&model.Writes==0&&model.Volumes==0,"Changed seam was missed or unrelated text regenerated");
            model.Reject=true;await RunCase(name,"50",model);
        });
        await test("plan_legacy_paid_write_response_replays_without_new_requests",async()=>{
            const string name="legacy-response";var model=new Model();var expected=await RunCase(name,"25",model);string folder=Folder(name);
            foreach(string request in Directory.GetFiles(Path.Combine(folder,"requests"),"25-write-*.request.json")){
                var d=JsonDocument.Parse(File.ReadAllText(request)).RootElement;string input=d.GetProperty("Input").GetString()!;
                string prefix=request[..^".request.json".Length];var response=JsonDocument.Parse(File.ReadAllText(prefix+".response.json")).RootElement;
                var rows=response.GetProperty("paragraphs").EnumerateArray().Select(p=>new{text=p.GetProperty("text").GetString(),compact=p.GetProperty("text").GetString(),expanded=p.GetProperty("text").GetString(),sources=p.GetProperty("sources").EnumerateArray().Select(s=>s.GetString()).ToArray()}).ToArray();
                string stage=Path.GetFileName(prefix)[..^17];string old=Path.Combine(folder,"requests",stage+"-"+ResultStore.Hash(RetellingProtocol.LegacyWrite+"\n"+input)[..16]+".response.json");
                ResultStore.Write(old,new{paragraphs=rows});File.Delete(prefix+".response.json");
            }
            foreach(string part in Directory.GetFiles(Path.Combine(folder,"25","parts"),"*.json"))File.Delete(part);
            File.Delete(Path.Combine(folder,"25","result.json"));model.Reject=true;
            var actual=await RunCase(name,"25",model);assert(actual.Complete&&actual.Text==expected.Text,"Legacy cache could not be reused");
        });
    }
    sealed class Model:IKinshipModel
    {
        public int Calls,Prepares,Writes,Volumes,TransitionReviews;public bool Reject,ForbidWrite,FailVolume,BadVolumeMeaning;bool volumeCandidate;
        static string Out(object value)=>JsonSerializer.Serialize(value,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
        internal static string Prose(int length)=>new string('я',Math.Max(1,length-1))+"."; // Synthetic lengths; never a real book result.
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(1000);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();if(Reject)throw new Exception("Unexpected request on replay");Calls++;var d=JsonDocument.Parse(input).RootElement;
            if(system==RetellingProtocol.Prepare){if(ForbidWrite)throw new Exception("Preparation repeated");Prepares++;var lines=d.GetProperty("current").EnumerateArray().ToArray();return Task.FromResult(Out(new RetellingCardReply("Дорога","",[new("f1","Герой помнил обещание.",25,"motive",[],lines.Select(x=>x.GetProperty("sentence").GetInt32()).ToArray())])));}
            if(system==PlanCoverage.Prompt)return Task.FromResult(Out(new PlanCoverageReply([],[],[])));
            if(system==MaterialRetellingReview.Prompt||system==PlanCoverage.ReviewPrompt){if(d.GetProperty("riskReasons").EnumerateArray().Any(r=>r.GetProperty("Id").GetString()=="transition"))TransitionReviews++;bool bad=volumeCandidate&&BadVolumeMeaning;volumeCandidate=false;return Task.FromResult(MaterialReviewChecks.ModelReply(d,problem:bad));}
            if(system==RetellingProtocol.Write||system==PlanCoverage.WritePrompt){if(ForbidWrite)throw new Exception("Ready prose regenerated");Writes++;volumeCandidate=false;}
            else if(system.StartsWith(RetellingProtocol.Repair)&&d.TryGetProperty("volume",out _)){Volumes++;volumeCandidate=true;}
            else throw new Exception("Unexpected protocol: "+system.Split('\n')[0]);
            int target=d.GetProperty("outputTarget").GetInt32();var original=d.TryGetProperty("original",out var o)?o:d;
            string[] ids=original.GetProperty("source").EnumerateArray().Take(1).Select(x=>x.GetProperty("id").GetString()!).ToArray();
            return Task.FromResult(Out(new{paragraphs=new[]{new{text=Prose(volumeCandidate&&FailVolume?(int)(target*.4):target),sources=ids}}}));
        }
    }
}
