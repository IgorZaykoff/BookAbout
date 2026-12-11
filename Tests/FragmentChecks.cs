// Проверяет, что проекция фрагмента сохраняет необходимые предпосылки. Разнесённые по книге
// свидетельства получают свои участки контекста.

using BookForm;
namespace BookForm.Tests;

internal static class FragmentChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        FragmentUnit[] Units()=>Enumerable.Range(0,8).Select(i=>new FragmentUnit("u"+i,i*100,(i+1)*100,false)).ToArray();
        FragmentAnchor A(string id,int unit,bool core=false,string[]? needs=null,int weight=5)=>new(id,id,"action","actual",weight,core,[new("u"+unit,"цитата")],needs??[]);
        await test("fragment_projection_retains_transitive_prerequisites",()=>{
            var anchors=new[]{A("outcome",6,true,["reason"]),A("reason",3,false,["setup"]),A("setup",1),A("detail",0,false,null,1)};
            var plan=FragmentGraph.Select("50",800,Units(),anchors,default);
            assert(new[]{"u1","u3","u6"}.All(plan.Units.Contains),"A necessary setup/cause was deleted");
            assert(plan.Decisions.Any(d=>!d.Accepted),"Rejected deletion was not recorded");return Task.CompletedTask;
        });
        await test("fragment_distant_evidence_keeps_context_islands",()=>{
            var index=new FragmentEvidenceIndex(new Dictionary<string,string>{{"early","Причина названа. Она важна."},{"unrelated",new string('я',5000)+"."},{"late","Герой действует. Последствие наступает."}});
            var targets=new[]{index.Quotes.First().Id,index.Quotes.Last().Id};
            var context=index.ContextAround(targets,0);
            assert(context.Quotes.Select(q=>q.Unit).Distinct().SequenceEqual(new[]{"early","late"}),"Distant evidence pulled unrelated middle into bounded context");
            assert(context.Quotes.Length==4&&targets.All(id=>context.Quotes.Any(q=>q.Id==id)),"Source speech paragraph or evidence address was lost");
            bool rejected=false;try{index.ContextAround(["q99999"],0);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Unknown context evidence was silently dropped");return Task.CompletedTask;
        });
        await test("fragment_compact_role_ledger_preserves_every_binding",()=>{
            var roles=new FragmentSourceRoles([new("a","q1","Рассказчик","certain",[new("a","q0")]),new("b","q2","Рассказчик","certain",[new("a","q0")]),new("c","q3","Собеседник","ambiguous",[new("c","q3")])]);
            using var doc=System.Text.Json.JsonDocument.Parse(SignificanceSession.Serialize(FragmentRequests.CompactAuditInput(new{sourceRoles=roles})!));
            var ledger=doc.RootElement.GetProperty("sourceRoles");var rows=ledger.GetProperty("bindings");var definitions=ledger.GetProperty("roles");
            assert(rows.GetArrayLength()==3&&definitions.GetArrayLength()==2,"Role compaction dropped bindings or failed to share identical definitions");
            for(int i=0;i<roles.Bindings.Length;i++){
                var expected=roles.Bindings[i];var row=rows[i];var role=definitions[row[2].GetInt32()];
                assert(row[0].GetString()==expected.Unit&&row[1].GetString()==expected.Quote&&role.GetProperty("actor").GetString()==expected.Actor&&role.GetProperty("certainty").GetString()==expected.Certainty&&SignificanceSession.Serialize(RetellingProtocol.Parse<FragmentEvidence[]>(role.GetProperty("evidence").GetRawText()))==SignificanceSession.Serialize(expected.Evidence),"Compacted role cannot reconstruct its exact original binding");
            }
            return Task.CompletedTask;
        });
        await test("fragment_adjudication_roles_follow_finding_evidence",()=>{
            var roles=new FragmentSourceRoles([new("action","q1","Первый","ambiguous",[new("speaker","q0")]),new("later","q2","Первый","certain",[new("speaker","q0")]),new("other","q3","Другой","certain",[new("other","q3")])]);
            var selected=FragmentRetelling.RolesForFindings(roles,[new(["merged"],"fidelity","Подмена",[new("action","q1"),new("speaker","q0")])]);
            assert(selected.Bindings.SequenceEqual(roles.Bindings[..2])&&roles.Bindings.Length==3,"Finding-scoped roles lost linked evidence/ambiguity or retained unrelated roles");return Task.CompletedTask;
        });
        await test("fragment_budget_preserves_late_scenes_and_heading_space",()=>{
            var budgets=FragmentRetelling.AllocateBudgets(6040,[(20,20),(4000,0),(4000,0),(20,20),(4000,0)]);
            assert(budgets.SequenceEqual(new[]{20,2000,2000,20,2000})&&budgets.Sum()==6040,"Later scene budget starved or heading space consumed narrative budget");
            var calibrated=FragmentRetelling.AllocateBudgets(4840,[(20,20),(4000,0),(4000,0),(20,20),(4000,0)]);
            assert(calibrated.SequenceEqual(new[]{20,1600,1600,20,1600}),"Calibration did not distribute compression evenly across the whole book");return Task.CompletedTask;
        });
        await test("fragment_parallel_section_labels_are_preserved_without_fb2_titles",()=>{
            string text="5\nТезис\n5x\nПервый голос\n5y\nВторой голос\n6\nНовый тезис\n6x\nПервый голос\n6y\nВторой голос\n7x = 7y\nФинал";
            var structure=BookStructure.FromText(text);var book=new BookDocument("test.txt","Тест","",text,"",structure.Paragraphs,structure.Boundaries);
            var labels=FragmentGraph.ParallelHeadings(book,structure.Paragraphs);assert(labels.Count==7,"Parallel composition lost plain paragraph labels");
            var single=BookStructure.FromText("1984\nЭто год.\n3x\nЭто обозначение.");var ordinary=new BookDocument("test.txt","Тест","",single.Text,"",single.Paragraphs,single.Boundaries);
            assert(FragmentGraph.ParallelHeadings(ordinary,single.Paragraphs).Count==0,"Isolated number/formula was promoted to structural heading");return Task.CompletedTask;
        });
        await test("fragment_parallel_headings_handle_ocr_only_in_numbered_scheme",()=>{
            string text="1\nТезис\n1a\nОдин\n1b\nДва\n2\nТезис\n2a\nОдин\n2b\nДва\n3\nТезис\nЗа\nОдин\nЗЬ\nДва\nЗа\nпределами";
            var s=BookStructure.FromText(text);var b=new BookDocument("ocr.txt","OCR","",text,"",s.Paragraphs,s.Boundaries);
            var headings=FragmentGraph.ParallelHeadings(b,s.Paragraphs);
            assert(headings.Contains(text.IndexOf("3\n"))&&headings.Contains(text.IndexOf("За\n"))&&headings.Contains(text.IndexOf("ЗЬ\n")),"OCR branches or their numeric parent lost");
            assert(!headings.Contains(text.LastIndexOf("За\n")),"Repeated ordinary word promoted to another OCR heading");
            var isolated=BookStructure.FromText("3\nЗа\nпределами\nЗЬ");var single=new BookDocument("isolated.txt","OCR","",isolated.Text,"",isolated.Paragraphs,isolated.Boundaries);
            assert(FragmentGraph.ParallelHeadings(single,isolated.Paragraphs).Count==0,"OCR word treated as a heading outside a repeated scheme");return Task.CompletedTask;
        });
        await test("fragment_projection_handles_cycles_without_fabricating_edges",()=>{
            var anchors=new[]{A("question",1,true,["answer"]),A("answer",6,false,["question"])};
            var plan=FragmentGraph.Select("50",800,Units(),anchors,default);
            assert(plan.Anchors.Length==2&&plan.Units.Contains("u1")&&plan.Units.Contains("u6"),"Cycle lost a source");
            assert(anchors[0].Requires.SequenceEqual(new[]{"answer"}),"Source graph was mutated");return Task.CompletedTask;
        });
        await test("fragment_projection_keeps_dialogue_group_atomic",()=>{
            var units=Units();units[0]=units[0] with{Group="exchange"};units[1]=units[1] with{Group="exchange"};
            var plan=FragmentGraph.Select("50",800,units,[A("answer",1,true)],default);
            assert(plan.Units.Contains("u0")&&plan.Units.Contains("u1"),"Question/answer group separated");return Task.CompletedTask;
        });
        await test("fragment_projection_restores_audit_discovered_source",()=>{
            var plan=FragmentGraph.Select("50",800,Units(),[],default,["u2"]);
            assert(plan.Units.Contains("u2"),"Independent source restoration was ignored");return Task.CompletedTask;
        });
        await test("fragment_projection_does_not_publish_empty_sections",()=>{
            var units=Units();units[0]=units[0] with{Heading=true};units[2]=units[2] with{Heading=true};
            var selected=FragmentGraph.Select("25",800,units,[A("later",6,true)],default);
            assert(selected.Units.Contains("u1"),"Retained heading has no body");return Task.CompletedTask;
        });
        await test("fragment_edit_cannot_delete_or_reorder_selected_units",()=>{
            var units=Units()[..2];var source=units.ToDictionary(u=>u.Id,_=>"Исходник");
            bool rejected=false;try{FragmentRetelling.ValidateEdit(new([new("u1","текст"),new("u0","текст")]),units,source);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Editor silently changed selection order");return Task.CompletedTask;
        });
        await test("fragment_edit_groups_adjacent_sources_without_losing_traceability",()=>{
            var units=Units()[..3];var source=units.ToDictionary(u=>u.Id,_=>"Исходник");
            var valid=new FragmentEdit([new("u0","Связный сокращённый эпизод."){Sources=["u0","u1"]},new("u2","Следствие."){Sources=["u2"]}]);
            FragmentRetelling.ValidateEdit(valid,units,source);
            bool rejected=false;try{FragmentRetelling.ValidateEdit(valid with{Replacements=[valid.Replacements[0] with{Sources=["u0","u2"]},valid.Replacements[1] with{Id="u1",Sources=["u1"]}]},units,source);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Grouping reordered original evidence");return Task.CompletedTask;
        });
        await test("fragment_local_patch_cannot_regress_neighbor",()=>{
            var units=Units()[..2];var source=units.ToDictionary(u=>u.Id,_=>"Исходник");var previous=new FragmentEdit([new("u0","А"),new("u1","Б")]);
            bool rejected=false;try{FragmentRetelling.ValidatePatch(new([new("u0","Исправлено"),new("u1","Подменено")]),previous,["u0"],units,source);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Unrelated neighbor changed during repair");return Task.CompletedTask;
        });
        await test("fragment_missing_coverage_repairs_only_owning_group",()=>{
            var edit=new FragmentEdit([new("u0","Сосед"),new("u1","Смысл"){Sources=["u1","u2"]}]);
            var finding=FragmentRetelling.MissingFinding(A("a",2,true),edit);
            assert(finding.Units.SequenceEqual(new[]{"u1"}),"Missing coverage authorized unrelated neighbors");
            var omitted=FragmentRetelling.MissingFinding(A("b",6,true),edit);
            assert(omitted.Units.Length==1&&omitted.Evidence[0].Unit=="u6","Omitted source lost its restoration evidence");return Task.CompletedTask;
        });
        await test("fragment_duplicate_reviewers_are_not_repeated_failed_rounds",()=>{
            var f=new FragmentFinding(["u0"],"fidelity","Ошибка.",[new("u0","Свидетельство.")]);var visits=new Dictionary<string,int>();
            assert(!FragmentRetelling.RepeatedFindings(Enumerable.Repeat(f,20),visits)&&visits.Values.Single()==1,"Duplicate reviewers exhausted correction attempts in one round");
            assert(!FragmentRetelling.RepeatedFindings([f,f with{Message="То же другими словами."}],visits),"Second actual round prematurely stopped");
            assert(FragmentRetelling.RepeatedFindings([f],visits),"Repeated unresolved evidence did not stop at the third actual round");return Task.CompletedTask;
        });
        await test("fragment_patch_applies_only_authorized_groups",()=>{
            var units=Units()[..3];var source=units.ToDictionary(u=>u.Id,_=>"Исходник");
            var previous=new FragmentEdit([new("u0","А"),new("u1","Б"){Sources=["u1","u2"]}]);
            var merged=FragmentRetelling.ApplyPatch(new([new("u1","Исправлено"){Sources=["u1","u2"]}]),previous,["u2"],units,source);
            assert(merged.Replacements[0]==previous.Replacements[0]&&merged.Replacements[1].Text=="Исправлено","Partial patch changed neighbor or was not applied");
            bool rejected=false;try{FragmentRetelling.ApplyPatch(previous,previous,["u2"],units,source);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Full rewrite accepted as local patch");return Task.CompletedTask;
        });
        await test("fragment_audit_recovers_only_invalid_finding",async ()=>{
            var compact=FragmentRequests.CompactAuditInput(new{original=new[]{new{id="q0",text="Источник",paragraph=3}},edited=new[]{new FragmentReplacement("u0","Полный текст.")},editedEvidence=new[]{new{id="u0",quotes=new[]{new{id="t0",text="Полный текст.",paragraph=0}}}}});
            using(var doc=System.Text.Json.JsonDocument.Parse(SignificanceSession.Serialize(compact!))){var root=doc.RootElement;assert(!root.GetProperty("edited")[0].TryGetProperty("Text",out _)&&root.GetProperty("editedEvidence")[0].GetProperty("quotes")[0].GetProperty("text").GetString()=="Полный текст."&&root.GetProperty("original")[0].GetProperty("paragraph").GetInt32()==3,"Compact audit lost text or source paragraph");}
            assert(FragmentRequests.CompactAuditInput(compact!)==null,"Compact budget recovery is unbounded");
            var packed=FragmentRequests.CompactAuditInput(new{original=new FragmentEvidenceIndex(new Dictionary<string,string>{{"u0","Первая реплика. Вторая фраза.\nДругая реплика."}}).ForModel()});
            using(var doc=System.Text.Json.JsonDocument.Parse(SignificanceSession.Serialize(packed!))){var quotes=doc.RootElement.GetProperty("original")[0].GetProperty("quotes");assert(quotes[1][0].GetString()=="q1"&&quotes[1][1].GetInt32()==0&&quotes[1][2].GetString()=="Вторая фраза."&&quotes[2][1].GetInt32()==1,"Packed original lost exact text, addresses or speech paragraph");}
            var index=new FragmentEvidenceIndex(new Dictionary<string,string>{{"u0","Источник."},{"u1","Другой."}});
            var good=new FragmentFinding(["u0"],"fidelity","Первое.",[new("u0","q0")]);
            var bad=new FragmentFinding(["u1"],"fidelity","Второе.",[new("u1","q0")]);
            var coverage=new[]{new FragmentCoverage("a","present","Текст.")};int repairs=0;
            var recovered=await FragmentRequests.RecoverAudit(SignificanceSession.Serialize(new FragmentAudit(coverage,[good,bad])),index.Resolve,a=>{
                assert(a.Coverage.SequenceEqual(coverage),"Recovery changed coverage");
            },(finding,error)=>{repairs++;assert(finding.Message==bad.Message,"Valid finding was re-requested");return Task.FromResult(finding with{Evidence=[new("u1","q1")]});});
            assert(repairs==1&&recovered.Issues.Length==2&&recovered.Issues[1].Evidence[0].Quote=="Другой.","Recovery lost a finding or accepted bad evidence");
            bool rejected=false;try{await FragmentRequests.RecoverAudit(SignificanceSession.Serialize(new FragmentAudit(coverage,[bad])),index.Resolve,_=>{},(f,e)=>Task.FromResult(f));}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Repeated bad evidence was accepted");
        });
        await test("fragment_review_requires_evidence_in_actual_output",()=>{
            var anchor=A("a",0,true);var edit=new FragmentEdit([new("u0","Он остался дома.")]);
            bool rejected=false;try{FragmentRetelling.ValidateAudit(new([new("a","present","Он ушёл.")],[]),[anchor],edit,["u0"],new Dictionary<string,string>{{"u0","Он остался дома."}});}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Invented output quote accepted as coverage");
            assert(!FragmentGraph.Quoted("Он не ушёл, а остался дома.","Он ушёл"),"Stitched/negation-stripped quote accepted");return Task.CompletedTask;
        });
        await test("fragment_source_quote_addresses_preserve_exact_evidence",()=>{
            var index=new FragmentEvidenceIndex(new Dictionary<string,string>{{"u0","Он не ушёл.\nОна осталась."},{"u1","Другой источник."}});
            var dialogue=new FragmentEvidenceIndex(new Dictionary<string,string>{{"u0","— Я как врач. Не просто боялся, а знал.\nОн кивнул."}});
            var scoped=dialogue.Context([dialogue.Quotes[1].Id],0);
            assert(scoped.Quotes.Select(q=>q.Id).SequenceEqual(dialogue.Quotes.Take(2).Select(q=>q.Id)),"Context cut a speech paragraph or renumbered source addresses");
            var span=dialogue.Context([dialogue.Quotes[0].Id,dialogue.Quotes[2].Id],0);
            assert(span.Quotes.Length==dialogue.Quotes.Length,"Context removed evidence between required targets");
            assert(dialogue.Quotes[0].Paragraph==dialogue.Quotes[1].Paragraph&&dialogue.Quotes[2].Paragraph!=dialogue.Quotes[1].Paragraph,"Sentence indexing destroyed original speech paragraph ownership");
            var addressed=new FragmentAudit([],[new(["u0"],"fidelity","Неверное отрицание.",[new("u0",index.Quotes[0].Id)])]);
            var resolved=index.Resolve(System.Text.Json.JsonSerializer.Serialize(addressed));
            var literal=index.Resolve(System.Text.Json.JsonSerializer.Serialize(addressed with{Issues=[addressed.Issues[0] with{Evidence=[new(index.Quotes[0].Unit,index.Quotes[0].Text)]}]}));
            assert(literal.Issues[0].Evidence[0].Quote==resolved.Issues[0].Evidence[0].Quote,"An exact unambiguous original quotation was not preserved");
            var forward=index.ResolveFidelity(System.Text.Json.JsonSerializer.Serialize(addressed with{Coverage=[new("irrelevant","covered","not a coverage audit")]}));
            assert(forward.Coverage.Length==0&&forward.Issues.Length==1,"Fidelity checker consumed unrelated coverage or dropped actual findings");
            bool missingIssues=false;try{index.ResolveFidelity("{\"coverage\":[]}");}catch(InvalidDataException){missingIssues=true;}
            assert(missingIssues,"Missing fidelity findings field was silently accepted");
            var roleOutput=new FragmentEvidenceIndex(new Dictionary<string,string>{{"r0","Анна закрыла дверь."}},"t");
            bool missingRoles=false;try{index.ResolveRoles("{\"claims\":[]}",roleOutput);}catch(InvalidDataException){missingRoles=true;}
            assert(missingRoles,"An empty role ledger accepted an unchecked sentence");
            var roleClaim=new FragmentRoleClaim("t0","Борис","Анна","changed","Действие приписано другому человеку.",[new(index.Quotes[0].Unit,index.Quotes[0].Id)]);
            var roleFinding=index.ResolveRoles(System.Text.Json.JsonSerializer.Serialize(new FragmentRoleResult([roleClaim])),roleOutput);
            assert(roleFinding.Issues.Single().Units.SequenceEqual(new[]{"r0"})&&roleFinding.Issues[0].Evidence[0].Quote==index.Quotes[0].Text,"Role mismatch lost edited ownership or exact original evidence");
            var outputIndex=new FragmentEvidenceIndex(new Dictionary<string,string>{{"r0","Он остался дома."}},"t");
            assert(outputIndex.ResolveCoverage(new([new("a","present","t0")],[])).Coverage[0].Quote=="Он остался дома.","Output evidence address lost actual wording");
            bool wrongOutput=false;try{outputIndex.ResolveCoverage(new([new("a","present","q0")],[]));}catch(InvalidDataException){wrongOutput=true;}
            assert(wrongOutput,"Original source address accepted as proof of actual output coverage");
            assert(resolved.Issues[0].Evidence[0].Quote=="Он не ушёл.","Address resolution changed original quote");
            var roundTrip=index.Address(resolved.Issues);
            assert(roundTrip[0].Evidence[0]==addressed.Issues[0].Evidence[0],"Adjudication lost original q address during evidence round-trip");
            var contract=new FragmentContract([A("a",0,true) with{Evidence=[new("u0",index.Quotes[0].Id)]}],[new("old","corrected","Он остался.",[new("u0",index.Quotes[1].Id)])]);
            var graph=index.ResolveContract(System.Text.Json.JsonSerializer.Serialize(contract));
            assert(graph.Anchors[0].Evidence[0].Quote=="Он не ушёл."&&graph.Corrections[0].Evidence[0].Quote=="Она осталась.","Graph source address not resolved exactly");
            bool graphRejected=false;try{index.ResolveContract(System.Text.Json.JsonSerializer.Serialize(contract with{Corrections=[contract.Corrections[0] with{Evidence=[new("u0","перефразированная цитата")]}]}));}catch(InvalidDataException){graphRejected=true;}
            assert(graphRejected,"Graph correction accepted fabricated source quotation");
            bool rejected=false;try{index.Resolve(System.Text.Json.JsonSerializer.Serialize(addressed with{Issues=[addressed.Issues[0] with{Evidence=[new("u1",index.Quotes[0].Id)]}]}));}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Quote from a different source unit accepted");return Task.CompletedTask;
        });
        await test("fragment_review_cannot_pull_future_scene_into_current_window",()=>{
            var edit=new FragmentEdit([new("u0","Она спросила.")]);var source=new Dictionary<string,string>{{"u0","Она спросила."},{"u1","Он ответил."}};
            var review=new FragmentAudit([],[new(["u0"],"omission","Добавить ответ.",[new("u1","Он ответил.")])]);
            bool rejected=false;try{FragmentRetelling.ValidateAudit(review,[],edit,["u0"],source,["u1"]);}catch(InvalidDataException){rejected=true;}
            assert(rejected,"Future-only evidence was allowed to force premature narration");
            FragmentRetelling.ValidateAudit(review with{Issues=[review.Issues[0] with{Kind="fidelity",Message="Преждевременное утверждение о будущем ответе."}]},[],edit,["u0"],source,["u1"]);return Task.CompletedTask;
        });
        await test("fragment_protocols_route_to_configured_semantic_models",()=>{
            assert(StageModels.Classify(FragmentProtocol.Graph)=="source-check"&&StageModels.Classify(FragmentProtocol.Edit)=="editing"&&StageModels.Classify(FragmentProtocol.Audit)=="verification"&&StageModels.Classify(FragmentProtocol.Fidelity)=="verification","Wrong stage attribution");
            assert(WorkflowState.Request("fragment-fidelity-window").Phase==WorkflowPhase.Verification,"Fidelity audit displayed as content selection");return Task.CompletedTask;
        });
        await test("fragment_link_preflight_matches_routed_luna_input_limit",async()=>{
            string text=string.Concat(Enumerable.Repeat("Анна вошла. ",8));
            var structure=BookStructure.FromText(text);
            var book=new BookDocument("test.txt","Лимит","Тест",text,"",structure.Paragraphs,structure.Boundaries);
            var units=Enumerable.Range(0,8).Select(i=>new FragmentUnit("u"+i,i*12,(i+1)*12,false)).ToArray();
            var model=new Fixture{CheckLinkBudget=true};
            string folder=Path.Combine(root,"link-budget");
            using var http=new HttpClient();
            using var router=new StageModelRouter(http,StageModels.Defaults(),"",Path.Combine(folder,"cache"),_=>model);
            var session=new SignificanceSession(folder,router,default);
            assert(await session.InputLimit(FragmentProtocol.LinkIds)==15360,"Planner ignored the receiving model");
            await FragmentGraph.Build(book,units,[],[],folder,session,default,null,null);
            assert(model.LinkBatches.SequenceEqual(new[]{(4,8),(4,8)}),"Oversize index caused repeated target requests");
            model.Reject=true;
            await FragmentGraph.Build(book,units,[],[],folder,session,default,null,null);
        });
        await test("fragment_partial_meaning_response_requests_only_missing_targets",async()=>{
            var anchors=new[]{A("a",0),A("b",1),A("c",2)};var model=new Fixture{OmitProjectionOnce=true};string folder=Path.Combine(root,"partial-meanings");
            var session=new SignificanceSession(folder,model,default);
            var result=await FragmentProjectionPlanning.Run("50",800,anchors,[],folder,session,default,null);
            assert(result.Length==3&&model.ProjectionSizes.SequenceEqual(new[]{3,1}),"Partial response repeated valid decisions or lost missing target");
            model.Reject=true;int calls=model.Calls;
            var cached=await FragmentProjectionPlanning.Run("50",800,anchors,[],folder,session,default,null);
            assert(cached.Length==3&&model.Calls==calls,"Recovered meaning decisions were not reusable");
        });
        await test("fragment_full_path_resumes_validated_parts_without_model_calls",async()=>{
            string text=string.Join("\n\n",Enumerable.Repeat("Анна открыла окно. Борис закрыл дверь. Ветер качнул штору. Воробей замолк тут.",8));var structure=BookStructure.FromText(text);
            var book=new BookDocument("test.txt","Сохранение","Тест",text,"",structure.Paragraphs,structure.Boundaries);string id=ResultStore.BookId(book);
            var citations=TextIndex.For(book).Sentences.Select(s=>new KinshipCitation(id,1,s.ParagraphNumber,s.Number,s.NumberInParagraph,s.Start,s.End,text[s.Start..s.End])).ToArray();
            var initial=new RetellingResult(SignificanceProtocol.Version,id,"fixture","50",text.Length,RetellingProtocol.Target("50",text.Length),0,0,false,[],[],[],[]);
            string folder=Path.Combine(root,"resume");var fake=new Fixture();using var stop=new CancellationTokenSource();
            try{await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,folder,new SignificanceSession(folder,fake,stop.Token),initial,null,r=>{if(r.Completed>0)stop.Cancel();},stop.Token,null);throw new Exception("Cancellation not observed");}catch(OperationCanceledException){}
            int calls=fake.Calls;fake.Reject=true;
            var resumed=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,folder,new SignificanceSession(folder,fake,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(resumed)&&fake.Calls==calls,"Resume repeated paid generation or failed readiness");
            assert(!ResultReadiness.Ready(resumed with{IntegrityPolicy=FragmentProtocol.Policy}),"Old verification was accepted after fidelity policy changed");
            assert(fake.Fidelities>0,"Forward fidelity check was skipped");
            assert(resumed.Parts.All(p=>p.Title.Length==0),"Service heading leaked into exported story");
            int relaxedTarget=(int)Math.Round(resumed.Actual/1.1);var volumeInitial=initial with{Target=relaxedTarget};
            var volumeOnly=resumed with{Target=relaxedTarget,Complete=false,Integrity=resumed.Integrity! with{Passed=false,Issues=[new("error",[],"Объём вне прежнего допуска ±5%",[])]}};
            var acceptedVolume=FragmentRetelling.RevalidateVolume(volumeOnly,volumeInitial);
            assert(acceptedVolume is {Complete:true,Integrity.Passed:true}&&acceptedVolume.Text==resumed.Text,"Volume-only migration rewrote verified text or failed common tolerance");
            assert(FragmentRetelling.RevalidateVolume(volumeOnly with{Integrity=volumeOnly.Integrity! with{Missing=["required"]}},volumeInitial)==null&&FragmentRetelling.RevalidateVolume(volumeOnly with{Fingerprint="other"},volumeInitial)==null&&FragmentRetelling.RevalidateVolume(volumeOnly with{Integrity=volumeOnly.Integrity! with{Issues=[new("error",[],"Подмена роли",[])]}},volumeInitial)==null,"Volume migration bypassed semantic/source checks");
            string volumeResumeFolder=Path.Combine(root,"volume-only-resume");Directory.CreateDirectory(Path.Combine(volumeResumeFolder,"50"));ResultStore.Write(Path.Combine(volumeResumeFolder,"50","result.json"),volumeOnly);
            var volumeResumed=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,volumeResumeFolder,new SignificanceSession(volumeResumeFolder,fake,default),volumeInitial,null,null,default,null);
            assert(ResultReadiness.Ready(volumeResumed)&&fake.Calls==calls,"Relaxed volume-only finding repeated paid model calls");
            var readyResumed=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,volumeResumeFolder,new SignificanceSession(volumeResumeFolder,fake,default),volumeInitial,null,null,default,null);
            assert(ResultReadiness.Ready(readyResumed)&&readyResumed.Text==volumeResumed.Text&&fake.Calls==calls,"Reopening ready current-policy result repeated model work after budget implementation changed");
            int graphs=fake.Graphs;fake.Reject=false;
            foreach(string mode in new[]{"25","75"}){
                var next=initial with{Mode=mode,Target=RetellingProtocol.Target(mode,text.Length)};
                var output=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,folder,new SignificanceSession(folder,fake,default),next,null,null,default,null);
                assert(ResultReadiness.Ready(output)&&fake.Graphs==graphs,"A percentage failed or graph was re-extracted");
                assert(RetellingPlanning.Evidence(output,output.Parts.SelectMany(p=>p.Paragraphs).SelectMany(p=>p.Sources)).Length>0,"Source navigation lost");
            }
            using var auditStop=new CancellationTokenSource();var interrupted=new Fixture{CancelAudit=auditStop};string auditFolder=Path.Combine(root,"audit-resume");
            try{await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,auditFolder,new SignificanceSession(auditFolder,interrupted,auditStop.Token),initial,null,null,auditStop.Token,null);throw new Exception("Audit cancellation not observed");}catch(OperationCanceledException){}
            int writes=interrupted.Writes;interrupted.CancelAudit=null;
            var afterAudit=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,auditFolder,new SignificanceSession(auditFolder,interrupted,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(afterAudit)&&interrupted.Writes==writes,"Interrupted audit repeated paid writing");
            var splitAudit=new Fixture{SplitAudit=true};string splitAuditFolder=Path.Combine(root,"split-audit-budget");
            var splitResult=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,splitAuditFolder,new SignificanceSession(splitAuditFolder,splitAudit,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(splitResult)&&splitAudit.AuditSplits>0,"Coverage budget recovery lost required meanings or failed readiness");
            var wrongRole=new Fixture{InjectWrongRole=true};string roleFolder=Path.Combine(root,"role-repair");
            var repaired=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,roleFolder,new SignificanceSession(roleFolder,wrongRole,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(repaired)&&wrongRole.Patches>0&&!repaired.Text.Contains("Анна закрыла дверь."),"Fidelity finding was ignored or failed to trigger a scoped correction");
            var badEvidence=new Fixture{InjectWrongRole=true,InvalidFidelityEvidence=true};string evidenceFolder=Path.Combine(root,"fidelity-evidence-repair");
            var evidenceRepaired=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,evidenceFolder,new SignificanceSession(evidenceFolder,badEvidence,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(evidenceRepaired)&&badEvidence.FindingRepairs>0&&!evidenceRepaired.Text.Contains("Анна закрыла дверь."),"Fidelity evidence recovery did not reach verified corrected text");
            var largeDecision=new Fixture{InjectWrongRole=true,OversizeAdjudication=true};string decisionFolder=Path.Combine(root,"decision-budget");
            var decided=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,decisionFolder,new SignificanceSession(decisionFolder,largeDecision,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(decided)&&largeDecision.DecisionSplits>0&&!decided.Text.Contains("Анна закрыла дверь."),"Budget-limited adjudication lost confirmed corrections");
            var largeFidelity=new Fixture{InjectWrongRole=true,OversizeFidelity=true};string fidelityFolder=Path.Combine(root,"fidelity-budget");
            var fidelityResult=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,fidelityFolder,new SignificanceSession(fidelityFolder,largeFidelity,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(fidelityResult)&&largeFidelity.FidelitySplits>0&&!fidelityResult.Text.Contains("Анна закрыла дверь."),"Split fidelity checks lost incorrect assertions");
            var largePatch=new Fixture{InjectWrongRole=true,OversizePatch=true};string patchFolder=Path.Combine(root,"patch-budget");
            var patchResult=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,patchFolder,new SignificanceSession(patchFolder,largePatch,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(patchResult)&&largePatch.PatchSplits>0&&!patchResult.Text.Contains("Анна закрыла дверь."),"Split patches lost corrections or damaged protected groups");
            var partialRoles=new Fixture{OmitRoleOnce=true};string partialRolesFolder=Path.Combine(root,"partial-roles");
            var recoveredRoles=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,partialRolesFolder,new SignificanceSession(partialRolesFolder,partialRoles,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(recoveredRoles)&&partialRoles.RoleSubsetRequests>0,"Missing attribution rows were not recovered with a narrower request");
            var sourceRoles=new Fixture{InvalidSourceRoleContext=true};string sourceRolesFolder=Path.Combine(root,"source-role-context");
            var recoveredSourceRoles=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,sourceRolesFolder,new SignificanceSession(sourceRolesFolder,sourceRoles,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(recoveredSourceRoles)&&sourceRoles.SourceRoleContextRecoveries>0,"Invalid singleton source evidence was not recovered with strictly validated local context");
            var coverageReview=new Fixture{DisputeCoverage=true,InjectWrongRole=true};string coverageReviewFolder=Path.Combine(root,"coverage-review");
            var coverageReviewed=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,coverageReviewFolder,new SignificanceSession(coverageReviewFolder,coverageReview,default),initial,null,null,default,null);
            assert(ResultReadiness.Ready(coverageReviewed)&&coverageReview.CoverageRechecks>0&&coverageReview.Patches>0&&!coverageReviewed.Text.Contains("Анна закрыла дверь."),"False missing coverage skipped subsequent role verification or did not recover");
            var realMissing=new Fixture{DisputeCoverage=true,PersistentMissingCoverage=true};string realMissingFolder=Path.Combine(root,"confirmed-missing");
            var confirmedMissing=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,realMissingFolder,new SignificanceSession(realMissingFolder,realMissing,default),initial,null,null,default,null);
            assert(!ResultReadiness.Ready(confirmedMissing)&&realMissing.CoverageRechecks>0,"Confirmed missing coverage was silently accepted");
            var stalled=new Fixture{InjectWrongRole=true,RefusePatch=true};string stalledFolder=Path.Combine(root,"stalled-repair");
            var unfinished=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,stalledFolder,new SignificanceSession(stalledFolder,stalled,default),initial,null,null,default,null);
            assert(!ResultReadiness.Ready(unfinished)&&stalled.Patches==1,"Unchanged correction entered repeated paid verification or was accepted");
            var oversized=new Fixture{ForceOriginal=true};string volumeFolder=Path.Combine(root,"bounded-volume");
            var volumeResult=await FragmentRetelling.Run(book,LogicalBlocks.Build(book),[],citations,volumeFolder,new SignificanceSession(volumeFolder,oversized,default),initial,null,null,default,null);
            assert(!ResultReadiness.Ready(volumeResult)&&File.Exists(Path.Combine(volumeFolder,"50","safe-fragments","budget-correction.json")),"Volume failure was accepted or automatic budget correction not attempted");
            assert(oversized.Graphs==1&&oversized.Writes<=9,"Volume recovery repeated graph extraction or entered an unbounded loop");
        });
    }
    sealed class Fixture:IKinshipModel{
        public int Calls,Graphs,Writes,Fidelities,Patches,RoleSubsetRequests,FindingRepairs,AuditSplits,DecisionSplits,FidelitySplits,PatchSplits;public bool Reject,InjectWrongRole,ForceOriginal,OmitProjectionOnce,RefusePatch,OmitRoleOnce,InvalidFidelityEvidence,SplitAudit,OversizeAdjudication,OversizeFidelity,OversizePatch;public CancellationTokenSource? CancelAudit;public List<int> ProjectionSizes=new();
        public bool InvalidSourceRoleContext;public int SourceRoleContextRecoveries;
        public bool DisputeCoverage,PersistentMissingCoverage;public int CoverageRechecks;
        public bool CheckLinkBudget;
        public List<(int Index,int Targets)> LinkBatches=new();
        public Task<ContextBudget> GetBudgetAsync(CancellationToken token)=>Task.FromResult(
            CheckLinkBudget ? new ContextBudget(32768,16384,1024,false) : new ContextBudget(32768,4096,1024,false));
        public Task<int> CountAsync(string system,string input,CancellationToken token){
            if(!CheckLinkBudget || system!=FragmentProtocol.LinkIds)return Task.FromResult(500);
            using var json=System.Text.Json.JsonDocument.Parse(input);
            return Task.FromResult(json.RootElement.GetProperty("index").GetArrayLength()>4 ? 15725 : 15360);
        }
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject)throw new InvalidOperationException("A cached request was repeated");Calls++;
            using var doc=System.Text.Json.JsonDocument.Parse(input);var root=doc.RootElement;
            string First(string s)=>s[..(s.IndexOf('.')+1)];object answer;
            if(system==FragmentProtocol.GraphIds){Graphs++;answer=new{anchors=root.GetProperty("source").EnumerateArray().Select((u,i)=>new FragmentAnchor("a"+i,First(u.GetProperty("quotes")[0].GetProperty("text").GetString()!),"action","actual",9,true,[new(u.GetProperty("id").GetString()!,u.GetProperty("quotes")[0].GetProperty("id").GetString()!)],[])).ToArray(),corrections=Array.Empty<FragmentCorrection>()};}
            else if(system==FragmentProtocol.LinkIds){LinkBatches.Add((root.GetProperty("index").GetArrayLength(),root.GetProperty("targets").GetArrayLength()));answer=new FragmentLinkProposals([]);}
            else if(system==FragmentProjectionPlanning.Prompt){var choices=root.GetProperty("targets").EnumerateArray().Select(a=>new FragmentMeaningChoice(a.GetProperty("id").GetString()!,"compact",a.GetProperty("Text").GetString()!,"Основное действие тестового эпизода.",[],a.GetProperty("evidence").EnumerateArray().Select(e=>e.GetProperty("id").GetString()!).ToArray())).ToArray();ProjectionSizes.Add(choices.Length);if(OmitProjectionOnce&&choices.Length>1){choices=choices[..^1];OmitProjectionOnce=false;}answer=new FragmentMeaningChoices(choices);}
            else if(system==FragmentProtocol.Edit){Writes++;var editInput=root.TryGetProperty("original",out var originalInput)?originalInput:root;answer=new FragmentEdit(editInput.GetProperty("source").EnumerateArray().Select(u=>{
                string[] sentences=System.Text.RegularExpressions.Regex.Matches(u.GetProperty("text").GetString()!,@"[^.]+\.").Select(m=>m.Value.Trim()).ToArray();
                string compact=ForceOriginal?u.GetProperty("text").GetString()!:Enumerable.Range(1,sentences.Length).Select(n=>string.Join(" ",sentences.Take(n))).OrderBy(s=>Math.Abs(s.Length-u.GetProperty("target").GetInt32())).First();if(InjectWrongRole)compact=compact.Replace("Борис закрыл дверь.","Анна закрыла дверь.");return new FragmentReplacement(u.GetProperty("Id").GetString()!,compact){Sources=[u.GetProperty("Id").GetString()!]};
            }).ToArray());}
            else if(system.StartsWith(FragmentProtocol.Audit)){if(CancelAudit!=null){CancelAudit.Cancel();token.ThrowIfCancellationRequested();}if(SplitAudit&&(root.GetProperty("required").GetArrayLength()>1||root.GetProperty("original").GetArrayLength()>2)){AuditSplits++;throw new StoryBudgetException(30000,20480);}bool review=system.Contains("DISPUTED COVERAGE REVIEW");if(review)CoverageRechecks++;answer=new FragmentAudit(root.GetProperty("required").EnumerateArray().Select(a=>new FragmentCoverage(a.GetProperty("Id").GetString()!,DisputeCoverage&&(!review||PersistentMissingCoverage)?"missing":"present",root.GetProperty("editedEvidence").EnumerateArray().SelectMany(u=>u.GetProperty("quotes").EnumerateArray()).First(q=>q.GetProperty("text").GetString()==a.GetProperty("Text").GetString()).GetProperty("id").GetString()!)).ToArray(),[]);}
            else if(system==FragmentProtocol.Adjudicate){if(OversizeAdjudication&&root.GetProperty("edited").GetArrayLength()>1){DecisionSplits++;throw new StoryBudgetException(30000,20480);}var findings=RetellingProtocol.Parse<FragmentFinding[]>(root.GetProperty("findings").GetRawText());answer=new FragmentAudit([],findings);}
            else if(system==FragmentProtocol.Patch){if(OversizePatch&&root.GetProperty("allowedGroups").GetArrayLength()>1){PatchSplits++;throw new StoryBudgetException(30000,20480);}Patches++;var previous=RetellingProtocol.Parse<FragmentEdit>(root.GetProperty("previous").GetRawText());var allowed=root.GetProperty("allowedGroups").EnumerateArray().Select(g=>g.GetProperty("Id").GetString()).ToHashSet();answer=new FragmentEdit(previous.Replacements.Where(r=>allowed.Contains(r.Id)).Select(r=>RefusePatch?r:r with{Text=r.Text.Replace("Анна закрыла дверь.","Борис закрыл дверь.")}).ToArray());}
            else if(system.StartsWith(FragmentProtocol.SourceRoles)){
                if(system.Contains("PROTOCOL REPAIR"))answer=root.GetProperty("previous").Clone();
                else if(InvalidSourceRoleContext){
                    var units=root.GetProperty("original").EnumerateArray().ToArray();string target=root.GetProperty("targets")[0].GetString()!;
                    var owner=units.Single(u=>u.GetProperty("quotes").EnumerateArray().Any(q=>q.GetProperty("id").GetString()==target));
                    string unit=owner.GetProperty("id").GetString()!;
                    bool invalid=units.Length>1;if(!invalid)SourceRoleContextRecoveries++;
                    answer=new FragmentSourceRoles([new(unit,target,"исходный участник","certain",[new(unit,invalid?"q99999":target)])]);
                }else answer=new FragmentSourceRoles([]);
            }
            else if(system==FragmentProtocol.Attribution){Fidelities++;answer=new FragmentRoleResult(root.GetProperty("editedEvidence").EnumerateArray().SelectMany(u=>u.GetProperty("quotes").EnumerateArray()).Select(q=>{
                string text=q.GetProperty("text").GetString()!;var original=root.GetProperty("original").EnumerateArray().SelectMany(u=>u.GetProperty("quotes").EnumerateArray().Select(s=>(Unit:u.GetProperty("id").GetString()!,Quote:s))).First(s=>s.Quote.GetProperty("text").GetString()==text.Replace("Анна закрыла дверь.","Борис закрыл дверь."));
                return new FragmentRoleClaim(q.GetProperty("id").GetString()!,"исходный участник","участник пересказа",text.Contains("Анна закрыла дверь.")?"changed":"supported","Сопоставлено с исходным предложением.",[new(original.Unit,original.Quote.GetProperty("id").GetString()!)]);
            }).ToArray());var roles=(FragmentRoleResult)answer;var full=new FragmentEvidenceIndex(root.GetProperty("edited").EnumerateArray().ToDictionary(r=>r.GetProperty("Id").GetString()!,r=>r.GetProperty("Text").GetString()!),"t");if(roles.Claims.Length<full.Quotes.Length)RoleSubsetRequests++;if(OmitRoleOnce&&roles.Claims.Length>1){answer=roles with{Claims=roles.Claims[..^1]};OmitRoleOnce=false;}}
            else if(system.Contains("TARGETED EVIDENCE REPAIR")){FindingRepairs++;var f=RetellingProtocol.Parse<FragmentFinding>(root.GetProperty("invalidFinding").GetRawText());var q=root.GetProperty("original").GetProperty("original").EnumerateArray().Single(u=>u.GetProperty("id").GetString()==f.Units[0]).GetProperty("quotes").EnumerateArray().First(q=>q.GetProperty("text").GetString()!.Contains("Борис закрыл дверь."));answer=new FragmentFidelityResult([f with{Evidence=[new(f.Units[0],q.GetProperty("id").GetString()!)]}]);}
            else if(system.StartsWith(FragmentProtocol.Fidelity)&&system.Contains("PROTOCOL REPAIR"))answer=root.GetProperty("previous").Clone();
            else if(system==FragmentProtocol.Fidelity){if(OversizeFidelity&&root.GetProperty("edited").GetArrayLength()>1){FidelitySplits++;throw new StoryBudgetException(30000,20480);}Fidelities++;var bad=root.GetProperty("edited").EnumerateArray().Where(r=>r.GetProperty("Text").GetString()!.Contains("Анна закрыла дверь.")).ToArray();answer=new FragmentAudit([],bad.Select(r=>{
                string id=r.GetProperty("Id").GetString()!;var quote=root.GetProperty("original").EnumerateArray().Single(u=>u.GetProperty("id").GetString()==id).GetProperty("quotes").EnumerateArray().First(q=>q.GetProperty("text").GetString()!.Contains("Борис закрыл дверь."));
                return new FragmentFinding([id],"fidelity","Дверь закрыл Борис, а не Анна.",[new(id,InvalidFidelityEvidence?"q99999":quote.GetProperty("id").GetString()!)]);
            }).ToArray());}
            else throw new InvalidOperationException(system);
            return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(answer,new System.Text.Json.JsonSerializerOptions{PropertyNamingPolicy=System.Text.Json.JsonNamingPolicy.CamelCase}));
        }
    }
}

