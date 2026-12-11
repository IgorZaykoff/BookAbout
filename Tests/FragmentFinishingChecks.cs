// Проверяет финальные исправления и решение о допустимом объёме. Согласованный объём не отменяет
// проверку смысла и источников.

using BookForm;
using System.Text.Json;

static class FragmentFinishingChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        var text="Анна спрятала письмо. Борис потребовал письмо. Анна призналась: письмо у неё по приказу начальника.\n\nБорис: Верни его!\nАнна: Нет.\n";
        var structure=BookStructure.FromText(text);var book=new BookDocument("fixture.txt","Тест","",text,"",structure.Paragraphs,structure.Boundaries);
        var logical=LogicalBlocks.Build(book);var units=FragmentGraph.Units(book,logical);
        var paragraphs=new[]{new RetellingParagraph("Анна спрятала письмо. Борис потребовал его.",[units[0].Id]){IntegrityChecked=true},new RetellingParagraph("Борис: Верни его! Анна: Нет.",units.Skip(1).Select(u=>u.Id).ToArray()){IntegrityChecked=true}};
        var result=new RetellingResult(SignificanceProtocol.Version,ResultStore.BookId(book),"fixture","75",text.Length,100,1,1,true,[new("part","",100,paragraphs,[],true){IntegrityVerified=true}],[],[],[]){IntegrityPolicy=FragmentProtocol.VerificationPolicy,Integrity=new(true,true,2,2,[],[],[])};
        // Fixture target follows its accepted text, independently of source ratio.
        result=result with{Target=result.Actual};
        await test("volume_approval_is_exact_and_never_waives_meaning_checks",()=>{
            var outside=result with{Target=1};
            var approved=outside with{VolumeApproval=new(VolumeApproval.Fingerprint(outside),DateTimeOffset.UtcNow,"Явное согласие пользователя")};
            assert(!ResultReadiness.Ready(outside)&&ResultReadiness.Ready(approved),"Exact approval not applied");
            assert(!ResultReadiness.Ready(approved with{Target=2}),"Approval survives target change");
            assert(!ResultReadiness.Ready(approved with{Parts=[approved.Parts[0] with{Paragraphs=[paragraphs[0] with{Text="Иной текст"}]}]}),"Approval survives text change");
            assert(!ResultReadiness.Ready(approved with{Integrity=approved.Integrity! with{Passed=false}}),"Approval waives meaning verification");
            return Task.CompletedTask;
        });
        var batch=FragmentFinishing.Plan(book,logical,result).Single();var index=new FragmentEvidenceIndex(units.ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]));
        string q=index.Quotes.First(q=>q.Text.Contains("приказу")).Id;
        var proposal=new FragmentFinishing.Proposal([new("Письмо у Анны по приказу начальника",[q],[],"missing")],[new(batch.Rows[0].Id,"Анна по приказу начальника скрыла письмо.","meaning","Вернуть раскрытие",[q])]);
        await test("luna_production_reasoning_is_full_and_economy_is_explicit",()=>{
            using var http=new HttpClient();using var production=new KinshipModel(http,"GPT API",StageModels.Luna,"");using var experiment=new KinshipModel(http,"GPT API",StageModels.Luna,"",economicalExperiment:true);
            assert(!production.FastExtraction(FragmentFinishing.EditPrompt)&&!production.FastExtraction(FragmentProtocol.Edit)&&!production.FastExtraction(StoryProtocol.Instructions),"Production Luna silently disables reasoning");
            assert(experiment.FastExtraction(FragmentFinishing.EditPrompt)&&!experiment.FastExtraction(FragmentFinishing.CheckPrompt),"Experiment economy leaked into verification");
            assert(production.CloudAnswerTokens==16384&&experiment.CloudAnswerTokens==8192,"Production reasoning has no extra answer allowance or experiment costs changed");return Task.CompletedTask;
        });
        await test("finishing_repairs_only_unambiguous_exact_quote_addresses_locally",()=>{
            var quoted=proposal with{Patches=[proposal.Patches[0] with{Evidence=[index.Quotes.Single(x=>x.Id==q).Text]}]};
            assert(FragmentFinishing.AddressExactQuotes(quoted,index).Patches[0].Evidence.Single()==q,"Exact unique quote was not recovered");
            var duplicate=new FragmentEvidenceIndex(new Dictionary<string,string>{{"u1","Анна. Привет."},{"u2","Анна. Пока."}});
            var ambiguous=proposal with{Patches=[proposal.Patches[0] with{Evidence=["Анна."]}]};
            assert(FragmentFinishing.AddressExactQuotes(ambiguous,duplicate).Patches[0].Evidence.Single()=="Анна.","Ambiguous speaker label was guessed");return Task.CompletedTask;
        });
        await test("finishing_preserves_untouched_and_source_provenance",()=>{
            var applied=FragmentFinishing.Apply(result,batch,proposal,index);
            assert(applied.Parts[0].Paragraphs[1]==paragraphs[1],"Unchanged paragraph mutated");
            assert(applied.Parts[0].Paragraphs[0].Sources.Contains(index.Quotes.Single(x=>x.Id==q).Unit),"Restored evidence has no reader source link");
            assert(ResultReadiness.TransitionsCurrent(applied),"Continuity fingerprints stale");return Task.CompletedTask;
        });
        await test("finishing_rejects_unproven_or_unrepaired_revelation",()=>{
            foreach(var bad in new[]{proposal with{Patches=[]},proposal with{Patches=[proposal.Patches[0] with{Evidence=["q99999"]}]},proposal with{Patches=[proposal.Patches[0] with{Id=batch.Rows[0].Id+"missing"}]}}){
                bool rejected=false;try{FragmentFinishing.Validate(bad,batch,index);}catch(InvalidDataException){rejected=true;}assert(rejected,"Invalid patch accepted");
            }return Task.CompletedTask;
        });
        await test("finishing_preserves_dramatic_lines_without_touching_neighbors",()=>{
            var drama=new FragmentFinishing.Proposal([],[new(batch.Rows[1].Id,"Борис: Верни его!\nАнна: Нет.","drama","Разделить говорящих",[index.Quotes.Last().Id])]);
            var applied=FragmentFinishing.Apply(result,batch,drama,index);
            assert(applied.Parts[0].Paragraphs.Length==3&&applied.Parts[0].Paragraphs[0]==paragraphs[0],"Line split damaged neighboring prose");
            assert(applied.Integrity!.ParagraphsTotal==3,"Verification count not updated");return Task.CompletedTask;
        });
        await test("finishing_fb2_preserves_verse_ids_and_separates_prose",()=>{
            System.Xml.Linq.XNamespace ns="http://www.gribuser.ru/xml/fictionbook/2.0";var section=new System.Xml.Linq.XElement(ns+"section");
            Fb2Export.AppendParagraph(section,new("Песня",[]){Heading=true},"h");
            Fb2Export.AppendParagraph(section,new("Первая строка",[]){FormatKind="verse"},"v1");
            Fb2Export.AppendParagraph(section,new("Вторая строка",[]){FormatKind="verse"},"v2");
            Fb2Export.AppendParagraph(section,new("Герой: Пора!",[]),"p1");
            assert(section.Elements(ns+"poem").Count()==1&&section.Descendants(ns+"v").Select(v=>(string?)v.Attribute("id")).SequenceEqual(new[]{"v1","v2"}),"Poem structure or reader IDs lost");
            assert(section.Elements(ns+"p").Single().Value=="Герой: Пора!"&&section.Element(ns+"title")!=null,"Speaker or heading swallowed by verse");return Task.CompletedTask;
        });
        await test("finishing_transaction_rejects_failed_check_and_resumes_without_api",async()=>{
            string folder=Path.Combine(root,"failed");var fake=new Fake(proposal,false);var session=new SignificanceSession(folder,fake,default);
            bool rejected=false;try{await FragmentFinishing.Run(book,logical,result,folder,session,null,default);}catch(InvalidDataException){rejected=true;}
            assert(rejected&&fake.Calls==5&&!File.Exists(Path.Combine(folder,"result.json"))&&Directory.GetFiles(Path.Combine(folder,"finishing",FragmentFinishing.Policy),"*.json").Length>=2,"Rejected prose was published or the intended independent check was not reached");int calls=fake.Calls;
            try{await FragmentFinishing.Run(book,logical,result,folder,session,null,default);}catch(InvalidDataException){}
            assert(fake.Calls==calls,"Unchanged failed proposal incurred repeated charges");
        });
        await test("finishing_accepted_revision_is_reused_without_api",async()=>{
            string folder=Path.Combine(root,"accepted");var fake=new Fake(proposal,true);var session=new SignificanceSession(folder,fake,default);
            var revised=await FragmentFinishing.Run(book,logical,result,folder,session,null,default);int calls=fake.Calls;
            var cached=await FragmentFinishing.Run(book,logical,revised,folder,session,null,default);
            assert(calls==2&&fake.Calls==calls&&cached.Text==revised.Text&&ResultReadiness.Ready(cached),"Accepted finishing not reusable");
            // Replaying the old input also reuses both paid responses.
            var replay=await FragmentFinishing.Run(book,logical,result,folder,session,null,default);
            assert(fake.Calls==calls&&replay.Text==revised.Text,"Original-input replay paid again");
        });
        await test("finishing_tightens_only_expanded_patches_and_reuses_them",async()=>{
            var expanded=proposal with{Patches=[proposal.Patches[0] with{Text=new string('я',250)}]};
            string folder=Path.Combine(root,"tightening");var fake=new Fake(expanded,true,proposal);var session=new SignificanceSession(folder,fake,default);
            var revised=await FragmentFinishing.Run(book,logical,result,folder,session,null,default);
            assert(fake.Calls==4&&revised.Parts[0].Paragraphs[1]==paragraphs[1]&&ResultReadiness.Ready(revised),"Tightening did not retain unaffected prose or independent validation");
            await FragmentFinishing.Run(book,logical,result,folder,session,null,default);assert(fake.Calls==4,"Tightening paid again on resume");
        });
        await test("finishing_calibrates_length_once_without_full_regeneration",async()=>{
            var expanded=proposal with{Patches=[proposal.Patches[0] with{Text=new string('я',250)}]};
            string folder=Path.Combine(root,"calibrated");var fake=new Fake(expanded,true,expanded,proposal);var session=new SignificanceSession(folder,fake,default);
            var revised=await FragmentFinishing.Run(book,logical,result,folder,session,null,default);
            assert(fake.Calls==5&&ResultReadiness.Ready(revised)&&revised.Parts[0].Paragraphs[1]==paragraphs[1],"Calibrated repair changed unrelated text or skipped independent validation");
        });
        await test("finishing_rebalances_expansion_instead_of_starving_the_ending",async()=>{
            var expanded=proposal with{Patches=[proposal.Patches[0] with{Text=new string('я',250)}]};
            string folder=Path.Combine(root,"balanced");var fake=new Fake(expanded,true,expanded,expanded,proposal);var session=new SignificanceSession(folder,fake,default);
            var revised=await FragmentFinishing.Run(book,logical,result,folder,session,null,default);
            assert(fake.Calls==7&&ResultReadiness.Ready(revised)&&revised.Parts[0].Paragraphs[1]==paragraphs[1],"Global balancing changed the ending or missed validation");
        });
    }
    sealed class Fake(FragmentFinishing.Proposal proposal,bool pass,FragmentFinishing.Proposal? compact=null,FragmentFinishing.Proposal? calibrated=null,FragmentFinishing.Proposal? balanced=null):IKinshipModel{
        public int Calls;
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string s,string i,CancellationToken t){Calls++;object value=s.StartsWith("BOOK_FRAGMENT_FINISH_EDIT")?(s.Contains("GLOBAL VOLUME BALANCE")?balanced??proposal:s.Contains("CALIBRATED TIGHTENING")?calibrated??proposal:s.Contains("BOUNDED TIGHTENING")?compact??proposal:proposal):new FragmentFinishing.Verification(proposal.Patches.Select(p=>new FragmentFinishing.Verdict(p.Id,pass,true,pass,pass?"Подтверждено":"Неверная роль")).ToArray(),pass?[]:["Неверная роль"]);return Task.FromResult(JsonSerializer.Serialize(value,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));}
    }

    public static void PublishApproved(string output,string dataRoot,string bookId,string manifestPath,string previewPath){
        var before=ResultStore.Read<RetellingResult>(Path.Combine(output,bookId,"before.json"));
        var entry=LibraryCatalog.LoadIndex(dataRoot).Variants.Where(v=>v.BookId==bookId&&v.Mode==before.Mode&&v.Method=="retelling-significance"&&v.Status=="Готов").OrderByDescending(v=>v.UpdatedUtc).First();
        string path=LibraryCatalog.Resolve(dataRoot,entry.ResultFile),folder=Path.GetDirectoryName(path)!;
        var existing=ResultStore.Read<RetellingResult>(path);
        if(existing.Text!=before.Text)throw new InvalidDataException("Published text changed since approval preview.");
        var book=ResultStore.Read<BookDocument>(Path.Combine(dataRoot,"books",bookId,"book.json"));
        var logical=ResultStore.Read<LogicalBlockIndex>(Path.Combine(Directory.GetParent(folder)!.Parent!.Parent!.FullName,"logical-blocks.json"));
        var batches=FragmentFinishing.Plan(book,logical,before);var units=FragmentGraph.Units(book,logical);
        using var document=JsonDocument.Parse(File.ReadAllText(manifestPath));
        var provenance=document.RootElement.EnumerateArray().ToDictionary(e=>int.Parse(e.GetProperty("Batch").GetString()!),e=>e.GetProperty("File").GetString()!);
        if(provenance.Count!=batches.Length)throw new InvalidDataException("Incomplete approved candidate.");
        var candidate=before;
        foreach(var batch in batches.Reverse()){
            var saved=ResultStore.Read<FragmentFinishing.Accepted>(provenance[batch.Number]);
            FragmentFinishing.Validate(saved.Verification,saved.Proposal);
            if(!FragmentFinishing.Passed(saved.Verification))throw new InvalidDataException("Unverified candidate.");
            var evidence=new FragmentEvidenceIndex(units.Where(u=>u.Start<batch.End&&u.End>batch.Start).ToDictionary(u=>u.Id,u=>book.Text[u.Start..u.End]));
            candidate=FragmentFinishing.Apply(candidate,batch,saved.Proposal,evidence);
        }
        if(candidate.Text.ReplaceLineEndings("\n")!=File.ReadAllText(previewPath).TrimEnd('\r','\n').ReplaceLineEndings("\n"))throw new InvalidDataException("Candidate differs from explicitly approved preview.");
        candidate=FragmentFinishing.RestoreVerse(book,logical,candidate) with{FinishingPolicy=FragmentFinishing.Policy,FinishingSourceHash=ResultStore.Hash(book.Text)};
        candidate=candidate with{VolumeApproval=new(VolumeApproval.Fingerprint(candidate),DateTimeOffset.UtcNow,"Принято пользователем: сохранить качество без дополнительного сокращения.")};
        if(!ResultReadiness.Ready(candidate))throw new InvalidDataException("Other readiness checks failed.");
        ResultStore.Write(Path.Combine(output,bookId,"volume-approval.json"),new{candidate.VolumeApproval,Actual=candidate.Actual,Percent=100d*candidate.Actual/book.Text.Length,Provenance=provenance});
        ResultStore.Write(path,candidate);ResultStore.Text(Path.Combine(folder,"retelling.txt"),candidate.Text);
        ResultStore.Write(Path.Combine(output,bookId,"after.json"),candidate);ResultStore.Text(Path.Combine(output,bookId,"after.txt"),candidate.Text);
        var updated=LibraryCatalog.LoadIndex(dataRoot).Variants.Where(v=>v.BookId==bookId&&v.Method==entry.Method&&v.Mode==entry.Mode).OrderByDescending(v=>v.UpdatedUtc).First();
        var package=Fb2Export.Ensure(dataRoot,updated);
        ResultStore.Write(Path.Combine(output,bookId,"approved-package.json"),package);
        Console.WriteLine(VolumeApproval.Note(candidate));Console.WriteLine(package.ManifestPath);
    }
    public static async Task Live(string output,string dataRoot,string keyPath,bool execute,string? onlyBookId=null){
        Directory.CreateDirectory(output);var library=LibraryCatalog.LoadIndex(dataRoot);
        var selected=library.Variants.Where(v=>v.Method=="retelling-significance"&&v.Mode=="50"&&v.Status=="Готов")
            .Where(v=>onlyBookId==null||v.BookId==onlyBookId).GroupBy(v=>v.BookId).Select(g=>g.OrderByDescending(v=>v.UpdatedUtc).First()).OrderBy(v=>v.Characters).ToArray();
        if(onlyBookId!=null&&selected.Length!=1)throw new InvalidDataException("Requested experiment book not found.");
        string reportPath=Path.Combine(output,"results.json");
        var report=execute&&File.Exists(reportPath)?JsonSerializer.Deserialize<List<object>>(File.ReadAllText(reportPath))!:new List<object>();using var http=new HttpClient{Timeout=Timeout.InfiniteTimeSpan};
        using var inner=new KinshipModel(http,"GPT API",StageModels.Luna,execute?File.ReadAllText(keyPath).Trim():"",economicalExperiment:true);
        var model=new LimitedModel(inner,output,execute);
        foreach(var entry in selected){
            var book=ResultStore.Read<BookDocument>(Path.Combine(dataRoot,"books",entry.BookId,"book.json"));
            string resultPath=LibraryCatalog.Resolve(dataRoot,entry.ResultFile),modeFolder=Path.GetDirectoryName(resultPath)!;
            var original=ResultStore.Read<RetellingResult>(resultPath);var chunkFolder=Directory.GetParent(modeFolder)!.Parent!.Parent!.FullName;
            var logical=ResultStore.Read<LogicalBlockIndex>(Path.Combine(chunkFolder,"logical-blocks.json"));
            var plan=FragmentFinishing.Plan(book,logical,original);
            Console.WriteLine($"{book.Title}: {plan.Length} участков; исходный пересказ {original.Actual} знаков.");
            if(!execute){report.Add(new{book.Title,Batches=plan.Length,Characters=original.Actual,MaxSource=plan.Max(b=>b.End-b.Start),Result=resultPath});continue;}
            string beforePath=Path.Combine(output,entry.BookId,"before.json");if(!File.Exists(beforePath))ResultStore.Write(beforePath,original);
            var timer=System.Diagnostics.Stopwatch.StartNew();
            using(var accounting=RetellingAccounting.Begin(modeFolder)){
                var session=new SignificanceSession(Path.Combine(modeFolder,"finishing-requests"),model,default,modelIdentity:"GPT API/"+StageModels.Luna);
                var finished=await FragmentFinishing.Run(book,logical,original,modeFolder,session,new ImmediateProgress(),default);
                assertReady(finished);RetellingAccounting.ForResult(resultPath,finished,true);
                var updated=LibraryCatalog.LoadIndex(dataRoot).Variants.Where(v=>v.BookId==entry.BookId&&v.Mode=="50"&&v.Method==entry.Method).OrderByDescending(v=>v.UpdatedUtc).First();
                var package=Fb2Export.Ensure(dataRoot,updated);System.Xml.Linq.XDocument.Load(package.RetellingPath);
                ResultStore.Write(Path.Combine(output,entry.BookId,"after.json"),finished);ResultStore.Text(Path.Combine(output,entry.BookId,"after.txt"),finished.Text);
                var charges=Directory.GetFiles(Path.Combine(modeFolder,"accounting","charges"),"*.json").Select(ResultStore.Read<TokenCharge>).ToArray();
                report.RemoveAll(row=>JsonSerializer.SerializeToElement(row).GetProperty("Title").GetString()==book.Title);
                report.Add(new{book.Title,BookId=original.BookId,Before=original.Actual,After=finished.Actual,Percent=100d*finished.Actual/book.Text.Length,Seconds=timer.Elapsed.TotalSeconds,Ready=true,Package=package,TotalRecordedUsd=charges.Sum(c=>c.Usd??0)});
                ResultStore.Write(Path.Combine(output,"results.json"),report);
            }
        }
        ResultStore.Write(Path.Combine(output,execute?"results.json":"preflight.json"),report);
        static void assertReady(RetellingResult value){if(!ResultReadiness.Ready(value))throw new InvalidDataException("Revised result is not ready.");}
    }
    sealed class ImmediateProgress:IProgress<string>{public void Report(string text)=>Console.WriteLine(DateTimeOffset.Now.ToString("O")+" "+text);}
    sealed record Budget(int Calls,int InputTokens,int ReservedOutputTokens,decimal RecordedUsd=0,decimal CeilingUsd=.15m);
    sealed class LimitedModel(KinshipModel inner,string root,bool execute):IKinshipModel{
        public Task<ContextBudget> GetBudgetAsync(CancellationToken t)=>inner.GetBudgetAsync(t);
        public Task<int> CountAsync(string s,string i,CancellationToken t)=>inner.CountAsync(s,i,t);
        public async Task<string> ExtractAsync(string s,string i,CancellationToken t){
            if(!execute)throw new InvalidOperationException("Preflight cannot generate.");
            string file=Path.Combine(root,"budget.json");var budget=File.Exists(file)?ResultStore.Read<Budget>(file):new(0,0,0);
            int count=await inner.CountAsync(s,i,t);
            decimal spent=0;string traces=Path.Combine(root,"traces","requests");
            if(Directory.Exists(traces))foreach(string response in Directory.GetFiles(traces,"*.cloud-response.json")){
                using var d=JsonDocument.Parse(File.ReadAllText(response));var responseRoot=d.RootElement;
                if(!responseRoot.TryGetProperty("usage",out var usage))throw new InvalidOperationException("Cannot safely budget an unaccounted response.");
                long input=usage.GetProperty("prompt_tokens").GetInt64(),output=usage.GetProperty("completion_tokens").GetInt64();
                long cached=usage.TryGetProperty("prompt_tokens_details",out var details)&&details.TryGetProperty("cached_tokens",out var cache)?cache.GetInt64():0;
                string tier=responseRoot.TryGetProperty("service_tier",out var service)?service.GetString()??"default":"default";
                spent+=RetellingAccounting.Price(StageModels.Luna,input,cached,output,tier,out _,out _,out _)??throw new InvalidOperationException("Unknown experiment tariff.");
            }
            // This harness sends the default service tier (no priority request).
            decimal reserve=RetellingAccounting.Price(StageModels.Luna,count,0,StoryProtocol.OutputLimit,"default",out _,out _,out _)!.Value;
            if(budget.Calls>=100||budget.InputTokens+count>1000000||spent+reserve>.15m)throw new InvalidOperationException("Experiment $0.15 safety ceiling reached; accepted prose preserved.");
            budget=new(budget.Calls+1,budget.InputTokens+count,budget.ReservedOutputTokens+StoryProtocol.OutputLimit,spent);ResultStore.Write(file,budget);
            inner.TracePrefix=Path.Combine(root,"traces",budget.Calls.ToString("D3"));
            using var route=RetellingAccounting.Route(StageModels.Classify(s),s.StartsWith("BOOK_FRAGMENT_FINISH_CHECK")?"Адресная проверка правок":"Раскрытия, связи и литературная редактура",inner.Identity,inner.TracePrefix);
            return await inner.ExtractAsync(s,i,t);
        }
    }
}
