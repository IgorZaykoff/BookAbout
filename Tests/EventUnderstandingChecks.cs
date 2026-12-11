// Готовый исторический граф используется как вход смыслового разбора. Проверяется, что дополнительная
// сверка по источнику использует завершённые исправления.

using BookForm;
using System.Text.Json;
using System.Text.Json.Serialization;

static class EventUnderstandingChecks
{
    public static Task RunFixture(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        string[] fragments = ["Анна увидела, что река поднялась. Она предупредила Бориса об опасности.\n",
            "Получив предупреждение Анны, Борис отвёл детей на холм. Поэтому дети избежали затопления.\n",
            "Позднее Анна и Борис вернулись к разрушенному дому. Они ещё не знали, удастся ли его восстановить.\n"];
        string text = string.Concat(fragments); var structure = BookStructure.FromText(text);
        var book = new BookDocument("synthetic.txt", "После дождя", "Тест", text, "", structure.Paragraphs, structure.Boundaries);
        int at = 0;
        var chunks = fragments.Select((f, i) => { int start = at; at += f.Length; return new TextChunk(i + 1, start, at, at, "test", null, f, []); }).ToArray();
        var work = StoryText.Plan(book, chunks);
        var people = new KinshipGraph(KinshipAnalysis.Version, ResultStore.BookId(book), "test", "Fixture", "fake", KinshipAnalysis.ChunkHash(chunks), 3, 3, true,
            [new("p1", "Анна", "female", []), new("p2", "Борис", "male", [])], [], []) { ImportanceFinal = true };
        var nodes = work.Select((w, i) => new BookEvent("e" + (i + 1), "Эпизод " + (i + 1), w.Lines[0].Text, "actual", "", [],
            [new("current", "", EventEvidence.Get(book, chunks, w, [w.Lines[0].Sentence], "test"))])).ToArray();
        var link = new EventLink("l1", "e1", "e2", "cause", "explicit", "Предупреждение позволило увести детей.", EventEvidence.Get(book, chunks, work[1], work[1].Lines.Select(l => l.Sentence).ToArray(), "test"));
        var graph = new EventGraph(EventProtocol.Version, people.BookId, EventAnalysis.Fingerprint(people), people.ChunkHash, 3, 3, true, nodes, [link], nodes, [link], [], [], [], []);
        return Run(root, book, chunks, people, graph, test, assert);
    }
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
    public static string NoQuestions(IEnumerable<string> eventIds) => Serialize(new
    {
        summary = "Предупреждение, спасение и возвращение образуют общую историю ответственности; финал оставляет будущее открытым.",
        conclusions = new[] { new { id = "c1", kind = "plot", claim = "Финал не отменяет спасения, но не обещает восстановления дома.", eventIds = eventIds.ToArray() } },
        questions = Array.Empty<object>()
    });
    public static async Task Run(string root, BookDocument book, TextChunk[] chunks, KinshipGraph people, EventGraph graph,
        Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        var plan = StoryText.Plan(book, chunks);
        string Folder(string name) => Path.Combine(root, "event-understanding", name);
        string[] ids = graph.Events.Select(e => e.Id).ToArray();
        int[] sentences = plan.SelectMany(w => w.Lines).Select(l => l.Sentence).Distinct().ToArray();
        object Question(string id, string[]? events = null) => new
        {
            id, kind = "motivation", question = "Определяет ли предупреждение решение Бориса спасти детей?",
            alternativeA = "Борис действует вследствие предупреждения Анны.",
            alternativeB = "Борис принимает решение независимо от предупреждения.",
            consequence = "Меняется причинная роль Анны и понимание ответственности обоих персонажей.",
            eventIds = events ?? ids.Take(2).ToArray(), sentences = sentences.Take(3).ToArray()
        };
        string Synthesis(params object[] questions) => Serialize(new
        {
            summary = "Спасение детей связывает наблюдение Анны с поступком Бориса; финал показывает последствия.",
            conclusions = new[] { new { id = "c1", kind = "character", claim = "Причинная роль Анны требует уточнения.", eventIds = ids } }, questions
        });
        string Checks(string[] questionIds, int[]? evidence = null) => Serialize(new
        {
            checks = questionIds.Select(questionId => new
            {
                questionId, status = "resolved", answer = "Борис получил предупреждение и отвёл детей на холм.",
                effectOnInterpretation = "Анна инициирует спасение; поступок Бориса реализует её предупреждение.",
                evidence = evidence ?? sentences.Take(3).ToArray()
            }).ToArray()
        });
        Task<EventUnderstandingReport> Run(string name, Model model, CancellationToken token = default, EventGraph? source = null) =>
            EventUnderstanding.Run(book, chunks, people, source ?? graph, plan, Folder(name), model, null, token);
        async Task MustReject(Func<Task> action)
        {
            try { await action(); } catch (Exception e) when (e is InvalidDataException or JsonException) { return; }
            throw new Exception("Invalid understanding response was accepted");
        }

        await test("explicit_analysis_upgrades_legacy_graph_without_rereading", async () =>
        {
            string data=Folder("explicit-upgrade");int extractions=0,understandings=0;
            var model=new Model((system,input,_)=>{
                if(system==EventProtocol.Instructions){
                    extractions++;using var d=JsonDocument.Parse(input);int number=d.RootElement.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                    return Serialize(new EventDelta([new("n1","Событие","Наблюдение","actual","","current",[],[number])],[],[]));
                }
                assert(system==EventUnderstandingProtocol.Synthesize||system==EventUnderstandingProtocol.Finalize,"Unexpected review");if(system==EventUnderstandingProtocol.Synthesize)understandings++;
                return NoQuestions(Enumerable.Range(1,plan.Count).Select(n=>"e"+n.ToString("D5")));
            });
            using var stop=new CancellationTokenSource();EventGraph? captured=null;
            try{
                await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,g=>{captured=g;if(g.Completed==plan.Count)stop.Cancel();},stop.Token);
                throw new Exception("Expected cancellation after extraction");
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){}
            string directory=EventAnalysis.Folder(data,people,"Fixture","fake");
            var legacy=captured! with{Complete=true};ResultStore.Write(Path.Combine(directory,"events.json"),legacy);
            var passive=await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default);
            assert(passive.Understanding==null&&understandings==0,"Passive restore spent on migration");
            var upgraded=await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default,buildUnderstandingForCompleted:true);
            assert(upgraded.Understanding is {Complete:true}&&understandings==1&&extractions==plan.Count,"Explicit action returned legacy graph or repeated extraction");
            var history=Directory.GetFiles(Path.Combine(directory,"history"),"events-*.json");
            assert(history.Length==1&&Serialize(ResultStore.Read<EventGraph>(history[0]))==Serialize(legacy),"Original graph not preserved");
            model.Reject=true;
            await EventAnalysis.Run(book,chunks,data,people,"Fixture","fake",model,null,null,default,buildUnderstandingForCompleted:true);
        });
        await test("grounding_integrates_source_checks_and_reuses_completed_correction", async () =>
        {
            var draft = new EventUnderstandingReport(EventUnderstandingProtocol.Policy, "fixture", true, "Предварительное утверждение.",
                [new("c1", "plot", "Непроверенный вывод.", ids)], [], [new("q1", "resolved", "Уточнение по оригиналу.", "Исправить общий вывод.", sentences.Take(2).ToArray())], plan.Select(w => w.Key).ToArray());
            var model = new Model((system, input, _) => {
                assert(system == EventUnderstandingProtocol.Finalize, "Extraction or preliminary synthesis repeated");
                assert(input.Contains("Уточнение по оригиналу") && input.Contains("восстановить") && input.Contains("предупредила"), "Missing checks or original frame");
                return NoQuestions(ids);
            });
            var result = await EventUnderstandingGrounding.Run(book, graph, draft, Folder("grounding"), model, null, default);
            assert(result.GroundingPolicy == EventUnderstandingGrounding.Policy && result.Summary != draft.Summary && result.Checks == draft.Checks, "Correction not integrated");
            model.Reject = true;
            var replay = await EventUnderstandingGrounding.Run(book, graph, draft, Folder("grounding"), model, null, default);
            assert(replay.Summary == result.Summary, "Grounding cache not reused");
        });
        await test("whole_book_understanding_sees_ending_without_pair_checks", async () =>
        {
            string inputSeen = "";
            var model = new Model((system, input, _) =>
            {
                assert(system == EventUnderstandingProtocol.Synthesize, "Unexpected per-pair or verification request");
                inputSeen = input;
                return NoQuestions(ids);
            });
            var result = await Run("no-questions", model);
            using var input = JsonDocument.Parse(inputSeen);
            assert(input.RootElement.GetProperty("coverage").GetProperty("complete").GetBoolean(), "Full-book coverage absent");
            assert(ids.All(id => inputSeen.Contains("\"" + id + "\"")) && inputSeen.Contains(plan[^1].Key), "Ending or event omitted before interpretation");
            assert(result.Complete && result.Questions.Length == 0 && result.Checks.Length == 0 && model.Calls == 1, "Unnecessary checking requests sent");
            assert(result.CoveredWorks.ToHashSet().SetEquals(plan.Select(w => w.Key)), "Book sections lost from coverage");
            model.Reject = true;
            var replay = await Run("no-questions", model);
            assert(Serialize(result) == Serialize(replay), "Completed report changed on cached replay");
        });
        await test("receiver_uses_model_context_above_legacy_20480_cap", async () =>
        {
            var model = new Model((system, _, _) => {
                assert(system == EventUnderstandingProtocol.Synthesize, "Unnecessary compression above legacy cap");
                return NoQuestions(ids);
            }) { Counter = (_, _) => 23000 };
            assert((await Run("full-context", model)).Complete && model.Calls == 1, "Model context was not used");
        });
        await test("receiver_splits_large_event_catalogue_and_resumes_partial_merges", async () =>
        {
            var expanded = graph with { Events = graph.Events.Select(e => e with {
                Summary = string.Concat(Enumerable.Repeat(e.Summary + " ", 500)) }).ToArray() };
            bool interrupt = true; int completed = 0;
            var model = new Model((system, input, _) => {
                assert(system == EventUnderstandingProtocol.Merge, "Oversized legacy request was sent");
                assert(GptTokenCounter.Count(system, input) <= 3000, "Receiver sent over-budget input");
                if (interrupt && completed == 1) throw new OperationCanceledException();
                completed++; return NoQuestions(ids);
            }) {
                Budget = new ContextBudget(5000, 1500, 500, true),
                Counter = (system, input) => system == EventUnderstandingProtocol.Merge ? GptTokenCounter.Count(system, input) : 40000
            };
            try { await Run("large-receiver", model, source: expanded); throw new Exception("Expected interrupted hierarchy"); }
            catch (OperationCanceledException) { }
            assert(completed == 1, "First partial merge was not saved");
            interrupt = false;
            var result = await Run("large-receiver", model, source: expanded);
            assert(result.Complete && result.CoveredWorks.Length == plan.Count && completed > 1, "Hierarchy did not complete");
            int calls = model.Calls; model.Reject = true;
            await Run("large-receiver", model, source: expanded);
            assert(model.Calls == calls, "Completed hierarchy was regenerated");
        });
        await test("material_questions_share_source_check_and_keep_interpretation_effect", async () =>
        {
            var model = new Model((system, input, _) =>
            {
                if (system == EventUnderstandingProtocol.Synthesize) return Synthesis(Question("q1"), Question("q2"));
                assert(system == EventUnderstandingProtocol.Verify, "Unexpected request");
                using var doc = JsonDocument.Parse(input);
                var data = doc.RootElement;
                assert(data.GetProperty("questions").GetArrayLength() == 2, "Questions were split into individual calls");
                assert(data.GetProperty("interpretation").GetProperty("summary").GetString()!.Length > 0, "Whole interpretation missing from verification");
                foreach (var passage in data.GetProperty("passages").EnumerateArray())
                    assert(book.Text.Contains(passage.GetProperty("text").GetString()!), "Verification used generated evidence");
                return Checks(["q1", "q2"]);
            });
            var result = await Run("material", model);
            assert(result.Complete && model.CallsFor(EventUnderstandingProtocol.Verify) == 1 && result.Checks.Length == 2, "Material checks not batched/completed");
            assert(result.Checks.All(c => c.Evidence.Length > 0 && c.EffectOnInterpretation.Length > 0), "Answers lost their source or interpretation effect");
            object sourceInput = new { current = new[] { new { sentence = 1, text = "Исходный фрагмент." } } };
            assert(ReferenceEquals(sourceInput, EventUnderstandingContext.With(sourceInput, null)), "Legacy request/cache identity changed");
            using var downstream = JsonDocument.Parse(Serialize(EventUnderstandingContext.With(sourceInput, result, ids)));
            var understanding = downstream.RootElement.GetProperty("wholeBookUnderstanding");
            assert(understanding.GetProperty("materialReadings")[0].GetProperty("interpretation").GetString() == result.Checks[0].EffectOnInterpretation,
                "Source-check effect did not reach downstream interpretation");
            assert(downstream.RootElement.GetProperty("current")[0].GetProperty("text").GetString() == "Исходный фрагмент.", "Interpretation replaced original source");
        });
        await test("material_question_accepts_all_valid_sources_within_token_budget",async()=>{
            var seven=Enumerable.Range(1,7).Select(i=>graph.Events[(i-1)%graph.Events.Length] with{Id="ref"+i}).ToArray();
            var source=graph with{Events=seven};
            var model=new Model((system,_,_)=>system==EventUnderstandingProtocol.Synthesize
                ?Serialize(new{summary="Развязка требует сопоставления нескольких эпизодов.",conclusions=Array.Empty<object>(),questions=new[]{Question("q1",seven.Select(e=>e.Id).ToArray())}})
                :Checks(["q1"]));
            var result=await Run("seven-valid-references",model,source:source);
            assert(result.Complete&&result.Questions[0].EventIds.Length==7&&model.Calls==2,"Valid substantive question rejected by reference-count target");
        });
        await test("legitimate_authorial_uncertainty_is_preserved_without_repeated_checks", async () =>
        {
            var model = new Model((system, _, _) => system == EventUnderstandingProtocol.Synthesize ? Synthesis(Question("q1")) : Serialize(new
            {
                checks = new[] { new { questionId = "q1", status = "uncertain", answer = "Текст допускает оба прочтения намерения героя.",
                    effectOnInterpretation = "Сохранить неоднозначность мотива; не выдавать одну трактовку за установленный факт.", evidence = Array.Empty<int>() } }
            }));
            var result = await Run("authorial-uncertainty", model);
            assert(result.Complete && result.Checks.Single().Status == "uncertain" && result.Checks[0].Evidence.Length == 0,
                "Legitimate ambiguity blocked completion or became false certainty");
            assert(model.Calls == 2, "Uncertainty caused repeated checking");
            model.Reject = true;
            var replay = await Run("authorial-uncertainty", model);
            assert(Serialize(result) == Serialize(replay), "Uncertainty was lost during cached continuation");
        });
        await test("understanding_cancellation_reuses_global_decision", async () =>
        {
            using var cancellation = new CancellationTokenSource();
            bool interrupt = true;
            var model = new Model((system, _, token) =>
            {
                if (system == EventUnderstandingProtocol.Synthesize) return Synthesis(Question("q1"));
                if (interrupt) { cancellation.Cancel(); throw new OperationCanceledException(token); }
                return Checks(["q1"]);
            });
            try { await Run("cancel", model, cancellation.Token); throw new Exception("Cancellation hidden"); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            interrupt = false;
            var result = await Run("cancel", model);
            assert(result.Complete && model.CallsFor(EventUnderstandingProtocol.Synthesize) == 1, "Continuation repeated whole-book synthesis");
            model.Reject = true;
            await Run("cancel", model);
        });
        await test("understanding_rejects_unjustified_or_foreign_questions_without_checks", async () =>
        {
            foreach (var (name, question) in new[]
            {
                ("foreign", Question("q1", ["event-from-another-book"])),
                ("no-impact", (object)new { id="q1", kind="motivation", question="Различается ли формулировка?", alternativeA="Он ушёл.", alternativeB="Он удалился.", consequence="", eventIds=ids, sentences=sentences.Take(1).ToArray() })
            })
            {
                var model = new Model((system, _, _) => { assert(system == EventUnderstandingProtocol.Synthesize, "Unjustified question caused paid source check"); return Synthesis(question); });
                await MustReject(() => Run(name, model));
                assert(model.Calls == 1, "Invalid global reply caused automatic retries");
                model.Reject = true;
                await MustReject(() => Run(name, model));
            }
        });
        await test("understanding_rejects_duplicate_or_ungrounded_answers", async () =>
        {
            foreach (string invalid in new[] { "duplicate", "empty", "foreign" })
            {
                var model = new Model((system, _, _) => system == EventUnderstandingProtocol.Synthesize ? Synthesis(Question("q1")) :
                    invalid == "duplicate" ? Checks(["q1", "q1"]) : Checks(["q1"], invalid == "empty" ? [] : [int.MaxValue]));
                await MustReject(() => Run("invalid-" + invalid, model));
                assert(model.Calls == 2, "Invalid answers caused automatic retry loop");
            }
        });
        await test("hierarchy_preserves_coverage_and_uses_tokens_not_character_target", async () =>
        {
            string finalInput = "";
            string longSummary=string.Concat(Enumerable.Repeat("Предупреждение побуждает Бориса спасти детей; возвращение раскрывает последствия. ",55));
            var expanded=graph with{Events=graph.Events.Select(e=>e with{Summary=string.Concat(Enumerable.Repeat(e.Summary+" ",200))}).ToArray()};
            var model = new Model((system, input, _) =>
            {
                if (system == EventUnderstandingProtocol.Digest)
                {
                    using var doc = JsonDocument.Parse(input);
                    return Serialize(new { summary = longSummary, sourceUnits = doc.RootElement.GetProperty("units").EnumerateArray().Select(u => u.GetProperty("id").GetString()).ToArray() });
                }
                assert(system == EventUnderstandingProtocol.Synthesize, "Unexpected check during hierarchy");
                finalInput = input;
                using var synthesisInput=JsonDocument.Parse(input);
                var references=synthesisInput.RootElement.GetProperty("referenceCatalog").EnumerateArray()
                    .SelectMany(u=>u.GetProperty("events").EnumerateArray()).ToArray();
                assert(references.Select(e=>e.GetProperty("id").GetString()).ToHashSet().SetEquals(ids),
                    "Compression lost the deterministic event catalogue when summaries omitted all IDs");
                foreach(var reference in references){
                    var original=graph.Events.Single(e=>e.Id==reference.GetProperty("id").GetString());
                    assert(reference.GetProperty("title").GetString()==original.Title &&
                        reference.GetProperty("sentences").EnumerateArray().Select(n=>n.GetInt32()).ToHashSet()
                            .SetEquals(EventEvidence.All(original).Select(c=>c.SentenceNumber)),"Reference catalogue altered original evidence");
                }
                return Serialize(new{summary=longSummary,conclusions=new[]{new{id="c1",kind="plot",claim="Финал показывает последствия спасения.",eventIds=ids}},questions=Array.Empty<object>()});
            })
            {
                Counter = (_, input) =>
                {
                    using var doc = JsonDocument.Parse(input);
                    return doc.RootElement.TryGetProperty("units", out var units) && units.GetArrayLength() > 2 ? 30000 : 1000;
                }
            };
            var result = await Run("hierarchy", model,source:expanded);
            assert(result.Complete && model.CallsFor(EventUnderstandingProtocol.Digest) > 0, "Large-book hierarchy not exercised");
            assert(result.CoveredWorks.ToHashSet().SetEquals(plan.Select(w => w.Key)) && finalInput.Contains(plan[^1].Key), "Hierarchy silently omitted a section or ending");
            model.Reject = true;
            await Run("hierarchy", model,source:expanded);
        });
        int DigestBudget(string _, string input)
        {
            using var doc = JsonDocument.Parse(input);
            var units = doc.RootElement.GetProperty("units");
            return units.GetArrayLength() > 2 && units.EnumerateArray().Any(u => u.GetProperty("material").TryGetProperty("work", out var work)) ? 30000 : 1000;
        }
        await test("digest_without_redundant_source_echo_reuses_cache_and_preserves_all_spans", async () =>
        {
            bool interrupt = true; string finalInput = ""; var seenWorks = new HashSet<string>();
            var model = new Model((system, input, _) =>
            {
                if (system == EventUnderstandingProtocol.Digest)
                {
                    using var doc = JsonDocument.Parse(input);
                    foreach (var unit in doc.RootElement.GetProperty("units").EnumerateArray()) seenWorks.Add(unit.GetProperty("fromWork").GetString()!);
                    return Serialize(new { summary = "Предупреждение приводит к спасению; возвращение показывает последствия." });
                }
                assert(system == EventUnderstandingProtocol.Synthesize, "Unexpected source check");
                if (interrupt) throw new OperationCanceledException();
                finalInput = input; return NoQuestions(ids);
            }) { Counter = DigestBudget };
            try { await Run("missing-source-echo", model); throw new Exception("Expected interruption before synthesis"); }
            catch (OperationCanceledException) { }
            int digestCalls = model.CallsFor(EventUnderstandingProtocol.Digest);
            assert(digestCalls > 0 && seenWorks.SetEquals(plan.Select(w => w.Key)), "Digest requests omitted book spans");
            interrupt = false;
            var result = await Run("missing-source-echo", model);
            using var final = JsonDocument.Parse(finalInput);
            var spans = final.RootElement.GetProperty("units").EnumerateArray().SelectMany(u => new[] { u.GetProperty("fromWork").GetString(), u.GetProperty("toWork").GetString() }).ToHashSet();
            assert(result.Complete && result.CoveredWorks.ToHashSet().SetEquals(plan.Select(w => w.Key)) && spans.SetEquals(plan.Select(w => w.Key)) &&
                final.RootElement.GetProperty("coverage").GetProperty("complete").GetBoolean(), "Missing model echo lost request-bound provenance or ending");
            assert(model.CallsFor(EventUnderstandingProtocol.Digest) == digestCalls, "Saved summaries were regenerated to recover redundant source IDs");
        });
        await test("long_digest_fits_tokens_and_resumes_without_regeneration", async () =>
        {
            bool interrupt = true;
            var model = new Model((system, input, _) =>
            {
                if (system == EventUnderstandingProtocol.Digest)
                    return Serialize(new { summary = new string('я', input.Length + 100) });
                if (interrupt) throw new OperationCanceledException();
                return NoQuestions(ids);
            }) { Counter = DigestBudget };
            try { await Run("long-digest-resume", model); throw new Exception("Expected interruption at synthesis"); }
            catch (OperationCanceledException) { }
            int calls = model.CallsFor(EventUnderstandingProtocol.Digest);
            assert(calls > 0, "Compression was not exercised");
            interrupt = false;
            var result = await Run("long-digest-resume", model);
            assert(result.Complete && model.CallsFor(EventUnderstandingProtocol.Digest) == calls,
                "Useful summaries were rejected by character size or regenerated on resume");
        });
        await test("nonshrinking_catalogue_switches_to_receiver_and_reuses_cache", async () =>
        {
            var model = new Model((system, _, _) =>
            {
                if (system == EventUnderstandingProtocol.Merge) return NoQuestions(ids);
                assert(system == EventUnderstandingProtocol.Digest, "Oversized request reached synthesis");
                return Serialize(new { summary = "Сохранённый полезный обзор." });
            }) { Counter = (system, _) => system == EventUnderstandingProtocol.Synthesize ? 30000 : 1000 };
            assert((await Run("stalled-digest", model)).Complete, "Receiver did not recover");
            int calls = model.Calls;
            assert(calls == 2 && model.CallsFor(EventUnderstandingProtocol.Merge) == 1, "Nonshrinking compression was retried");
            model.Reject = true;
            await Run("stalled-digest", model);
            assert(model.Calls == calls, "Saved response was regenerated");
        });
        await test("empty_digest_is_distinguished_and_not_retried", async () =>
        {
            var model = new Model((_, _, _) => Serialize(new { summary = " " })) { Counter = DigestBudget };
            try { await Run("empty-digest", model); throw new Exception("Empty summary accepted"); }
            catch (InvalidDataException e) { assert(e.Message.Contains("пустой обзор"), "Empty response misdiagnosed"); }
            int calls = model.Calls; model.Reject = true;
            await MustReject(() => Run("empty-digest", model));
            assert(model.Calls == calls, "Empty response caused generation loop");
        });
        await test("digest_rejects_malformed_or_foreign_source_echo_without_retry", async () =>
        {
            foreach (string invalid in new[] { "foreign", "duplicate", "null", "wrong-type" })
            {
                var model = new Model((system, input, _) =>
                {
                    assert(system == EventUnderstandingProtocol.Digest, "Invalid references reached synthesis");
                    using var doc = JsonDocument.Parse(input);
                    string known = doc.RootElement.GetProperty("units")[0].GetProperty("id").GetString()!;
                    object? references = invalid switch { "foreign" => new[] { "unknown-unit" }, "duplicate" => new[] { known, known }, "null" => null, _ => known };
                    return Serialize(new { summary = "Предупреждение приводит к спасению.", sourceUnits = references });
                }) { Counter = DigestBudget };
                await MustReject(() => Run("bad-source-echo-" + invalid, model));
                int calls = model.Calls; model.Reject = true;
                await MustReject(() => Run("bad-source-echo-" + invalid, model));
                assert(model.Calls == calls && model.CallsFor(EventUnderstandingProtocol.Synthesize) == 0, "Invalid source echoes caused retries or synthesis");
            }
        });
        await test("partial_book_cannot_be_presented_as_global_understanding", async () =>
        {
            var model = new Model((_, _, _) => throw new Exception("Partial book triggered global call"));
            await MustReject(() => Run("partial", model, source: graph with { Complete = false, Completed = graph.Total - 1 }));
            assert(model.Calls == 0, "Incomplete reading was sent for global interpretation");
            string legacy = JsonSerializer.Serialize(graph);
            assert(!legacy.Contains("\"Understanding\""), "Null understanding changed legacy graph serialization/fingerprint");
        });
    }

    sealed class Model(Func<string, string, CancellationToken, string> respond) : IKinshipModel
    {
        readonly Dictionary<string, int> calls = [];
        public bool Reject;
        public ContextBudget Budget = new(32768, 4096, 1024, false);
        public Task<ContextBudget> GetBudgetAsync(CancellationToken token) => Task.FromResult(Budget);
        public Func<string, string, int>? Counter;
        public int Calls => calls.Values.Sum();
        public int CallsFor(string system) => calls.GetValueOrDefault(system);
        public Task<int> CountAsync(string system, string input, CancellationToken token) => Task.FromResult(Counter?.Invoke(system, input) ?? 1000);
        public Task<string> ExtractAsync(string system, string input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Reject) throw new Exception("Unexpected model request on replay");
            calls[system] = CallsFor(system) + 1;
            return Task.FromResult(respond(system, input, token));
        }
    }
}
