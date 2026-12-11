// Обзор проверяется на перестановке материала между частями книги. Восстановление исходного порядка
// слов и отрицания служит контролем точности цитат.

using System.Text.Json;
using BookForm;

static class AboutChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert,BookDocument book,TextChunk[] chunks,KinshipGraph people,EventGraph events){
        NarrativeObligation[] anchors=[new("a","overview","Анна предупредила Бориса.",[],[],0,""),new("b","overview","Борис спас детей.",[],[],0,"")];
        RetellingParagraph[] prose=[new("Анна предупредила Бориса. Борис спас детей.",["source"]),new("Они вернулись домой.",["source"])];
        var verdict=new AboutContentVerdict([new("a",1,"present","Анна предупредила Бориса"),new("b",1,"present","Борис спас детей")],[new(1,[],[]),new(2,["b"],[])]);
        await test("overview_global_coverage_preserves_moved_anchors_and_checks_every_paragraph",()=>{
            var draft=AboutContentAudit.Select(prose,verdict,anchors,["source"]);
            assert(draft.Paragraphs.All(p=>p.IntegrityChecked)&&draft.Paragraphs[0].Covered.SequenceEqual(new[]{"a","b"}),"Merged anchors rejected or coverage lost");
            var bad=AboutContentAudit.Select(prose,verdict with{Paragraphs=[verdict.Paragraphs[0],new(2,[],["Неподтверждённый исход"])]},anchors,["source"]);
            assert(!bad.Paragraphs[1].IntegrityChecked,"Paragraph without a plan anchor escaped factual audit");
            var fake=AboutContentAudit.Select(prose,verdict with{Coverage=[verdict.Coverage[0],new("b",2,"present","Борис спас детей")]},anchors,["source"]);
            assert(!fake.Paragraphs[1].IntegrityChecked&&!fake.Paragraphs.Where(p=>p.IntegrityChecked).SelectMany(p=>p.Covered).Contains("b"),"Quote from another paragraph accepted");
            foreach(var malformed in new[]{verdict with{Coverage=[verdict.Coverage[0],verdict.Coverage[0]]},verdict with{Paragraphs=[verdict.Paragraphs[0]]},verdict with{Coverage=[verdict.Coverage[0],new("unknown",1,"present","Борис")]}}){
                try{AboutContentAudit.Validate(malformed,2,anchors);throw new Exception("Incomplete/unknown audit accepted");}catch(JsonException){}
            }
            return Task.CompletedTask;
        });
        await test("overview_exact_sentence_spans_allow_omission_but_preserve_word_order_and_negation",()=>{
            const string text="Анна предупредила Бориса. Он собрал вещи. Борис спас детей: они вернулись.";
            assert(RetellingVariantGate.Supports(text,"Анна предупредила Бориса. Борис спас детей.",true),"Exact sentence excerpts rejected");
            foreach(string quote in new[]{"Борис спас детей. Анна предупредила Бориса.","Анна предупредила Бориса. Борис не спас детей.","Анна Бориса. Борис спас детей."})
                assert(!RetellingVariantGate.Supports(text,quote,true),"Changed meaning or skipped internal words accepted");
            var draft=AboutContentAudit.Select([new(text,["source"])],
                new([new("a",1,"present","Анна предупредила Бориса. Борис спас детей.")],[new(1,[],[])]),
                [anchors[0]],["source"]);
            assert(draft.Paragraphs.Single().IntegrityChecked,"Whole-overview gate did not accept exact sentence spans");
            return Task.CompletedTask;
        });
        await test("significance_reuses_paid_response_across_prompt_line_endings",async()=>{
            string folder=Path.Combine(root,"line-ending-cache"),stage="fixture";var input=new{mode="fixture"};
            string prompt=AboutContentAudit.Prompt;
            string legacy=prompt.Contains('\r')?prompt.ReplaceLineEndings("\n"):prompt.ReplaceLineEndings("\r\n");
            string prefix=Path.Combine(folder,"requests",stage+"-"+ResultStore.Hash(legacy+"\n"+SignificanceSession.Serialize(input))[..24]);
            const string raw="{\"coverage\":[],\"paragraphs\":[]}";
            ResultStore.Text(prefix+".response.json",raw);
            var session=new SignificanceSession(folder,new AboutModel{Reject=true},default);
            assert(await session.Request(stage,prompt,input)==raw,"Equivalent prompt repeated paid request");
            assert(!Directory.GetFiles(Path.Combine(folder,"requests"),"*.request.json").Any(),"Cached reuse created a new generation request");
        });
        await test("overview_missing_global_anchor_cannot_pass_final_audit",async()=>{
            var draft=AboutContentAudit.Select(prose,verdict with{Coverage=[verdict.Coverage[0],new("b",0,"missing","")],Paragraphs=[new(1,[],[]),new(2,[],[])]},anchors,["source"]);
            var result=new RetellingResult("v","book","hash","about",10000,5500,1,1,false,[new("whole","whole",5500,draft.Paragraphs,draft.IntegrityIssues,true){IntegrityVerified=true}],[],[],[]);
            var audit=await RetellingFinalAudit.Run(result,anchors,Path.Combine(root,"missing-global"),(_,_,_)=>Task.FromResult("{\"summary\":\"fixture\",\"issues\":[]}"),default,null);
            assert(audit.Complete&&!audit.Passed&&audit.Missing.SequenceEqual(new[]{"b"}),"Global omission passed");
        });
        await test("overview_writer_schema_allows_established_identity_citations",()=>{
            var input=new{source=new[]{new{id="source"}},obligations=anchors,paragraphCount=2,identityContext=new[]{new AboutIdentity("identity:r1","Анна — сестра Бориса",[],"fixture")}};
            using var schema=JsonDocument.Parse(JsonSerializer.Serialize(StoryProtocol.Schema(SignificanceAbout.WritePrompt,JsonSerializer.Serialize(input))));
            var allowed=schema.RootElement.GetProperty("properties").GetProperty("paragraphs").GetProperty("items").GetProperty("properties").GetProperty("sources").GetProperty("items").GetProperty("enum").EnumerateArray().Select(x=>x.GetString()).ToArray();
            assert(allowed.Contains("identity:r1")&&allowed.Contains("a")&&allowed.Contains("source"),"Writer cannot cite established relationships");
            return Task.CompletedTask;
        });
        async Task<RetellingResult> Run(string folder,AboutModel model){
            string savedFolder=SignificanceRetelling.Folder(folder,people,events,"Fixture","fake");
            var session=new SignificanceSession(savedFolder,model,default);var logical=LogicalBlocks.Build(book);
            var cards=await SignificancePreparation.Load(book,chunks,folder,savedFolder,people,events,"Fixture","fake",logical,session,null,default);
            var (objects,units,citations)=SignificancePlanning.Catalog(book,chunks,cards,people,events,logical);
            var outline=await SignificancePreparation.Outline(cards,session,default);
            var ratings=await SignificancePreparation.Rate(objects,outline,citations,savedFolder,session,null,default);
            var initial=new RetellingResult(SignificanceProtocol.Version,ResultStore.BookId(book),RetellingAnalysis.Fingerprint(people,events,SignificanceProtocol.Version),"about",book.Text.Length,5500,0,0,false,[],[],[],[]);
            return await SignificanceAbout.Run(book,cards,objects,ratings,outline,citations,savedFolder,session,initial,null,null,null,default,people);
        }
        await test("overview_failed_resume_keeps_latest_and_corrected_contract_reuses_seed",async()=>{
            string folder=Path.Combine(root,"about-resume");var failing=new AboutModel{Overlong=true};
            var rejected=await Run(folder,failing);assert(!rejected.Complete&&failing.Writes==2,"Expected bounded two overlong drafts");
            failing.Reject=true;var replay=await Run(folder,failing);
            assert(replay.Text==rejected.Text&&failing.Writes==2,"Resume rolled back or regenerated failed draft");
            string significance=SignificanceRetelling.Folder(folder,people,events,"Fixture","fake");
            string work=Path.Combine(significance,"about","whole-book-v3"),editing=Directory.GetDirectories(Path.Combine(work,"editing")).Single();
            Directory.Move(editing,editing+"-old-contract");
            var repaired=new AboutModel();var restored=await Run(folder,repaired);
            assert(restored.Complete&&restored.Integrity?.Passed==true&&repaired.Writes==1,"Contract correction failed to reuse/recheck seed with one rewrite");
            assert(repaired.RevisionActual==rejected.Actual&&repaired.CharactersToRemove==rejected.Actual-5500,"Measured compression guidance missing");
            assert(repaired.Inner.Preparations==0&&repaired.Inner.Ratings==0,"Finished book analysis regenerated");
            repaired.Reject=true;assert((await Run(folder,repaired)).Text==restored.Text,"Completed result changed on replay");
        });
        await test("overview_interrupted_after_first_draft_resumes_remaining_revision",async()=>{
            string folder=Path.Combine(root,"about-interrupted");var model=new AboutModel{Overlong=true,InterruptSecondWrite=true};
            try{await Run(folder,model);throw new Exception("Expected interruption");}catch(IOException){}
            model.Overlong=false;model.InterruptSecondWrite=false;var restored=await Run(folder,model);
            assert(restored.Complete&&model.Writes==2,"Remaining revision stranded or first draft regenerated");
        });
        await test("overview_local_repair_preserves_untouched_prose_and_rejects_invalid_edits",()=>{
            RetellingParagraph[] original=[new("Ошибка. "+new string('я',2700)+".",["s"]),new(new string('б',2750)+".",["t"])];
            var repaired=AboutRepair.Apply(original,new([new(1,"Ошибка.","Факт.")]),[1]);
            assert(repaired[1]==original[1]&&repaired[0].Text=="Факт."+original[0].Text[7..],"Unflagged prose changed");
            foreach(var edits in new[]{
                new AboutTextEdits([new(2,"б","в")]),new([new(1,"Не было.","Факт.")]),
                new([new(1,"Ошибка.","Факт."),new(1,"Ошибка","Другое")]),new([new(1,"Ошибка.","Ошибка.")]),
                new([new(1,"Ошибка.","Две\nстроки")]),new([new(1,original[0].Text,"Коротко.")])}){
                try{AboutRepair.Apply(original,edits,[1]);throw new Exception("Invalid edit admitted");}catch(InvalidDataException){}
            }
            var audit=new AboutContentVerdict([], [new(1,[],["Причина"]),new(2,["a"],[])]);
            var report=new RetellingIntegrityReport(true,false,2,2,["a"],[new("w","window",[1,2],"", [new("uncertain",[1,2],"Хронология",[])],true)],
                [new("error",[2],"Каскад",[])]);
            assert(AboutRepair.Findings(audit,report).Length==2,"Cascade polluted local repair targets");
            return Task.CompletedTask;
        });
        await test("overview_local_repair_fixes_verified_draft_without_regenerating_book_or_valid_paragraphs",async()=>{
            string folder=Path.Combine(root,"about-local");var model=new AboutModel{ContentDefect=true};
            var repaired=await Run(folder,model);
            assert(repaired.Complete&&repaired.Integrity?.Passed==true&&model.Repairs==1&&model.Writes==2,"Localized repair did not complete");
            string significance=SignificanceRetelling.Folder(folder,people,events,"Fixture","fake");
            string editing=Directory.GetDirectories(Path.Combine(significance,"about","whole-book-v3","editing")).Single();
            var original=ResultStore.Read<RetellingResult>(Path.Combine(editing,"draft-1","result.json"));
            assert(original.Parts[0].Paragraphs.Skip(1).Select(p=>p.Text).SequenceEqual(repaired.Parts[0].Paragraphs.Skip(1).Select(p=>p.Text)),"Unflagged paragraphs rewritten");
            model.Reject=true;
            assert((await Run(folder,model)).Text==repaired.Text&&model.Repairs==1,"Replay spent a second repair or rolled back");
        });
        await test("overview_failed_local_repair_is_retained_without_retry_loop",async()=>{
            string folder=Path.Combine(root,"about-local-failed");var model=new AboutModel{ContentDefect=true,RepairWrong=true};
            var failed=await Run(folder,model);
            assert(!failed.Complete&&failed.Integrity?.Complete==true&&model.Repairs==1,"Invalid repaired content passed");
            model.Reject=true;
            assert((await Run(folder,model)).Text==failed.Text&&model.Repairs==1,"Failed repair triggered another request");
        });
        await test("overview_local_repair_resumes_incomplete_verification_without_rewriting",async()=>{
            string folder=Path.Combine(root,"about-local-audit");var model=new AboutModel{ContentDefect=true,FailRepairAudit=true};
            var pending=await Run(folder,model);
            assert(pending.Integrity?.Complete==false&&model.Repairs==1,"Verifier interruption lost repair");
            var repaired=await Run(folder,model);
            assert(repaired.Complete&&model.Repairs==1&&model.Writes==2,"Verification recovery regenerated prose");
        });

        await test("overview_incomplete_verification_does_not_spend_a_rewrite",async()=>{
            string folder=Path.Combine(root,"about-incomplete-verification");var model=new AboutModel{Overlong=true};model.Inner.FailFinalOnce=true;
            var pending=await Run(folder,model);
            assert(pending.Integrity?.Complete==false&&model.Writes==1,"A failed verifier triggered paid prose revision");
            model.Overlong=false;var restored=await Run(folder,model);
            assert(restored.Complete&&model.Writes==2,"Verification resume lost first draft or skipped remaining revision");
        });
    }
    sealed class AboutModel:IKinshipModel
    {
        public SelectionModel Inner=new();public bool Overlong,Reject,InterruptSecondWrite,ContentDefect,RepairWrong,FailRepairAudit;public int Writes,Repairs,RevisionActual,CharactersToRemove;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject)throw new Exception("Unexpected uncached request");
            if(system==AboutRepair.Prompt){
                JsonSerializer.Serialize(StoryProtocol.Schema(system,input));Repairs++;
                if(FailRepairAudit){FailRepairAudit=false;Inner.FailFinalOnce=true;}
                return Task.FromResult(JsonSerializer.Serialize(new AboutTextEdits([new(1,"Ошибочное утверждение.",RepairWrong?"Ошибочное действие.":"Подтверждённое утверждение.")]),new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));}
            if(system==AboutContentAudit.Prompt&&ContentDefect)return Audit();
            async Task<string> Audit(){
                var audit=RetellingProtocol.Parse<AboutContentVerdict>(await Inner.ExtractAsync(system,input,token));
                using var parsed=JsonDocument.Parse(input);
                var rows=parsed.RootElement.GetProperty("paragraphs").EnumerateArray().ToArray();
                return JsonSerializer.Serialize(audit with{Paragraphs=audit.Paragraphs.Select((p,i)=>rows[i].GetProperty("Text").GetString()!.Contains("Ошибочное")?p with{Problems=["Неподтверждённое утверждение."]}:p).ToArray()},new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
            }
            if(system!=SignificanceAbout.WritePrompt)return Inner.ExtractAsync(system,input,token);
            if(InterruptSecondWrite&&Writes==1)throw new IOException("Fixture interruption before second writer response");
            Writes++;using var doc=JsonDocument.Parse(input);var d=doc.RootElement;
            var revision=d.GetProperty("revision");if(revision.ValueKind!=JsonValueKind.Null){RevisionActual=revision.GetProperty("actual").GetInt32();CharactersToRemove=revision.GetProperty("charactersToRemove").GetInt32();}
            var rows=d.GetProperty("obligations").EnumerateArray().ToArray();int size=((Overlong?8000+Writes*100:5500)-2*(rows.Length-1))/rows.Length;
            return Task.FromResult(JsonSerializer.Serialize(new{paragraphs=rows.Select((r,i)=>new{text=((ContentDefect&&i==0?"Ошибочное утверждение. ":"")+"Черновик "+Writes+". "+r.GetProperty("Text").GetString()+" "+new string('я',size))[..(size-1)]+".",sources=new[]{r.GetProperty("Id").GetString()!}})}));
        }
    }
}
