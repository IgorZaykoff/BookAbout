// Проверяет область действия ID в ответе модели. Совпадение имени или псевдонима само по себе не
// должно переносить факты между персонажами.

using BookForm;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

static class GraphSafetyChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        var dictionary=KinshipDictionary.LoadDefault();
        string text="Анна — мать Бориса.\nБорис, он же Сокол, вошёл.\nБорис и Иван пошли вместе.\nБорис встретил Ивана.\n";
        var structure=BookStructure.FromText(text);
        var book=new BookDocument("fixture.txt","Graph","",text,"",structure.Paragraphs,structure.Boundaries);
        var chunks=new[]{new TextChunk(1,0,text.Length,text.Length,"test",null,text,[])};
        var work=StoryText.Plan(book,chunks).Single() with{KnownIds=["p1","p2","p3","p4"]};
        var seed=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),dictionary.Hash,"Fixture","fixture",KinshipAnalysis.ChunkHash(chunks),0,1,false,
            [new("p1","Анна","female",[]),new("p2","Борис","male",[]),new("p3","Иван","male",[]),new("p4","Сокол","male",[])],[],[]);
        int Line(string match)=>work.Lines.First(l=>l.Text.Contains(match)).Sentence;
        StoryPerson Person(string id,string name,int sentence,params StoryAlias[] aliases)=>new(id,name,"unknown","","supporting","",[sentence],aliases);
        Task Check(Action action){action();return Task.CompletedTask;}
        await test("graph_ids_are_request_scoped_and_duplicates_rejected",()=>Check(()=>{
            var result=StoryFactSafety.Admit(seed,new([Person("p999","Борис",Line("мать")),Person("p2","Борис",Line("мать")),Person("p2","Иван",Line("вместе"))],[],[]),work,dictionary);
            assert(result.Delta.Characters.Length==0&&result.Issues.Length==3,"Invalid IDs entered graph");
            result=StoryFactSafety.Admit(seed,new([Person("p2","Борис",Line("мать"))],[],[]),work with{KnownIds=["p1"]},dictionary);
            assert(result.Delta.Characters.Length==0,"A later worker's ID leaked into snapshot");
        }));
        await test("graph_names_and_aliases_cannot_transfer_between_people",()=>Check(()=>{
            var result=StoryReducer.Apply(seed,new([Person("p2","Иван",Line("вместе")),Person("p3","Иван",Line("вместе"),new StoryAlias("Борис","name","global",[Line("вместе")]))],[],
                [new("p2","p3","same","Один герой",[Line("вместе")])]),work,book,chunks,dictionary);
            assert(result.Characters.Length==4&&result.Redirects.Length==0&&!result.AliasFacts.Any(a=>a.CharacterId=="p3"&&a.Text=="Борис"),"Characters conflated");
            assert(result.FactIssues.Length>=3,"Rejected evidence disappeared");
            var clash=new StoryDelta([Person("p2","Иван",Line("вместе"))],[new("p2","p3","social_companion","explicit","","",[Line("вместе")])],[]);
            var held=StoryFactSafety.Admit(seed,clash,work,dictionary);
            var misleadingApproval=held.Issues.Where(i=>i.Kind=="relation").Select(i=>new StoryFactVerdict(i.Id,"supported","Оба участвуют",[Line("вместе")])).ToArray();
            assert(StoryFactSafety.Admit(seed,clash,work with{FactVerdicts=misleadingApproval},dictionary).Delta.Relations.Length==0,"Relation approval bypassed an invalid endpoint attribution");
        }));
        await test("graph_distinct_names_and_family_cannot_be_overruled_by_model",()=>Check(()=>{
            var delta=new StoryDelta([],[],[new("p1","p2","same","Это один человек",[Line("мать")])]);
            var issues=StoryFactSafety.Admit(seed,delta,work,dictionary).Issues;
            var approved=work with{FactVerdicts=issues.Select(i=>new StoryFactVerdict(i.Id,"supported","Модель одобрила",[Line("мать")])).ToArray()};
            assert(StoryFactSafety.Admit(seed,delta,approved,dictionary).Delta.Identities.Length==0,"Parent and child merged without a name bridge");
            var rename=new StoryDelta([Person("p1","Борис",Line("мать"))],[],[]);
            var held=StoryFactSafety.Admit(seed,rename,work,dictionary).Issues;
            assert(StoryFactSafety.Admit(seed,rename,work with{FactVerdicts=held.Select(i=>new StoryFactVerdict(i.Id,"supported","Одобрено",[Line("мать")])).ToArray()},dictionary).Delta.Characters.Length==0,"Name-change approval conflated distinct people");
            var generic=seed with{Characters=seed.Characters.Select(p=>p.Id=="p2"?p with{Name="человек",Aliases=["Борис"]}:p).ToArray()};
            var wrong=new StoryDelta([Person("p2","Иван",Line("вместе"))],[],[]);var pending=StoryFactSafety.Admit(generic,wrong,work,dictionary).Issues;
            assert(StoryFactSafety.Admit(generic,wrong,work with{FactVerdicts=pending.Select(i=>new StoryFactVerdict(i.Id,"supported","Одобрено",[Line("вместе")])).ToArray()},dictionary).Delta.Characters.Length==0,"Generic display name bypassed the established proper name");
        }));
        await test("proper_alias_needs_source_bridge_even_when_model_approves",()=>Check(()=>{
            var small=seed with{Characters=seed.Characters.Where(p=>p.Id=="p1"||p.Id=="p2").ToArray()};
            var delta=new StoryDelta([Person("p1","Анна",Line("мать"),new StoryAlias("Иван","name","global",[Line("вместе")]))],[],[]);
            var held=StoryFactSafety.Admit(small,delta,work,dictionary);
            var approved=work with{FactVerdicts=held.Issues.Select(i=>new StoryFactVerdict(i.Id,"supported","Одобрено",[Line("вместе")])).ToArray()};
            assert(StoryFactSafety.Admit(small,delta,approved,dictionary).Delta.Characters.Single().Aliases.Length==0,"New proper alias bypassed identity guard");
            var good=new StoryDelta([Person("p2","Борис",Line("Сокол"),new StoryAlias("Сокол","nickname","global",[Line("Сокол")]))],[],[]);
            var issues=StoryFactSafety.Admit(small,good,work,dictionary).Issues;
            var checkedWork=work with{FactVerdicts=issues.Select(i=>new StoryFactVerdict(i.Id,"supported","Прямое обозначение",[Line("Сокол")])).ToArray()};
            assert(StoryFactSafety.Admit(small,good,checkedWork,dictionary).Delta.Characters.Single().Aliases.Length==1,"Explicit proper alias lost");
        }));
        await test("graph_positive_identity_and_companion_survive_false_romance",()=>Check(()=>{
            var delta=new StoryDelta([], [new("p2","p3","social_companion","explicit","","",[Line("вместе")]),new("p2","p3","social_intimate_partner","explicit","","",[Line("вместе")])],
                [new("p2","p4","same","Прямое обозначение",[Line("Сокол")])]);
            var pending=StoryFactSafety.Admit(seed,delta,work,dictionary);
            assert(pending.Delta.Relations.Length==0&&pending.Delta.Identities.Length==0,"Word co-occurrence bypassed independent review");
            var verdicts=pending.Issues.Select(issue=>new StoryFactVerdict(issue.Id,issue.Observation.Contains("social_intimate_partner")?"contradicted":"supported","Проверено по исходному предложению",[issue.Kind=="identity"?Line("Сокол"):Line("вместе")])).ToArray();
            var admitted=StoryFactSafety.Admit(seed,delta,work with{FactVerdicts=verdicts},dictionary);
            assert(admitted.Delta.Relations.Length==1&&admitted.Delta.Relations[0].TermId=="social_companion","Valid companionship lost or romance invented");
            assert(admitted.Delta.Identities.Length==1,"Explicit alias identity lost");
            assert(!StoryFactSafety.ContainsName("Иванов вошёл","Иван"),"Surname confused with forename");
            assert(StoryFactSafety.ContainsName("Фама Нювена","Фам Нювен"),"Russian case inflection lost");
        }));
        await test("source_identity_survives_bad_historical_redirect",()=>Check(()=>{
            var polluted=seed with{SourceCharacters=seed.Characters,Redirects=[new("p2","p1",[])]};
            var delta=new StoryDelta([Person("p2","Борис",Line("вместе"))],[new("p2","p3","social_companion","explicit","","",[Line("вместе")])],[]);
            var issues=StoryFactSafety.Admit(polluted,delta,work,dictionary).Issues;
            var reviewed=work with{FactVerdicts=issues.Select(i=>new StoryFactVerdict(i.Id,"supported","Подтверждено",[Line("вместе")])).ToArray()};
            var result=StoryReducer.Apply(polluted,delta,reviewed,book,chunks,dictionary);
            assert(result.SourceCharacters.Single(p=>p.Id=="p1").Mentions.Length==0,"A redirect rewrote another person's source mentions");
            assert(result.SourceCharacters.Single(p=>p.Id=="p2").Mentions.Length>0&&result.SourceRelations.Single().SubjectId=="p2","Original observation ID was destroyed");
            var restored=StoryReducer.Apply(result with{Redirects=[]},new([],[],[]),work,book,chunks,dictionary);
            assert(restored.Relations.Single().SubjectId=="p2","Removing a bad redirect did not restore original endpoints");
        }));
        await test("identity_review_preserves_archived_ids_and_constrains_exact_pairs", () => Check(() =>
        {
            var archived = seed with
            {
                Characters = seed.Characters.Where(person => person.Id != "p4").ToArray(),
                SourceCharacters = seed.Characters,
                Redirects = [new("p4", "p2", [])]
            };
            StoryPair[] pairs = [new("p4", "p2"), new("p3", "p4")];
            var cards = StoryMemory.ReviewCards(archived, pairs.SelectMany(pair => new[] { pair.Left, pair.Right }));
            assert(cards.Select(card => card.Id).SequenceEqual(new[] { "p4", "p2", "p3" }) && cards[0].Name == "Сокол",
                "Alias review lost the original record or collapsed it into its canonical ID");
            string input = JsonSerializer.Serialize(new { pairs, known = cards });
            using var schema = JsonDocument.Parse(NativeSchema.Prepare(StoryProtocol.Schema(StoryProtocol.IdentityInstructions, input)).ToJsonString());
            var alternatives = schema.RootElement.GetProperty("properties").GetProperty("identities")
                .GetProperty("items").GetProperty("anyOf").EnumerateArray().Select(item => item.GetProperty("properties"));
            string End(JsonElement item, string side) => item.GetProperty(side).GetProperty("enum")[0].GetString()!;
            assert(alternatives.Select(item => new StoryPair(End(item, "left"), End(item, "right"))).SequenceEqual(pairs),
                "Output allowed self-pairs or pairs from unrelated endpoints");
        }));
        await test("repair_requires_target_evidence_and_nearby_named_participants",()=>Check(()=>{
            var distant=new StoryWork("isolated",1,[new(1,1,0,1,"Борис встретил Ивана."),new(100,2,1,2,"Анна вошла.")],[]){KnownIds=[]};
            var delta=new StoryDelta([Person("n1","Анна",100),Person("n2","Иван",1)], [new("n1","n2","social_companion","explicit","","",[1])],[]);
            assert(RelationSourceRepair.Restrict(delta,distant,"social_companion",[1]).Relations.Length==0,"Remote identity anchor contaminated relation");
            var nearby=delta with{Characters=[Person("n1","Борис",1),Person("n2","Иван",1)]};
            assert(RelationSourceRepair.Restrict(nearby,distant,"social_companion",[1]).Relations.Length==1,"Source-grounded relation lost");
            assert(RelationSourceRepair.Restrict(nearby,distant,"social_companion",[100]).Relations.Length==0,"Unrequested scene entered repair");
            assert(RelationSourceRepair.Restrict(nearby,distant,"social_friend",[1]).Relations.Length==0,"Repair changed the requested sense");
            assert(RelationSourceRepair.IncidentOnly(nearby with{Relations=[]}).Characters.Length==0,"Unrelated candidates leaked into graph after relation rejection");
        }));
        await test("pipeline_repairs_conflicting_name_once_and_replays_without_calls",async()=>{
            string text2="Анна вошла.\nБорис и Иван пошли вместе.\n";int split=text2.IndexOf('\n')+1;var layout=BookStructure.FromText(text2);
            var book2=new BookDocument("repair.txt","Repair","",text2,"",layout.Paragraphs,layout.Boundaries);
            var chunks2=new[]{new TextChunk(1,0,split,split,"test",null,text2[..split],[]),new TextChunk(2,split,text2.Length,text2.Length,"test",null,text2[split..],[])};
            string path=Path.Combine(root,"automatic-repair");var model=new AutomaticRepairModel();
            var result=await KinshipAnalysis.Run(book2,chunks2,path,dictionary,"Fixture","repair",model,null,null,default);
            var edge=result.Relations.Single(r=>r.TermId=="social_companion");
            assert(model.Repairs==1&&new[]{result.Characters.Single(p=>p.Id==edge.SubjectId).Name,result.Characters.Single(p=>p.Id==edge.ObjectId).Name}.ToHashSet().SetEquals(new[]{"Борис","Иван"})&&result.Characters.Count(p=>p.Name=="Иван")==1,"Automatic repair did not produce correctly attributed edge");
            assert(result.Characters.Single(p=>p.Name=="Анна").Mentions.All(m=>m.Quote.Contains("Анна")),"Original individual was overwritten");
            model.Reject=true;var replay=await KinshipAnalysis.Run(book2,chunks2,path,dictionary,"Fixture","repair",model,null,null,default);
            assert(JsonSerializer.Serialize(result)==JsonSerializer.Serialize(replay),"Repair transaction cannot replay unchanged");
        });
        await test("relation_direction_and_overlapping_names_cannot_be_overruled",()=>Check(()=>{
            var wrong=new StoryDelta([Person("p2","Борис",Line("мать"))],[new("p2","p1","child_f","explicit","","",[Line("мать")])],[]);
            var issues=StoryFactSafety.Admit(seed,wrong,work,dictionary).Issues;
            var approval=work with{FactVerdicts=issues.Select(i=>new StoryFactVerdict(i.Id,"supported","Да",[Line("мать")])).ToArray()};
            assert(StoryFactSafety.Admit(seed,wrong,approval,dictionary).Delta.Relations.Length==0,"Male subject accepted as daughter despite known gender");
            var sameNames=new StoryDelta([Person("n1","Борис Иванов",Line("вместе")),Person("n2","Борис",Line("вместе"))],[new("n1","n2","social_colleague","explicit","","",[Line("вместе")])],[]);
            assert(RelationSourceRepair.Restrict(sameNames,work,"social_colleague",[Line("вместе")]).Relations.Length==0,"Standalone repair accepted unverified identity overlap");
            var term=dictionary.Terms["social_companion"];
            var redirected=seed with{SourceCharacters=seed.Characters,SourceRelations=[new("source","p2","p4",term.Id,term.Term,"explicit","","current",[],term.Category,term.Symmetric)],Redirects=[new("p4","p2",[])]};
            var projected=StoryReducer.Apply(redirected,new([],[],[]),work,book,chunks,dictionary);
            assert(projected.Relations.Length==0&&projected.SourceRelations.Length==1,"Canonical self-link not isolated from original evidence");
            var distinct=StoryReducer.Apply(projected with{Redirects=[]},new([],[],[]),work,book,chunks,dictionary);
            assert(distinct.Relations.Length==1,"Valid original edge lost when identity distinction restored");
        }));
        await test("graph_local_ids_stable_across_worker_completion_order",()=>Check(()=>{
            var a=work with{Key="a",KnownIds=[]};var b=work with{Key="b",KnownIds=[]};
            var da=new StoryDelta([Person("n1","Анна",Line("мать"))],[],[]);var db=new StoryDelta([Person("n1","Иван",Line("вместе"))],[],[]);
            var empty=seed with{Characters=[]};
            var first=StoryReducer.Apply(StoryReducer.Apply(empty,da,a,book,chunks,dictionary),db,b,book,chunks,dictionary);
            var second=StoryReducer.Apply(StoryReducer.Apply(empty,db,b,book,chunks,dictionary),da,a,book,chunks,dictionary);
            assert(first.Characters.Length==2&&first.Characters.All(p=>second.Characters.Any(q=>q.Id==p.Id&&q.Name==p.Name)),"Allocation depends on worker finish order");
        }));
        await test("graph_schema_limits_ids_and_source_addresses",()=>Check(()=>{
            var schema=JsonSerializer.Serialize(StoryProtocol.Schema(StoryProtocol.Instructions,"{\"known\":[{\"Id\":\"p2\"}],\"current\":[{\"sentence\":12}],\"context\":[]}"));
            assert(schema.Contains("p2")&&schema.Contains("^n[1-9][0-9]*$")&&schema.Contains("\"enum\":[12]"),"Schema lacks bounds");
            ResultStore.Text(Path.Combine(root,"extraction-schema.json"),schema);
        }));
        await test("fact_check_schema_survives_task_specific_instructions",()=>Check(()=>{
            string input="{\"claims\":[{\"Id\":\"f1\"}],\"source\":[{\"Sentence\":1}]}";
            string schema=JsonSerializer.Serialize(StoryProtocol.Schema(StoryFactReview.Instructions+"\nCheck existence only.",input));
            assert(schema.Contains("checks")&&schema.Contains("f1")&&!schema.Contains("characters"),"Fact check routed to extraction schema");
        }));
        await test("graph_fact_review_repairs_only_missing_or_conflicting_decisions",async()=>{
            var delta=new StoryDelta([], [new("p1","p2","parent_f","explicit","","",[Line("мать")]),new("p2","p3","social_companion","explicit","","",[Line("вместе")]),new("p2","p3","social_friend","explicit","","",[Line("вместе")]),new("p2","p3","social_friend","explicit","","",[Line("вместе")])],[]);
            int calls=0;string kept="";
            var reviewed=await StoryFactReview.Verify(seed,delta,work,dictionary,(system,input)=>{
                using var doc=JsonDocument.Parse(input);var claims=doc.RootElement.GetProperty("claims").EnumerateArray().ToArray();calls++;
                if(calls==1){assert(claims.Length==3,"Wrong initial batch");kept=claims[0].GetProperty("Id").GetString()!;string repeat=claims[1].GetProperty("Id").GetString()!;
                    return Task.FromResult(JsonSerializer.Serialize(new StoryFactReviewReply([new(kept,"supported","Источник подтверждает",[Line("мать")]),new(repeat,"supported","Да",[Line("вместе")]),new(repeat,"contradicted","Нет",[Line("вместе")])])));}
                assert(calls==2&&claims.Length==2&&claims.All(c=>c.GetProperty("Id").GetString()!=kept),"Valid decision was requested again");
                return Task.FromResult(JsonSerializer.Serialize(new StoryFactReviewReply(claims.Select(c=>new StoryFactVerdict(c.GetProperty("Id").GetString()!,c.GetProperty("Observation").GetProperty("TermId").GetString()=="social_friend"?"contradicted":"supported","Проверено",[Line("вместе")])).ToArray())));
            },default);
            assert(calls==2&&reviewed.FactVerdicts?.Length==3&&StoryFactSafety.Admit(seed,delta,reviewed,dictionary).Delta.Relations.Length==2,"Partial recovery lost valid decisions");
            var resumed=await StoryFactReview.Verify(seed,delta,reviewed,dictionary,(_,_)=>throw new Exception("Completed verification repeated"),default);
            assert(resumed.FactVerdicts?.Length==3,"Resume lost verdicts");
        });
        await test("graph_legacy_upgrade_preserves_ids_and_reuses_checked_archive",async()=>{
            string chunkRoot=Path.Combine(root,"legacy-graph");string folder=KinshipAnalysis.Folder(chunkRoot,dictionary,"Fixture","fixture");Directory.CreateDirectory(folder);
            var legacy=work with{KnownIds=null};ResultStore.Write(Path.Combine(folder,"plan.json"),new[]{legacy});
            ResultStore.Write(Path.Combine(folder,"prepared","main-"+legacy.Key+".json"),new StoryMainPreparation(legacy,StoryProtocol.Instructions,"{\"known\":[]}"));
            var delta=new StoryDelta([Person("n1","Анна",Line("мать")),Person("n2","Борис",Line("мать"))],[],[]);
            new StoryJournal(folder).AppendMain(new(legacy,delta,[]));
            var model=new ArchiveModel();var graph=await KinshipAnalysis.Run(book,chunks,chunkRoot,dictionary,"Fixture","fixture",model,null,null,default);
            assert(graph.Characters.Any(p=>p.Id=="p0001"&&p.Name=="Анна")&&graph.Characters.Any(p=>p.Id=="p0002"&&p.Name=="Борис"),"Historical IDs shifted");
            int events=new StoryJournal(folder).Events.Count;model.Reject=true;
            var replay=await KinshipAnalysis.Run(book,chunks,chunkRoot,dictionary,"Fixture","fixture",model,null,null,default);
            assert(JsonSerializer.Serialize(graph)==JsonSerializer.Serialize(replay)&&new StoryJournal(folder).Events.Count==events,"Migration repeated or replay changed");
        });
        await test("graph_fact_check_failure_does_not_split_or_regenerate_extraction",async()=>{
            string path=Path.Combine(root,"fact-budget");var delta=new StoryDelta([Person("n1","Анна",Line("мать")),Person("n2","Борис",Line("мать"))],[new("n1","n2","social_intimate_partner","explicit","","",[Line("мать")])],[]);
            var model=new FailedCheckModel(delta);
            try{await KinshipAnalysis.Run(book,chunks,path,dictionary,"Fixture","fixture",model,null,null,default);throw new Exception("Fact check failure hidden");}
            catch(InvalidDataException e){assert(e.InnerException is StoryBudgetException,"Failure did not identify the checking stage");}
            string folder=KinshipAnalysis.Folder(path,dictionary,"Fixture","fixture");
            assert(model.Extractions==1&&ResultStore.Read<StoryWork[]>(Path.Combine(folder,"plan.json")).Length==1&&Directory.GetFiles(folder,"extract-*.response.json").Length==1,"Checking failure split source or lost extraction");
        });
        await test("fact_objects_with_equal_reasons_are_not_repetition",()=>Check(()=>{
            string value="{\"verdict\":\"supported\",\"reason\":\"shared evidence\",\"evidence\":[1]}";
            string distinct="{\"checks\":{"+string.Join(",",Enumerable.Range(1,6).Select(i=>"\"f"+i+"\":"+value))+"}}";
            string repeated="{\"checks\":{"+string.Join(",",Enumerable.Range(1,6).Select(i=>"\"f1\":"+value))+"}}";
            assert(!KinshipModel.HasRepeatedRecords(distinct)&&KinshipModel.HasRepeatedRecords(repeated),"Fact key ignored by repetition guard");
            foreach(int size in new[]{1,7,31}){var detector=new KinshipModel.RepeatedRecordDetector();bool hit=false;for(int i=0;i<distinct.Length;i+=size)hit|=detector.Append(distinct.Substring(i,Math.Min(size,distinct.Length-i)));assert(!hit,"Chunked distinct facts treated as loop");}
        }));
    }

    public static async Task Replay(string output,string sourceFolder,string bookPath,bool live,string? reuse=null,string? applyChecked=null)
    {
        var clock=Stopwatch.StartNew();var dictionary=KinshipDictionary.LoadDefault();var book=BookReader.Read(bookPath);
        string chunkFolder=Directory.GetParent(sourceFolder)!.Parent!.FullName;var chunks=Chunking.LoadChunks(chunkFolder,book);
        var old=ResultStore.Read<KinshipGraph>(Path.Combine(sourceFolder,"relations.json"));
        if(old.BookId!=ResultStore.BookId(book)||old.ChunkHash!=KinshipAnalysis.ChunkHash(chunks))throw new Exception("Source mismatch");
        string copy=Path.Combine(output,"replay");Directory.CreateDirectory(copy);
        foreach(string dir in new[]{"journal","prepared"}){Directory.CreateDirectory(Path.Combine(copy,dir));foreach(string file in Directory.GetFiles(Path.Combine(sourceFolder,dir),"*.json"))File.Copy(file,Path.Combine(copy,dir,Path.GetFileName(file)),true);}
        var journal=new StoryJournal(copy);
        var seed=old with{Characters=[],SourceCharacters=[],Relations=[],SourceRelations=[],Bindings=[],AliasFacts=[],IdentityDecisions=[],Redirects=[],Warnings=[],FactIssues=[],Importance=[],ImportanceFinal=false,Complete=false,CompletedUnits=0};
        var graph=journal.Replay(seed,book,chunks,dictionary);
        var mismatches=old.Bindings.Where(b=>!graph.Bindings.Contains(b)).ToArray();
        ResultStore.Write(Path.Combine(output,"replayed-graph.json"),graph);
        ResultStore.Write(Path.Combine(output,"replay-summary.json"),new{Seconds=clock.Elapsed.TotalSeconds,OldPeople=old.Characters.Length,NewPeople=graph.Characters.Length,OldRelations=old.Relations.Length,NewRelations=graph.Relations.Length,OldAliases=old.AliasFacts.Length,NewAliases=graph.AliasFacts.Length,Issues=graph.FactIssues.GroupBy(i=>i.Kind).Select(g=>new{Kind=g.Key,Count=g.Count()}),BindingMismatches=mismatches});
        if(mismatches.Length>0)throw new Exception("Historical ID allocation changed");
        Console.WriteLine($"Replay: {old.Characters.Length}->{graph.Characters.Length} people; {old.Relations.Length}->{graph.Relations.Length} relations; {graph.FactIssues.Length} held observations; {clock.Elapsed.TotalSeconds:F2}s");
        if(applyChecked!=null){
            var rows=Directory.GetFiles(applyChecked,"live-*.checked.json").Order().Select(ResultStore.Read<StoryReviewResult>).ToArray();
            if(rows.Length!=3)throw new Exception("Expected three saved checked responses");
            var summary=new List<object>();
            foreach(var row in rows){
                var admitted=StoryFactSafety.Admit(graph,row.Delta,row.Work,dictionary);
                var clashes=admitted.Issues.Where(f=>f.Kind=="name").Select(f=>JsonSerializer.Deserialize<StoryPerson>(f.Observation)!.Id).ToHashSet();
                if(admitted.Delta.Relations.Any(r=>clashes.Contains(r.Subject)||clashes.Contains(r.Object)))throw new Exception("Misattributed endpoint survived admission");
                graph=StoryReducer.Apply(graph,row.Delta,row.Work,book,chunks,dictionary);
                summary.Add(new{row.Work.Key,AcceptedPeople=admitted.Delta.Characters.Length,AcceptedRelations=admitted.Delta.Relations.Length,Held=admitted.Issues.Select(f=>new{f.Kind,f.Verdict,f.Reason})});
            }
            ResultStore.Write(Path.Combine(output,"final-graph.json"),graph);
            ResultStore.Write(Path.Combine(output,"quality-summary.json"),new{ModelCalls=0,CostUsd=0,Passed=true,Parts=summary,Relations=graph.Relations.Select(r=>new{r.SubjectId,r.TermId,r.ObjectId}),ClashesBlocked=true});
            Console.WriteLine($"Checked replay: {graph.Characters.Length} people, {graph.Relations.Length} relations; endpoint assertions passed; model calls 0");return;
        }
        if(!live)return;
        // Requests use the saved original passages and the cleaned registry; no library writes.
        string repository=Path.GetFullPath(Path.Combine(sourceFolder,"../../../../../../.."));
        string inputs=Path.Combine(repository,"artifacts/local-parallel/trial-20261117/inputs");
        if(!Directory.Exists(inputs))throw new DirectoryNotFoundException(inputs);
        using var http=new HttpClient(new LocalOnlyHandler()){Timeout=Timeout.InfiniteTimeSpan};
        using var model=new KinshipModel(http,"LM Studio","gemma-4-12b-it-qat","",3);
        await model.GetBudgetAsync(default);int active=0,peak=0;object gate=new();clock.Restart();
        var replies=await Task.WhenAll(Directory.GetFiles(inputs,"*.json").Order().Take(3).Select(async(file,i)=>{
            var request=JsonNode.Parse(File.ReadAllText(file))!;var input=JsonNode.Parse(request["Input"]!.GetValue<string>())!;
            int sentence=input["current"]![0]!["sentence"]!.GetValue<int>();
            var work=ResultStore.Read<List<StoryWork>>(Path.Combine(sourceFolder,"plan.json")).First(w=>w.Lines.Any(l=>l.Sentence==sentence));
            input["known"]=JsonSerializer.SerializeToNode(StoryMemory.Candidates(graph,string.Join(" ",work.Lines.Select(l=>l.Text)),work.Chunk));
            string body=input.ToJsonString(new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});string system=StoryProtocol.Instructions+dictionary.Prompt;string? cached=null;
            if(reuse!=null){var previous=JsonNode.Parse(File.ReadAllText(Path.Combine(reuse,$"live-{i}.request.json")))!;string previousBody=previous["Input"]!.GetValue<string>();var previousInput=JsonNode.Parse(previousBody)!;
                if(previous["System"]!.GetValue<string>()!=system||!JsonNode.DeepEquals(previousInput["current"],input["current"])||!JsonNode.DeepEquals(previousInput["context"],input["context"]))throw new Exception("Saved extraction has another source; refusing reuse");
                // Replay the actual historical request snapshot, never relabel its answer
                // as the answer to a newly constructed registry.
                body=previousBody;cached=ResultStore.ReadText(Path.Combine(reuse,$"live-{i}.response.json"));}
            work=StoryFactSafety.Scope(work,body);
            ResultStore.Write(Path.Combine(output,$"live-{i}.request.json"),new{System=system,Input=body,Work=work});
            model.TracePrefix=Path.Combine(output,$"live-{i}");var timer=Stopwatch.StartNew();lock(gate){active++;peak=Math.Max(peak,active);}
            try{
                string responsePath=Path.Combine(output,$"live-{i}.response.json");
                string raw=cached??await model.ExtractAsync(system,body,default);ResultStore.Text(responsePath,raw);var delta=StoryProtocol.ReadDelta(raw);int checks=0;
                work=await StoryFactReview.Verify(graph,delta,work,dictionary,async(sys,inp)=>{
                    string prefix=Path.Combine(output,$"live-{i}-check-{checks++}");model.TracePrefix=prefix;
                    ResultStore.Write(prefix+".request.json",new{System=sys,Input=inp});string reply=await model.ExtractAsync(sys,inp,default);ResultStore.Text(prefix+".response.json",reply);return reply;
                },default);
                ResultStore.Write(Path.Combine(output,$"live-{i}.checked.json"),new{Work=work,Delta=delta});
                return (Work:work,Delta:delta,Seconds:timer.Elapsed.TotalSeconds);
            }
            finally{lock(gate)active--;}
        }));
        foreach(var reply in replies.OrderBy(r=>r.Work.Lines[0].Start))graph=StoryReducer.Apply(graph,reply.Delta,reply.Work,book,chunks,dictionary);
        ResultStore.Write(Path.Combine(output,"live-graph.json"),graph);
        ResultStore.Write(Path.Combine(output,"live-summary.json"),new{Model="gemma-4-12b-it-qat",Streams=3,Peak=peak,Seconds=clock.Elapsed.TotalSeconds,ExtractionReused=reuse!=null,CostUsd=0,Replies=replies.Select(r=>new{r.Work.Key,r.Seconds,People=r.Delta.Characters.Length,Relations=r.Delta.Relations.Length})});
        Console.WriteLine($"Live 12B: peak {peak}, {clock.Elapsed.TotalSeconds:F2}s, $0");
    }
    sealed class LocalOnlyHandler:DelegatingHandler
    {
        public LocalOnlyHandler():base(new HttpClientHandler()){}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(request.RequestUri?.Host!="127.0.0.1"||request.RequestUri.Port!=1234)throw new Exception("Cloud access prohibited");
            if(request.RequestUri.AbsolutePath.Contains("/load")||request.RequestUri.AbsolutePath.Contains("/unload"))throw new Exception("Model reload prohibited during replay");
            return base.SendAsync(request,token);
        }
    }
    sealed class AutomaticRepairModel:IKinshipModel
    {
        public int Repairs;public bool Reject;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject)throw new Exception("Unexpected model call on cached replay");using var doc=JsonDocument.Parse(input);var root=doc.RootElement;object response;
            if(system.StartsWith("STORY_FACT_CHECK"))response=new StoryFactReviewReply(root.GetProperty("claims").EnumerateArray().Select(c=>new StoryFactVerdict(c.GetProperty("Id").GetString()!,"supported","Проверено",[root.GetProperty("source")[0].GetProperty("Sentence").GetInt32()])).ToArray());
            else if(system.StartsWith("STORY_IMPORTANCE"))response=new ImportanceReply(root.GetProperty("requestedIds").EnumerateArray().Select(c=>new ImportanceChoice(c.GetString()!,"supporting","Есть в тексте")).ToArray());
            else if(system.StartsWith("STORY_IDENTITIES")){
                var names=root.GetProperty("known").EnumerateArray().ToDictionary(c=>c.GetProperty("Id").GetString()!,c=>c.GetProperty("Name").GetString());
                int n=root.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                response=new StoryDelta([],[],root.GetProperty("pairs").EnumerateArray().Select(p=>{string a=p.GetProperty("Left").GetString()!,b=p.GetProperty("Right").GetString()!;return new StoryIdentity(a,b,names[a]==names[b]?"same":"different","Разные имена сохранены",[n]);}).ToArray());
            }else{
                var lines=root.GetProperty("current").EnumerateArray().ToArray();int n=lines.Last().GetProperty("sentence").GetInt32();
                StoryPerson Person(string id,string name)=>new(id,name,"unknown","","incidental","",[n],[]);
                if(system==RelationSourceRepair.Instructions){Repairs++;response=new StoryDelta([Person("n1","Борис"),Person("n2","Иван")],[new("n1","n2","social_companion","explicit","current","Совместное действие",[n])],[]);}
                else if(lines.Any(l=>l.GetProperty("text").GetString()!.Contains("Борис"))){string id=root.GetProperty("known").EnumerateArray().First(c=>c.GetProperty("Name").GetString()=="Анна").GetProperty("Id").GetString()!;response=new StoryDelta([Person(id,"Борис"),Person("n1","Иван")],[new(id,"n1","social_companion","explicit","current","Совместное действие",[n])],[]);}
                else response=new StoryDelta([Person("n1","Анна")],[],[]);
            }
            return Task.FromResult(JsonSerializer.Serialize(response));
        }
    }
    sealed class ArchiveModel:IKinshipModel
    {
        public bool Reject;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject||system!=StoryProtocol.ImportanceInstructions)throw new Exception("Archive regenerated extraction or a completed check");
            using var doc=JsonDocument.Parse(input);
            return Task.FromResult(JsonSerializer.Serialize(new ImportanceReply(doc.RootElement.GetProperty("requestedIds").EnumerateArray().Select(id=>new ImportanceChoice(id.GetString()!,"supporting","Присутствует")).ToArray())));
        }
    }
    sealed class FailedCheckModel(StoryDelta delta):IKinshipModel
    {
        public int Extractions;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(system==StoryFactReview.Instructions)throw new StoryBudgetException(30000,20480);
            if(!system.StartsWith("STORY_DELTA_V5"))throw new Exception("Unexpected stage");Extractions++;return Task.FromResult(JsonSerializer.Serialize(delta));
        }
    }
}
