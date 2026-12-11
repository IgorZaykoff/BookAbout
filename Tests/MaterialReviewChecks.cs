// Содержательная правка проверяется на конкретном наборе свидетельств. Адресное исправление одного
// фрагмента должно сохранить остальной текст.

using System.Text.Json;
using BookForm;

internal static class MaterialReviewChecks
{
    internal static string ModelReply(JsonElement input,bool deny=false,bool problem=false)
    {
        var paragraphs=input.GetProperty("candidate").EnumerateArray().ToArray();
        var coverage=input.GetProperty("critical").EnumerateArray().Select(r=>{
            string id=r.GetProperty("Id").GetString()!;
            int index=Array.FindIndex(paragraphs,p=>p.GetProperty("Sources").EnumerateArray().Any(s=>s.GetString()==id));
            if(index<0)index=0;
            return new MaterialRetellingReview.Coverage(id,index+1,deny?"missing":"present",paragraphs[index].GetProperty("Text").GetString()!);
        }).ToArray();
        return JsonSerializer.Serialize(new MaterialRetellingReview.Reply(coverage,problem?[new(1,"error","Ключевой мотив искажён.")]:[]),new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
    }
    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string Raw(params string[] text)=>JsonSerializer.Serialize(new{paragraphs=text.Select(t=>new{text=t,sources=new[]{"s1"}})});
        NarrativeObligation[] important=[new("r1","cause","Герой отказался из страха.",[],[],1,"scene")];
        MaterialRetellingReview.Risk[] reasons=[new("r1","Меняет понимание мотива героя.")];
        Task<string> Reject(string k,string p,object input)=>throw new Exception("Unexpected model request: "+k);
        foreach(bool complete in new[]{true,false})await test("unsubstantiated_claim_requires_complete_citation_set_"+complete,async()=>{
            const string quote="Он закрыл дверь и ушёл.";
            var original=new{source=new[]{new{text=quote}},extractedClaimEvidence=new[]{new{Id="r1",Complete=complete,Quotes=new[]{quote}}}};
            Task<string> Review(string k,string p,object input)=>Task.FromResult(JsonSerializer.Serialize(new MaterialRetellingReview.Reply([new("r1",0,"unsubstantiated",quote)],[])));
            var draft=await MaterialRetellingReview.Check(Raw(quote),1,"test",original,important,reasons,["s1"],Review,default);
            assert(draft.Paragraphs.All(p=>p.IntegrityChecked)==complete,"Incomplete evidence accepted as source rejection");
            assert(draft.SourceRefutations.All(r=>r.Status=="unsubstantiated"),"Unsupported claim was presented as disproven");
        });
        await test("targeted_fragment_repair_preserves_other_prose_and_routes_responsibly",()=>{
            assert(AboutRepair.FragmentScope(3,[new(0,"error","Missing event"),new(2,"error","Wrong speaker")]).SequenceEqual(new[]{1,2,3}),"Whole-fragment omission was excluded from repair");
            assert(AboutRepair.FragmentScope(3,[new(2,"error","Wrong speaker")]).SequenceEqual(new[]{2}),"Local finding allowed unrelated edits");
            RetellingParagraph[] original=[new("Первый абзац.",["s1"]),new("Вопрос после неверной реплики.",["s2"])];
            var patched=AboutRepair.Apply(original,new([new(2,"неверной","нужной")]),[2],enforceAboutRange:false);
            assert(patched[0]==original[0]&&patched[1].Text=="Вопрос после нужной реплики.","Unflagged text changed");
            assert(StageModels.Classify(AboutRepair.FragmentPrompt)=="verification","Responsible correction routed incorrectly");
            try{AboutRepair.Apply(original,new([new(1,"Первый","Другой")]),[2],enforceAboutRange:false);throw new Exception("Unflagged edit accepted");}catch(InvalidDataException){}
            return Task.CompletedTask;
        });
        foreach(string proof in new[]{"original","invented","interpretation","candidate-error","missing"})await test("refuted_graph_claim_requires_original_proof_"+proof,async()=>{
            const string quote="Борис — отец Анны, а не её сын.";
            var original=new{source=new[]{new{text=proof=="interpretation"?"Они встретились вечером.":quote}},wholeBookUnderstanding=new{Summary=quote}};
            Task<string> Review(string k,string p,object input)=>Task.FromResult(JsonSerializer.Serialize(new MaterialRetellingReview.Reply(
                [new("r1",0,proof=="missing"?"missing":"refuted",proof=="invented"?"Иная выдуманная цитата.":quote)],
                proof=="candidate-error"?[new(1,"error","В пересказе повторено ошибочное родство.")]:[])));
            var draft=await MaterialRetellingReview.Check(Raw("Они встретились вечером."),1,"test",original,important,reasons,["s1"],Review,default);
            bool valid=proof=="original";
            assert(draft.Paragraphs.All(p=>p.IntegrityChecked)==valid,"Unproven refutation bypassed verification");
            assert(draft.Paragraphs.All(p=>p.Covered.Length==0),"Refuted claim counted as narrative coverage");
            var part=new RetellingPart("part","",100,draft.Paragraphs,draft.IntegrityIssues,true){IntegrityVerified=valid,SourceRefutations=draft.SourceRefutations};
            var result=new RetellingResult("v","b","f","50",200,100,1,1,false,[part],[],[],[]);
            var report=MaterialRetellingReview.Finish(result,important,Path.Combine(root,"refuted-"+proof));
            assert(report.Passed==valid&&report.ParagraphsChecked<=report.ParagraphsTotal,"Invalid aggregate refutation or inflated count");
        });
        foreach(bool corrupt in new[]{false,true})await test("material_scope_repair_"+(corrupt?"rejects_changed_verdict":"cached_once"),async()=>{
            string input=JsonSerializer.Serialize(new{critical=important});
            string good="{\"coverage\":[{\"id\":\"r1\",\"paragraph\":1,\"status\":\"uncertain\",\"quote\":\"Сохранённая цитата\"}],\"issues\":[{\"paragraph\":1,\"severity\":\"uncertain\",\"message\":\"Спорный смысл\"}]}";
            string raw=good.Replace("}],\"issues\"", "},{\"id\":\"secondary\",\"paragraph\":1,\"status\":\"present\",\"quote\":\"Дополнительная цитата\"}],\"issues\"");
            var model=new ScopeRepair(corrupt?good.Replace("uncertain","error"):good);
            string prefix=Path.Combine(root,"scope-"+corrupt,"saved");ResultStore.Text(prefix+".response.json",raw);
            for(int i=0;i<2;i++){
                try{var accepted=await JsonResponseRecovery.Read(raw,prefix,MaterialRetellingReview.Prompt,input,model,default);assert(!corrupt&&accepted==good,"Changed judgments accepted");}
                catch(InvalidDataException){assert(corrupt,"Valid scope correction rejected");}
            }
            assert(model.Calls==1&&File.ReadAllText(prefix+".response.json")==raw,"Scope repair repeated or original overwritten");
        });
        await test("distant_obligation_evidence_is_supplied_without_future_or_duplicate_source",()=>{
            string text="Earlier event. Current memory. Later revelation.";
            var citations=new Dictionary<string,KinshipCitation>{
                ["earlier"]=new("b",1,1,1,1,0,14,text[..14]),
                ["current"]=new("b",1,2,2,1,15,30,text[15..30]),
                ["future"]=new("b",1,3,3,1,31,text.Length,text[31..])};
            NarrativeObligation[] notes=[new("event","event","Earlier event recalled.",[],["earlier","current","future"],30,"")];
            var evidence=SignificanceRetelling.Evidence(text,notes,[new("slice",15,30,[])],citations);
            assert(evidence.Length==1&&evidence[0].Id=="event"&&evidence[0].Text==text[..14],"Earlier proof lost, current source duplicated or future leaked");
            assert(SignificanceRetelling.Evidence(text,[],[],citations).Length==0,"Unrelated evidence added");
            return Task.CompletedTask;
        });
        await test("volume_expansion_retries_only_changed_selection_contract_once",()=>{
            var part=new RetellingPart("p","",100,[],[],true){VolumePolicy=RetellingVolume.Policy};
            assert(!RetellingVolume.NeedsPass(part,false),"Unchanged input retried");
            assert(RetellingVolume.NeedsPass(part,true),"Conflicting selection could not be corrected");
            assert(!RetellingVolume.NeedsPass(part with{VolumeSelectionExpanded=true},true),"Expanded selection repeats indefinitely");
            assert(RetellingVolume.Guidance.Contains("NOT a prohibition"),"Selection exclusion conflict remains");
            return Task.CompletedTask;
        });
        await test("percentage_tolerance_is_relative_to_target",()=>{
            foreach(string mode in new[]{"25","50","75"}){
                int target=RetellingProtocol.Target(mode,40000),min=(int)(target*.85),max=(int)(target*1.15);
                assert(RetellingProtocol.InRange(mode,min,target)&&RetellingProtocol.InRange(mode,max,target),"Inclusive bounds rejected");
                assert(!RetellingProtocol.InRange(mode,min-1,target)&&!RetellingProtocol.InRange(mode,max+1,target),"Outside tolerance accepted");
            }
            assert(!RetellingProtocol.InRange("75",446257,983104),"Observed undershoot accepted");
            return Task.CompletedTask;
        });
        await test("routine_paragraphs_make_zero_requests",async()=>{
            var draft=await MaterialRetellingReview.Check(Raw("Они шли по улице.","Был вечер.","Зажглись фонари."),3,"routine",new{},[],[],["s1"],Reject,default);
            assert(draft.Paragraphs.All(p=>p.IntegrityChecked)&&draft.IntegrityIssues.Length==0,"Local validation failed");
            assert(draft.Paragraphs.All(p=>p.Covered.Length==0),"Local validation pretended to prove semantic coverage");
        });
        await test("empty_layout_row_needs_no_paid_repair_but_empty_prose_fails",async()=>{
            var d=await MaterialRetellingReview.Check(Raw("Он ушёл."," \n\t"),2,"empty-row",new{},[],[],["s1"],Reject,default);
            assert(d.Paragraphs.Length==1&&d.Paragraphs[0].Text=="Он ушёл.","Nonempty prose changed or blank row rejected");
            try{await MaterialRetellingReview.Check(Raw(" "),1,"empty",new{},[],[],["s1"],Reject,default);throw new Exception("Entirely empty response accepted");}catch(JsonException){}
        });
        await test("composition_count_is_advisory_without_losing_content_checks",async()=>{
            var d=await MaterialRetellingReview.Check(Raw("Целый фрагмент одним абзацем."),7,"merged",new{},[],[],["s1"],Reject,default);
            assert(d.Paragraphs.Length==1&&d.Paragraphs[0].IntegrityChecked,"Layout triggered a paid repair");
            var input=JsonSerializer.Serialize(new{paragraphCount=7,source=new[]{new{id="s1"}},obligations=Array.Empty<object>()});
            var shape=JsonSerializer.SerializeToElement(SignificanceProtocol.Schema(SignificanceProtocol.Edit,input));
            ModelJsonShape.Validate(JsonSerializer.SerializeToElement(new{paragraphs=new[]{new{text="Целый фрагмент.",sources=new[]{"s1"}}}}),shape);
            try{ModelJsonShape.Validate(JsonSerializer.SerializeToElement(new{paragraphs=new[]{new{text="Фрагмент.",sources=new[]{"unknown"}}}}),shape);throw new Exception("Invalid source accepted");}catch(JsonException){}
        });
        await test("material_uncertainty_receives_one_source_aware_correction",()=>{
            var issue=new RetellingIssue(1,"uncertain","Предположение выдано за установленное родство.");
            assert(MaterialRetellingReview.NeedsCorrection([issue]),"Material uncertainty never receives correction");
            var part=new RetellingPart("part","",1,[],[issue],true){ReviewPolicy=MaterialRetellingReview.Policy};
            var result=new RetellingResult("v","b","h","50",10,5,1,1,false,[part],[],[],[]);
            assert(MaterialRetellingReview.PendingCorrection(result),"Saved findings stranded");
            assert(!MaterialRetellingReview.PendingCorrection(result with{Parts=[part with{CorrectionPolicy=MaterialRetellingReview.CorrectionPolicy}]}),"Same failed correction repeats indefinitely");
            assert(!MaterialRetellingReview.NeedsCorrection([new(0,"length","Длина отличается")]),"Length triggers paid correction");
            assert(MaterialRetellingReview.Prompt.Contains("source-supported qualified meaning"),"False plan premise overrides original source");
            return Task.CompletedTask;
        });
        await test("whole_fragment_single_review_allows_moved_meaning",async()=>{
            int calls=0;
            var draft=await MaterialRetellingReview.Check(Raw("Ему предложили поехать.","Испугавшись, он ответил отказом."),2,"material",new{wholeBookOutline="Конфликт страха и долга."},important,reasons,["s1"],(key,prompt,input)=>{
                calls++;assert(key.EndsWith("-material-review")&&prompt==MaterialRetellingReview.Prompt,"Wrong review route");
                var doc=JsonSerializer.SerializeToElement(input);assert(doc.GetProperty("candidate").GetArrayLength()==2,"Fragment split into paragraph calls");
                return Task.FromResult(JsonSerializer.Serialize(new MaterialRetellingReview.Reply([new("r1",2,"present","Испугавшись, он ответил отказом.")],[])));
            },default);
            assert(calls==1&&draft.Paragraphs.All(p=>p.IntegrityChecked)&&draft.Paragraphs[1].Covered.Contains("r1"),"Synonym or moved meaning rejected");
        });
        await test("multiple_coverage_quotes_preserve_all_evidence_and_findings",async()=>{
            const string text="Он испугался. Он отказался.";
            MaterialRetellingReview.Coverage[] quotes=[new("r1",1,"present","Он испугался."),new("r1",1,"present","Он отказался.")];
            async Task<RetellingDraft> Check(MaterialRetellingReview.Coverage[] coverage,RetellingIssue[] issues)=>
                await MaterialRetellingReview.Check(Raw(text),1,"multi",new{},important,reasons,["s1"],(_,_,_)=>Task.FromResult(JsonSerializer.Serialize(new MaterialRetellingReview.Reply(coverage,issues))),default);
            var good=await Check(quotes,[]);
            assert(good.Paragraphs[0].IntegrityChecked&&good.Paragraphs[0].Covered.SequenceEqual(new[]{"r1"}),"Several valid quotes rejected or coverage duplicated");
            var issue=new RetellingIssue(1,"error","Искажено существенное обстоятельство.");
            assert(!(await Check(quotes,[issue])).Paragraphs[0].IntegrityChecked,"Duplicate evidence hid a material issue");
            foreach(var bad in new[]{new MaterialRetellingReview.Coverage("r1",1,"uncertain",""),new("r1",1,"present","Несуществующая цитата."),new("r1",2,"present",text)})
                assert(!(await Check([..quotes,bad],[])).Paragraphs[0].IntegrityChecked,"Conflicting or invalid evidence silently ignored");
            try{await Check([..quotes,new("unknown",1,"present",text)],[]);throw new Exception("Unknown ID accepted");}catch(JsonException){}
        });
        await test("material_contradiction_and_uncertainty_block_ready",async()=>{
            foreach(string severity in new[]{"error","uncertain"}){
                var d=await MaterialRetellingReview.Check(Raw("Он согласился."),1,"bad",new{},important,reasons,["s1"],(_,_,_)=>Task.FromResult(JsonSerializer.Serialize(new MaterialRetellingReview.Reply([new("r1",1,"contradicted","")],[new(1,severity,"Вместо отказа из страха показано согласие; меняется мотив.")]))),default);
                assert(!d.Paragraphs[0].IntegrityChecked&&d.IntegrityIssues.Length>0,"Material problem accepted");
            }
        });
        await test("source_and_missing_coverage_cannot_silently_pass",async()=>{
            var bad=await MaterialRetellingReview.Check(Raw("Текст."),1,"source",new{},[],[],["another"],Reject,default);
            assert(bad.IntegrityIssues.Length==1&&!bad.Paragraphs[0].IntegrityChecked,"Unknown source accepted");
            try{
                await MaterialRetellingReview.Check(Raw("Он отказался."),1,"coverage",new{},important,reasons,["s1"],(_,_,_)=>Task.FromResult("{\"coverage\":[],\"issues\":[]}"),default);
                throw new Exception("Omitted verdict accepted");
            }catch(JsonException){}
        });
        await test("risk_selection_uses_importance_and_relevant_dispute",()=>{
            NarrativeObligation[] local=[important[0],new("r2","setting","Цвет занавесок.",[],[],2,"scene")];
            var ratings=new Dictionary<string,SignificanceRating>{["r1"]=new("r1",7,"Существенный мотив",false,[]),["r2"]=new("r2",3,"Деталь",false,[])};
            var understanding=new EventUnderstandingReport("v","h",true,"",[],[new("q","identity","Кто говорит?","A","B","Меняется характер героя",["e1"],[])],[],[]);
            var selected=MaterialRetellingReview.Risks(local,ratings,understanding,["e1"]);
            assert(selected.Select(r=>r.Id).SequenceEqual(new[]{"r1","question:q"}),"Risk selection ignored significance or included routine detail");
            assert(MaterialRetellingReview.Risks([local[1]],ratings,understanding,["e2"]).Length==0,"Unrelated question caused a paid audit");return Task.CompletedTask;
        });
        await test("final_aggregates_policy_and_keeps_real_failures",()=>{
            var local=new RetellingPart("routine","",1,[new("Они шли.",["s1"]){IntegrityChecked=true}],[],true){IntegrityVerified=true,ReviewPolicy=MaterialRetellingReview.Policy};
            var saved=new RetellingPart("saved","",1,[new("Он отказался из страха.",["s1"]){IntegrityChecked=true,Covered=["r1"]}],[],true){IntegrityVerified=true};
            var r=new RetellingResult("v","b","h","50",100,50,2,2,false,[local,saved],[],[],[]){IntegrityPolicy=MaterialRetellingReview.Policy};
            var report=MaterialRetellingReview.Finish(r,important,Path.Combine(root,"material-final"));
            assert(report.Passed&&report.Complete&&report.ParagraphsChecked==1&&report.ParagraphsTotal==2,"Local checks misrepresented as semantic checks");
            assert(!MaterialRetellingReview.Finish(r with{Parts=[local,saved with{Issues=[new(1,"error","Wrong motive")]}]},important,Path.Combine(root,"material-bad")).Passed,"Old issue silently discarded");
            assert(!MaterialRetellingReview.Finish(r with{Completed=1},important,Path.Combine(root,"material-partial")).Complete,"Partial text became ready");return Task.CompletedTask;
        });
        await test("material_schema_routes_through_shared_recovery",()=>{
            var schema=JsonSerializer.SerializeToElement(StoryProtocol.Schema(MaterialRetellingReview.Prompt,JsonSerializer.Serialize(new{critical=important})));
            assert(schema.GetProperty("properties").TryGetProperty("coverage",out _)&&schema.GetProperty("properties").TryGetProperty("issues",out _),"Wrong response schema");return Task.CompletedTask;
        });
        await test("cancelled_material_review_sends_nothing",async()=>{
            using var stop=new CancellationTokenSource();stop.Cancel();
            try{await MaterialRetellingReview.Check(Raw("Текст."),1,"cancel",new{},important,reasons,["s1"],Reject,stop.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
        });
        await test("plan_percentage_path_resumes_and_reuses_all_ready_stages",async()=>{
            string text="Анна предупредила Бориса об опасности. Борис отвёл детей на холм.\nПозднее они вернулись к дому. Исход оставался неизвестен.\n";
            var structure=BookStructure.FromText(text);var book=new BookDocument("fixture.txt","Проверка","Тест",text,"",structure.Paragraphs,structure.Boundaries);
            TextChunk[] chunks=[new(1,0,text.Length,text.Length,"test",null,text,[])];
            var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"test","Fixture","fake",KinshipAnalysis.ChunkHash(chunks),1,1,true,[],[],[]){ImportanceFinal=true};
            var work=StoryText.Plan(book,chunks)[0];
            BookEvent[] nodes=[new("e2","Спасение","Борис отвёл детей на холм.","actual","",[],[new("current","",EventEvidence.Get(book,chunks,work,[work.Lines[0].Sentence],"test"))])];
            var graph=new EventGraph(EventProtocol.Version,people.BookId,EventAnalysis.Fingerprint(people),people.ChunkHash,1,1,true,nodes,[],nodes,[],[],[],[],[]);
                // Fragment v2 has its own real contract/cache tests in FragmentChecks.
                string data=Path.Combine(root,"material-plan");
                var planModel=new Fake();
                Task<RetellingResult> Run(string mode,CancellationToken ct=default,Action<RetellingResult>? update=null)=>RetellingAnalysis.Run(book,chunks,data,people,graph,"Fixture","fake",mode,planModel,null,update,ct);
                using var stop=new CancellationTokenSource();
                try{await Run("50",stop.Token,r=>{if(r.Completed>0)stop.Cancel();});throw new Exception("Expected cancellation");}catch(OperationCanceledException){}
                int written=planModel.Writes;
                var resumed=await Run("50");
                assert(resumed.Complete&&resumed.Integrity?.Passed==true&&resumed.IntegrityPolicy==MaterialRetellingReview.Policy,"Resume failed");
                assert(planModel.Writes==written,"Ready text regenerated");
                int prepared=planModel.Preparations;
                foreach(var mode in new[]{"25","75"})assert((await Run(mode)).Complete,"Next percentage incomplete");
                assert(planModel.Preparations==prepared,"Preparation repeated across modes");
                planModel.Reject=true;
                assert((await Run("50")).Text==resumed.Text,"Completed cached result changed");
        });
    }
    sealed class ScopeRepair(string reply):IKinshipModel
    {
        public int Calls;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(500);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){Calls++;return Task.FromResult(reply);}
    }
}
