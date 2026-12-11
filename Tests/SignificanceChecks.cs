// Проверяет художественный отбор с учётом псевдонимов и отношений. Обзор должен сохранить контекст
// цитат при сборке материала из разных частей книги.

using BookForm;
using System.Text.Json;

static class SignificanceChecks
{
    public static async Task Run(string root,BookDocument book,TextChunk[] chunks,KinshipGraph people,EventGraph graph,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        await test("overview_identity_context_uses_aliases_and_cited_relations",()=>{
            var citation=new KinshipCitation("book",1,1,1,1,0,30,"Александр был другом Бориса.");
            var source=people with{Characters=[new("a","Александр","male",[citation]){Aliases=["Саша"]},new("b","Борис","male",[citation]),new("c","Виктор","male",[citation])],Relations=[new("ab","a","b","friend","друг","explicit","","",[citation]),new("bc","b","c","friend","друг","explicit","","",[citation])]};
            var context=SignificanceAbout.IdentityContext(["Саша встречает Бориса."],source);
            assert(context.Length==1&&context[0].Text=="Александр — друг — Борис"&&context[0].Evidence==citation.Quote&&context[0].Sources.SequenceEqual(new[]{"s:1:0:30"}),"Aliases failed or identity lost its original evidence");
            assert(SignificanceAbout.IdentityContext(["Саша встречает Бориса."],source with{Relations=[source.Relations[0] with{Status="ambiguous"}]}).Length==0,"Ambiguous relation became established identity");return Task.CompletedTask;
        });
        await test("whole_overview_audit_keeps_adjacent_source_sentences",async()=>{
            var citations=new[]{new KinshipCitation("book",1,7,10,1,0,30,"Он помнил просьбу покойной матери. "),new KinshipCitation("book",1,7,11,2,30,60,"Он поблагодарил отца за квартиру.")};
            var p=new RetellingParagraph("Он поблагодарил отца за квартиру.",["r"]){IntegrityChecked=true};
            var r=new RetellingResult("v","book","hash","about",10000,5500,1,1,false,[new("whole","whole",5500,[p],[],true){IntegrityVerified=true}],[new("r","Request",["s:10:0:30","s:11:30:60"])],citations,[]);
            await RetellingFinalAudit.Run(r,[],Path.Combine(root,"whole-paragraph-evidence"),(_,_,input)=>{
                using var d=JsonDocument.Parse(SignificanceSession.Serialize(input));var evidence=d.RootElement.GetProperty("sourceEvidence").EnumerateArray().Select(e=>e.GetProperty("text").GetString()!).ToArray();
                assert(evidence.Any(t=>t.Contains("просьбу покойной матери")&&t.Contains("поблагодарил отца")),"Source premise separated from its consequence");
                return Task.FromResult(JsonSerializer.Serialize(new CoherenceReply("Verified",[])));
            },default,null);return;
        });
        await test("audit_quote_allows_inflections_but_preserves_identity_order_and_negation",()=>{
            assert(RetellingVariantGate.Supports("История Бориса, знакомого Анны, закончилась.","история Борис, знакомого Анны"),"Inflection rejected");
            assert(!RetellingVariantGate.Supports("История Бориса закончилась.","История Борина закончилась"),"Different person accepted");
            assert(!RetellingVariantGate.Supports("Он не вернулся домой.","Он вернулся домой"),"Negation lost");
            assert(!RetellingVariantGate.Supports("Борис помог Анне.","Анна помогла Борису"),"Direction reversed");return Task.CompletedTask;
        });
        await test("about_requires_range_and_passed_audit_not_just_finished_checks",()=>{
            var part=new RetellingPart("whole","Whole",5500,[new(new string('x',5500),["n1"])],[],true){IntegrityVerified=true};
            var r=new RetellingResult("test","book","hash","about",200000,5500,1,1,false,[part],[],[],[]){Integrity=new(true,true,1,1,[],[],[])};
            assert(SignificanceAbout.Ready(r),"Valid about rejected");
            assert(!SignificanceAbout.NeedsVerification(r,SignificanceAbout.VerificationVersion),"Completed verification repeated");
            assert(SignificanceAbout.NeedsVerification(r with{Integrity=r.Integrity with{Complete=false,Passed=false}},SignificanceAbout.VerificationVersion),"Interrupted verification stranded behind current version stamp");
            assert(SignificanceAbout.NeedsVerification(r,null),"Old verifier result reused");
            assert(!SignificanceAbout.NeedsVerification(r with{Integrity=r.Integrity with{Passed=false}},SignificanceAbout.VerificationVersion),"Completed negative verdict automatically retried");
            assert(!SignificanceAbout.Ready(r with{Integrity=r.Integrity with{Passed=false}}),"Failed completed audit accepted");
            assert(!SignificanceAbout.Ready(r with{Parts=[part with{Paragraphs=[new(new string('x',15716),["n1"])]}]}),"Overlong overview accepted");
            try{SignificanceAbout.ValidatePlan(new([new("p1","Core",["unknown"],9,"Reason")],[]),["n1"]);throw new Exception("Unknown plan evidence accepted");}catch(JsonException){}
            return Task.CompletedTask;
        });
        await test("retelling_evidence_reads_numbers_and_source_ids_without_guessing",()=>{
            var work=StoryText.Plan(book,chunks)[0];var first=work.Lines[0];var second=work.Lines[1];
            string Reply(params object[] evidence)=>JsonSerializer.Serialize(new{title="Test",synopsis="Test",facts=new[]{new{id="f1",text="Test",kind="plot",level=25,events=Array.Empty<string>(),evidence}}});
            var reply=RetellingProtocol.ParseCard(Reply(first.Sentence,"s:"+second.Sentence,RetellingProtocol.SourceId(first),second.Sentence.ToString(),"s"+first.Sentence,$"s:{second.Sentence}:99999:999999"),work);
            assert(reply.Facts[0].Evidence.SequenceEqual(new[]{first.Sentence,second.Sentence,first.Sentence,second.Sentence,first.Sentence,second.Sentence})&&reply.ReferenceWarnings.Length==1,"Global sentence identity lost or model offsets trusted");
            foreach(object invalid in new object[]{"e:1","s:999999:0:1","paragraph one","1.5",new{sentence="unknown"}}){
                var checkedReply=RetellingProtocol.ParseCard(Reply(first.Sentence,invalid),work);
                assert(checkedReply.Facts[0].Evidence.SequenceEqual(new[]{first.Sentence})&&checkedReply.ReferenceWarnings.Length>0,"One bad reference discarded a supported fact or invented an address");
            }
            return Task.CompletedTask;
        });
        await test("scene_separator_is_saved_without_model_or_source_loss",async()=>{
            const string text="* * *\n";var structure=BookStructure.FromText(text);var source=new BookDocument("separator.txt","Test","Test",text,"",structure.Paragraphs,structure.Boundaries);
            TextChunk[] pieces=[new(1,0,text.Length,text.Length,"scene",null,text,[])];var work=StoryText.Plan(source,pieces)[0];
            var rejectedModel=new Fake{Reject=true};string folder=Path.Combine(root,"separator");
            var cards=await SignificancePreparation.Load(source,pieces,folder,folder,people,graph,"Fixture","fake",LogicalBlocks.Build(source),new SignificanceSession(folder,rejectedModel,default),null,default);
            assert(cards.Length==1&&cards[0].Facts.Length==0,"Separator became a narrative fact");
            assert(rejectedModel.Calls==0&&string.Concat(cards[0].Work.Lines.Select(l=>l.Text))==text&&File.Exists(Path.Combine(folder,"preparation",work.Key+".json")),"Separator lost or sent to model");
            assert(RetellingProtocol.StructuralCard(work with{Lines=[work.Lines[0] with{Text="— Нет!\n"}]})==null,"Dialogue confused with scene separator");
        });
        await test("malformed_preparation_does_not_split_or_request_again",async()=>{
            string folder=Path.Combine(root,"bad-preparation"),prepared=Path.Combine(folder,"preparation");var model=new BrokenPreparation();
            try{await SignificancePreparation.Load(book,chunks,folder,folder,people,graph,"Fixture","fake",LogicalBlocks.Build(book),new SignificanceSession(folder,model,default),null,default);throw new Exception("Malformed preparation accepted");}
            catch(InvalidDataException e){assert(e.InnerException is JsonException,"Original parse error hidden");}
            assert(model.Calls==2&&ResultStore.Read<List<StoryWork>>(Path.Combine(prepared,"work.json")).Count==StoryText.Plan(book,chunks).Count,"Format repair was unbounded or split the source");
            assert(!SignificanceSession.Splittable(new JsonException())&&SignificanceSession.Splittable(new GenerationInterruptedException("length","trace","limit")),"Format error confused with capacity limit");
        });
        await test("preparation_recovers_cached_parent_without_discarding_child_results",()=>{
            string folder=Path.Combine(root,"reusable-parent"),prepared=Path.Combine(folder,"preparation");
            var parent=StoryText.Plan(book,chunks)[0];var children=StoryText.Split(parent).ToList();var session=new SignificanceSession(folder,new Fake{Reject=true},default);
            session.Snapshot("preparation/plans",new[]{parent});
            ResultStore.Write(Path.Combine(folder,"requests","prepare-"+parent.Key+"-test.response.json"),new{title="Test",synopsis="Test",facts=new[]{new{id="f1",text="Test",level=25,kind="plot",events=Array.Empty<string>(),evidence=new[]{"s:"+parent.Lines[0].Sentence}}}});
            var restored=SignificancePreparation.RestoreReusablePlan(folder,prepared,children,session);
            assert(restored.Count==1&&restored[0].Key==parent.Key,"Saved parent response was abandoned after split");
            ResultStore.Write(Path.Combine(prepared,children[0].Key+".json"),new RetellingCard(children[0].Key,children[0],"Test","Test",[],[]));
            assert(SignificancePreparation.RestoreReusablePlan(folder,prepared,children,session).Count==children.Count,"Completed child card discarded");
            return Task.CompletedTask;
        });
        await test("relation_ids_are_stable_and_legacy_collisions_keep_all_facts",()=>{
            var cites=graph.Events[0].Mentions[0].Evidence;
            KinshipRelation[] legacy=[new("legacy-collision","p1","p2","friend","друг","explicit","Дружба","",cites),new("legacy-collision","p1","p2","colleague","коллега","explicit","Работа","",cites),new("legacy-collision","p1","p2","friend","друг","ambiguous","Возможно","позднее",cites)];
            var merged=KinshipAnalysis.MergeRelations(legacy);assert(merged.Select(r=>r.Id).Distinct().Count()==3,"Distinct relations share an ID");
            assert(KinshipAnalysis.MergeRelations(legacy.Reverse()).Select(r=>r.Id).Order().SequenceEqual(merged.Select(r=>r.Id).Order()),"IDs depend on input order");
            var doubled=KinshipAnalysis.MergeRelations(legacy.Append(legacy[0] with{Explanation="Ещё одно основание"}));assert(doubled.Length==3&&doubled.Single(r=>r.TermId=="friend"&&r.Status=="explicit").Explanation.Contains("Ещё одно основание"),"Repeated relation lost evidence or created duplicate");
            var saved=people with{Relations=legacy};string before=JsonSerializer.Serialize(saved);var catalog=SignificancePlanning.Catalog(book,chunks,[],saved,graph,LogicalBlocks.Build(book));
            assert(catalog.Objects.Select(o=>o.Id).Distinct().Count()==catalog.Objects.Length&&catalog.Objects.Count(o=>o.Kind=="relationship")==3,"Legacy collision was dropped instead of normalized");
            assert(JsonSerializer.Serialize(saved)==before,"Legacy input graph mutated");return Task.CompletedTask;
        });
        await test("audit_quote_accepts_explicit_omissions_without_inventing_words",()=>{
            string text="Он сохранил письма вместе со старыми книгами. Затем передал их в архив.";
            assert(RetellingVariantGate.Supports(text,"Он сохранил письма… Затем передал их в архив"),"Explicit ellipsis rejected grounded quotation");
            assert(!RetellingVariantGate.Supports(text,"Затем передал… Он сохранил письма"),"Reordered evidence accepted");
            assert(!RetellingVariantGate.Supports(text,"Он уничтожил письма… Затем передал их в архив"),"Invented words accepted");
            assert(!RetellingVariantGate.Supports(text,"Он сохранил письма Затем передал их в архив"),"Unmarked missing words accepted");return Task.CompletedTask;
        });
        await test("selection_counts_shared_text_once_and_balances_sections",()=>{
            var objects=Enumerable.Range(0,4).Select(i=>new SignificanceObject("o"+i,"fact","Факт "+i,["s"+i],[])).ToArray();
            var units=Enumerable.Range(0,4).Select(i=>new SelectionUnit("u"+i,i*100,(i+1)*100,i/2,["o"+i])).ToArray();
            var ratings=objects.Select(o=>new SignificanceRating(o.Id,2,"Второстепенное",false,[])).ToArray();
            var plan=SignificancePlanning.Select("50",404,objects,units,ratings);
            assert(plan.Actual==202&&plan.Decisions.Length==2,"Wrong selected character count");
            assert(plan.Decisions[0].Removed[0]=="o0"&&plan.Decisions[1].Removed[0]=="o2","Equal weights concentrated deletions in one section");
            var shared=new[]{units[0] with{Objects=["o0","o1"]}};var same=SignificancePlanning.Select("50",100,objects[..2],shared,ratings[..2]);
            assert(same.Actual==100,"Shared block counted twice or destroyed to match length");return Task.CompletedTask;
        });
        await test("selection_preserves_low_weight_cause_and_handles_cycles",()=>{
            SignificanceObject[] objects=[new("cause","event","Причина",["s1"],[]),new("effect","event","Последствие",["s2"],["edge"]),new("edge","cause","Причина объясняет последствие",["s2"],["cause","effect"]),new("detail","setting","Деталь",["s3"],[])];
            SelectionUnit[] units=[new("u1",0,100,0,["cause"]),new("u2",100,200,1,["effect","edge"]),new("u3",200,300,2,["detail"])];
            SignificanceRating[] ratings=[new("cause",1,"Мала сама по себе",false,[]),new("effect",9,"Опорное изменение",true,["edge"]),new("edge",3,"Объяснение",false,["cause","effect"]),new("detail",1,"Необязательное",false,[])];
            var plan=SignificancePlanning.Select("50",304,objects,units,ratings);
            assert(plan.Kept.Contains("cause")&&plan.Kept.Contains("edge")&&plan.Kept.Contains("effect")&&!plan.Kept.Contains("detail"),"Required cause lost or irrelevant detail retained");
            assert(plan.Warnings.Length>0,"Protected content overflow hidden");return Task.CompletedTask;
        });
        // Fragment v2 contracts replace the retired paragraph-rewrite pipeline checks.
        await BookForm.Tests.FragmentChecks.Run(Path.Combine(root,"fragments-v2"),test,assert);
        await test("selection_schema_and_bounded_rating_split",async()=>{
            var fake=new SelectionModel{SplitRating=true};var objects=Enumerable.Range(0,7).Select(i=>new SignificanceObject("o"+i,"passage","Фрагмент",[],[])).ToArray();
            var session=new SignificanceSession(Path.Combine(root,"rating-split"),fake,default);
            var ratings=await SignificancePreparation.Rate(objects,[],[],Path.Combine(root,"rating-split"),session,null,default);
            assert(ratings.Length==7&&fake.MaxRatingBatch==2,"Oversized rating batch not split");
        });
        await test("ratings_keep_valid_dependencies_when_model_invents_an_id", async () => {
            var model = new SelectionModel { RatingDependencies = ["cause", "unknown"] };
            SignificanceObject[] objects = [
                new("cause", "passage", "Причина", [], []),
                new("source", "passage", "Предпосылка", [], []),
                new("effect", "passage", "Следствие", [], ["source"])
            ];
            string folder = Path.Combine(root, "rating-unknown-dependency");
            var ratings = await SignificancePreparation.Rate(objects, [], [], folder,
                new SignificanceSession(folder, model, default), null, default);
            assert(model.Calls == 1 && ratings.Single(r => r.Id == "effect").Requires.SequenceEqual(["cause", "source"]),
                "An unknown optional reference caused a retry or displaced a valid dependency");
        });
        await test("editing_slices_cover_source_once_without_cutting_selection_blocks",()=>{
            string text=string.Join("\n\n",Enumerable.Range(0,4).Select(i=>string.Concat(Enumerable.Repeat("Герой помнил предупреждение и действовал осторожно. ",35))));var structure=BookStructure.FromText(text);
            var sample=new BookDocument("long.txt","Длинная сцена","Тест",text,"",structure.Paragraphs,structure.Boundaries);var units=structure.Paragraphs.Select((p,i)=>new SelectionUnit("u"+i,p.Start,p.End,0,[])).ToArray();
            var edits=SignificancePlanning.EditingPlan(sample,units,[],[],3000,600);var slices=edits.SelectMany(e=>e.Slices).ToArray();
            assert(slices.Sum(s=>s.End-s.Start)==units.Sum(u=>u.End-u.Start)&&slices.All(s=>s.End-s.Start<=600),"Editing split duplicated or lost source text");
            assert(slices.Zip(slices.Skip(1)).All(p=>p.First.End<=p.Second.Start),"Editing cores overlap");return Task.CompletedTask;
        });
        await test("rating_resume_reuses_legacy_and_partial_child_checkpoints",async()=>{
            var objects=Enumerable.Range(0,7).Select(i=>new SignificanceObject("o"+i,"passage","Фрагмент",[],[])).ToArray();
            string original=Path.Combine(root,"rating-split");
            assert(File.Exists(Path.Combine(original,"ratings",SignificanceSession.Hash(objects)[..24]+".json")),"Completed split parent not saved");
            var leaves=Directory.GetFiles(Path.Combine(original,"ratings"),"*.json").Where(p=>!p.EndsWith(".attempt.json"))
                .Select(p=>(Path:p,Rows:ResultStore.Read<SignificanceRating[]>(p))).Where(x=>x.Rows.Length<=2).ToArray();
            foreach(bool partial in new[]{false,true}){
                string folder=Path.Combine(root,partial?"rating-partial-resume":"rating-legacy-resume");Directory.CreateDirectory(Path.Combine(folder,"ratings"));
                var kept=partial?leaves.Take(1).ToArray():leaves;foreach(var leaf in kept)File.Copy(leaf.Path,Path.Combine(folder,"ratings",Path.GetFileName(leaf.Path)));
                var fake=new SelectionModel{Reject=!partial,SplitRating=true,RejectRatingIds=kept.SelectMany(x=>x.Rows).Select(r=>r.Id).ToHashSet()};
                var restored=await SignificancePreparation.Rate(objects,[],[],folder,new SignificanceSession(folder,fake,default),null,default);
                assert(restored.Length==7&&restored.Select(r=>r.Id).Distinct().Count()==7,"Incomplete restored ratings");
                foreach(var saved in kept.SelectMany(x=>x.Rows))assert(JsonSerializer.Serialize(restored.Single(r=>r.Id==saved.Id))==JsonSerializer.Serialize(saved),"Saved rating changed");
                if(!partial)assert(fake.Calls==0,"Completed children regenerated");
            }
        });

    }
}

sealed class BrokenPreparation:IKinshipModel
{
    public int Calls;
    public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
    public Task<string> ExtractAsync(string system,string input,CancellationToken token){Calls++;return Task.FromResult("{broken JSON}");}
}

sealed class SelectionModel:IKinshipModel
{
    public int Calls,Ratings,Preparations,Edits,MaxRatingBatch,CriticalVolumes,Patches;public bool Reject,FailFinalOnce,SplitRating;public bool ShortVolume=false,VolumeDefect=false;public CancellationTokenSource? CancelAudit;public List<string> EditInputs=[];public HashSet<string> RejectRatingIds=[];
    public string[] RatingDependencies = [];
    static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(Math.Max(1,input.Length/3));
    public Task<string> ExtractAsync(string system,string input,CancellationToken token){
        token.ThrowIfCancellationRequested();if(Reject)throw new Exception("Unexpected model call");Calls++;using var doc=JsonDocument.Parse(input);var d=doc.RootElement;string Out(object o)=>JsonSerializer.Serialize(o,Json);
        // Validate that model-facing JSON schema can be produced for every real request shape.
        JsonSerializer.Serialize(StoryProtocol.Schema(system,input));
        if(system==MaterialRetellingReview.Prompt){if(CancelAudit is {} cancel){CancelAudit=null;cancel.Cancel();token.ThrowIfCancellationRequested();}return Task.FromResult(MaterialReviewChecks.ModelReply(d,problem:d.GetProperty("candidate").EnumerateArray().Any(p=>p.GetProperty("Text").GetString()!.Contains("FAULT"))));}
        if(system==AboutRepair.FragmentPrompt){Patches++;return Task.FromResult(Out(new AboutTextEdits([new(1,Patches==1?"ABSENT QUOTE":"FAULT","FACT.")])));}
        if(system==RetellingProtocol.Prepare){Preparations++;var current=d.GetProperty("current").EnumerateArray().ToArray();var ids=d.GetProperty("events").EnumerateArray().Select(e=>e.GetProperty("id").GetString()!).ToArray();
            return Task.FromResult(Out(new RetellingCardReply("Эпизод","Изменение обстановки",[new("f1",string.Join(" ",current.Select(x=>x.GetProperty("text").GetString())),25,"plot",ids,current.Select(x=>x.GetProperty("sentence").GetInt32()).ToArray())])));}
        if(system==SignificanceProtocol.Rate){var rows=d.GetProperty("objects").EnumerateArray().ToArray();if(rows.Any(r=>RejectRatingIds.Contains(r.GetProperty("Id").GetString()!)))throw new Exception("Previously rated object requested again");if(SplitRating&&rows.Length>2)throw new StoryBudgetException(30000,20480);MaxRatingBatch=Math.Max(MaxRatingBatch,rows.Length);Ratings++;
            return Task.FromResult(Out(new SignificanceRatings(rows.Select(o=>new SignificanceRating(o.GetProperty("Id").GetString()!,o.GetProperty("Id").GetString()=="event:e2"?9:4,"Роль в развитии истории",o.GetProperty("Id").GetString()=="event:e2",RatingDependencies)).ToArray())));}
        if(system==LiteraryAbout.PlanPrompt||system==LiteraryAbout.WritePrompt||system==LiteraryAbout.AuditPrompt||system==LiteraryAbout.CopyEditPrompt)return Task.FromResult(LiteraryChecks.Reply(system,d));
        if(system==SignificanceAbout.PlanPrompt)return Task.FromResult(Out(new AboutPlan(d.GetProperty("notes").EnumerateArray().Take(3).Select((n,i)=>new AboutPoint("p"+(i+1),n.GetProperty("Text").GetString()!,[n.GetProperty("id").GetString()!],9,"Core")).ToArray(),[])));
        if(system==SignificanceAbout.GroundPrompt)return Task.FromResult(Out(new GroundedAnchor(d.GetProperty("proposal").GetString()!,d.GetProperty("source").EnumerateArray().Select(s=>s.GetProperty("Id").GetString()!).ToArray(),[])));
        if(system==SignificanceAbout.WritePrompt){Edits++;var rows=d.GetProperty("obligations").EnumerateArray().ToArray();int size=(5500-2*(rows.Length-1))/rows.Length;
            return Task.FromResult(Out(new{paragraphs=rows.Select(n=>new{text=(n.GetProperty("Text").GetString()+" "+new string('x',size)).Substring(0,size-1)+".",sources=new[]{n.GetProperty("Id").GetString()!}})}));}
        if(system==SignificanceProtocol.Edit+"\n"+RetellingVolume.Guidance||system==RetellingVolume.CriticalPrompt){
            int target=d.GetProperty("outputTarget").GetInt32();var source=d.GetProperty("source").EnumerateArray().First();
            if(system==RetellingVolume.CriticalPrompt)CriticalVolumes++;else if(ShortVolume)target=Math.Max(1,target/2);
            string text=source.GetProperty("text").GetString()!;text=text.Length>=target?text[..target]:text.PadRight(target,'x');
            if(VolumeDefect&&system==RetellingVolume.CriticalPrompt)text="FAULT"+text[5..];
            return Task.FromResult(Out(new{paragraphs=new[]{new{text,sources=new[]{source.GetProperty("id").GetString()!}}}}));
        }
        if(system==SignificanceProtocol.Edit){Edits++;EditInputs.Add(input);foreach(string field in new[]{"previousOriginal","nextOriginal","previousTail"})if(d.GetProperty(field).GetString()!.Length>1200)throw new Exception("Unbounded overlap context");var notes=d.GetProperty("obligations").EnumerateArray().ToDictionary(n=>n.GetProperty("Id").GetString()!,n=>n.GetProperty("Text").GetString()!);
            var source=d.GetProperty("source").EnumerateArray().First();var paragraphs=d.GetProperty("paragraphPlan").EnumerateArray().Select(p=>{var ids=p.GetProperty("requiredNotes").EnumerateArray().Select(x=>x.GetString()!).ToArray();return new{text=ids.Length>0?string.Join(" ",ids.Select(id=>notes[id])):source.GetProperty("text").GetString(),sources=ids.Length>0?ids:[source.GetProperty("id").GetString()!]};}).ToArray();
            return Task.FromResult(Out(new{paragraphs}));}
        if(system==AboutContentAudit.Prompt){var paragraphs=d.GetProperty("paragraphs").EnumerateArray().ToArray();return Task.FromResult(Out(new AboutContentVerdict(
            d.GetProperty("requirements").EnumerateArray().Select((r,i)=>new AboutCoverage(r.GetProperty("id").GetString()!,i+1,"present",paragraphs[i].GetProperty("Text").GetString()!)).ToArray(),
            paragraphs.Select((p,i)=>new AboutParagraphVerdict(i+1,[],[])).ToArray())));}
        if(system==RetellingIntegrityProtocol.Audit){if(CancelAudit is {} cancel){CancelAudit=null;cancel.Cancel();token.ThrowIfCancellationRequested();}return Task.FromResult(Out(new VariantAudit(d.GetProperty("candidates").EnumerateArray().Select(c=>new VariantVerdict(c.GetProperty("id").GetString()!,c.GetProperty("required").EnumerateArray().Select(id=>new VariantCoverage(id.GetString()!,"present",c.GetProperty("text").GetString()!)).ToArray(),[],[])).ToArray())));}
        if(system==RetellingProtocol.Review)return Task.FromResult(Out(new RetellingReview([])));
        if(system==RetellingIntegrityProtocol.Final){if(FailFinalOnce){FailFinalOnce=false;throw new IOException("Synthetic transient audit error");}return Task.FromResult(Out(new CoherenceReply("Предупреждение привело к спасению детей; дальнейший исход остаётся открытым.",[])));}
        throw new Exception("Unexpected test protocol: "+system.Split('\n')[0]);
    }
}
