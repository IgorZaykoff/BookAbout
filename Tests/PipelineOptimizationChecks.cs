// Сравнивает план и контекст до и после оптимизации. Граница, разрезающая предложение, остаётся
// недопустимой.

using BookForm;
using System.Text.Json;

static class PipelineOptimizationChecks
{
    static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("story_plan_and_context_match_previous_algorithm", () =>
        {
            string[] texts = [
                "Глава 1\n\n— Анна, посмотри!\n— Я вижу реку. Она поднялась.\nОн подумал: пора идти.\n***\nНовая сцена.\nГлава 2\n\nКонец.\n",
                "\n\n" + string.Join('\n', Enumerable.Range(0, 55).Select(i => $"Абзац {i}. Анна увидела 🦊 и пошла дальше. Второе предложение!")) + "\n\n",
                "Глава 1\n" + string.Concat(Enumerable.Repeat("Длинное предложение 🦊 без конца ", 440)) + ".\nНовый абзац.\n",
                new string('я', 1500) + "🦊" + new string('я', 1400) + ".\nСледующий абзац.\n"
            ];
            foreach (string text in texts)
            {
                var book = Book(text); var index = TextIndex.For(book);
                var logical = LogicalBlocks.Build(book, LogicalBlocks.Candidates(book).Select(n => new DialogueDecision(n, n % 3 == 0 ? "split" : "join", "Fixture")));
                var positions = index.Sentences.SelectMany(s => new[] { s.Start, s.Start + 1, (s.Start + s.End) / 2, s.End - 1, s.End })
                    .Concat(BookStructure.For(book).Boundaries.Select(b => b.Position)).Concat(new[] { -1, 0, text.Length, text.Length + 1 }).Distinct();
                foreach (var blocks in new LogicalBlockIndex?[] { null, logical })
                {
                    foreach (int position in positions)
                        assert(JsonSerializer.Serialize(StoryText.Context(book, position, blocks)) == JsonSerializer.Serialize(PreviousContext(book, position, blocks)), "Changed context at " + position);
                    foreach (int size in new[] { 1, 7, index.Paragraphs.Length })
                    {
                        var chunks = Chunks(book, size);
                        assert(JsonSerializer.Serialize(StoryText.Plan(book, chunks, blocks)) == JsonSerializer.Serialize(PreviousPlan(book, chunks, blocks)), "Changed ordered plan or split context");
                    }
                }
            }
            return Task.CompletedTask;
        });
        await test("story_plan_still_rejects_cut_sentence", () =>
        {
            var book = Book("Анна заметила опасность. Борис ответил.\n"); int cut = 10;
            TextChunk[] chunks = [new(1, 0, cut, cut, "test", null, book.Text[..cut], []), new(2, cut, book.Text.Length, book.Text.Length, "test", null, book.Text[cut..], [])];
            foreach (var plan in new Func<List<StoryWork>>[] { () => PreviousPlan(book, chunks, null), () => StoryText.Plan(book, chunks) })
            {
                bool rejected = false; try { plan(); } catch (InvalidDataException) { rejected = true; }
                assert(rejected, "A cut sentence was accepted");
            }
            return Task.CompletedTask;
        });

        var source = Book("Анна увидела реку. " + string.Concat(Enumerable.Repeat("Вода поднималась медленно и закрывала берег. ", 12)) + "\n");
        var sourceChunks = Chunks(source, 1); var dictionary = KinshipDictionary.LoadDefault();
        foreach (bool events in new[] { false, true })
        foreach (bool syntax in new[] { false, true })
        foreach (bool reject in new[] { false, true })
            await test($"{(events ? "events" : "characters")}_json_{(syntax ? "syntax" : "shape")}_{(reject ? "bounded_failure" : "repair_replay")}", async () =>
            {
                string data = Path.Combine(root, "pipeline-json", $"{events}-{syntax}-{reject}");
                var model = new ProtocolModel(events, syntax, reject);
                var people = new KinshipGraph(KinshipAnalysis.Version, ResultStore.BookId(source), dictionary.Hash, "Fixture", "fake", KinshipAnalysis.ChunkHash(sourceChunks), 1, 1, true, [], [], []) { ImportanceFinal = true };
                string folder = events ? EventAnalysis.Folder(data, people, "Fixture", "fake") : KinshipAnalysis.Folder(data, dictionary, "Fixture", "fake");
                async Task<string> Run()
                {
                    if (events) return JsonSerializer.Serialize(await EventAnalysis.Run(source, sourceChunks, data, people, "Fixture", "fake", model, null, null, default));
                    return JsonSerializer.Serialize(await KinshipAnalysis.Run(source, sourceChunks, data, dictionary, "Fixture", "fake", model, null, null, default));
                }
                string? first = null;
                try { first = await Run(); assert(!reject, "Invalid repair was accepted"); }
                catch (InvalidDataException error) { assert(reject && error.InnerException is JsonException, "Unexpected pipeline rejection: " + error.Message); }
                assert(model.MainCalls == 1 && model.RepairCalls == 1, "Format error caused new passage extraction or multiple repairs");
                assert(ResultStore.Read<StoryWork[]>(Path.Combine(folder, "plan.json")).Length == 1, "JSON error split the source passage");
                string requests = events ? Path.Combine(folder, "requests") : folder;
                string original = Directory.GetFiles(requests, events ? "main-*.response.json" : "extract-*.response.json").Single(p => !p.Contains(".repair-"));
                assert(ResultStore.ReadText(original) == model.Broken, "Original response was overwritten or not saved");

                // Reconstruct from the request cache as after a lost publication/commit,
                // so this exercises cached repair rather than only the finished graph.
                foreach (string path in Directory.GetFiles(Path.Combine(folder, "journal"), "*.json")) File.Delete(path);
                int calls = model.Calls; model.RejectRequests = true;
                try { string replay = await Run(); assert(!reject && replay == first, "Cached replay changed the graph"); }
                catch (InvalidDataException error) { assert(reject && error.InnerException is JsonException, "Cached failure changed: " + error.Message); }
                assert(model.Calls == calls, "Replay generated a second analysis or repair");
                assert(ResultStore.Read<StoryWork[]>(Path.Combine(folder, "plan.json")).Length == 1, "Replay split the original passage");

                if (events && !reject)
                {
                    string path = Directory.GetFiles(Path.Combine(folder, "journal"), "*.json").Single();
                    var record = ResultStore.Read<EventRecord>(path); var lines = record.Work.Lines.ToArray(); lines[0] = lines[0] with { Text = lines[0].Text + "changed" };
                    ResultStore.Write(path, record with { Work = record.Work with { Lines = lines } });
                    bool rejected = false; try { await Run(); } catch (InvalidDataException) { rejected = true; }
                    assert(rejected && model.Calls == calls, "Key lookup accepted a different work snapshot");
                }
            });
        await test("identity_repair_restart_keeps_request_after_graph_growth", async () =>
        {
            var book=Book("Анна вошла в дом.\nАнна поднялась по лестнице.\nАнна вернулась к двери.\n");
            var chunks=Chunks(book,1);string data=Path.Combine(root,"pipeline-identity-repair");
            var model=new DeferredIdentityModel();
            Task<KinshipGraph> Run()=>KinshipAnalysis.Run(book,chunks,data,dictionary,"Fixture","fake",model,null,null,default);
            var graph=await Run();
            assert(!graph.Complete&&graph.CompletedUnits==3&&model.MainCalls==3&&model.ReviewCalls==1&&model.RepairCalls==1,"Review failure did not leave a pending job while later extraction completed");
            assert(graph.Characters.Single(p=>p.Id==model.FirstId).Description==DeferredIdentityModel.LaterDescription&&graph.Characters.Single(p=>p.Id==model.FirstId).Mentions.Any(c=>c.SentenceNumber==3),"Fixture did not change a reviewed character after the pending request");
            string folder=KinshipAnalysis.Folder(data,dictionary,"Fixture","fake");
            string state=Directory.GetFiles(Path.Combine(folder,"jobs"),"*.request-state.json").Single();
            string savedState=ResultStore.ReadText(state);var prepared=ResultStore.Read<StoryReviewPreparation>(state);
            assert(!prepared.Work.Context.Any(l=>l.Sentence==3)&&!prepared.Input.Contains(DeferredIdentityModel.LaterDescription,StringComparison.Ordinal),"Saved request already included later graph state");
            string raw=Directory.GetFiles(folder,"identity-*.response.json").Single();
            string started=Directory.GetFiles(folder,"identity-*.repair-*.started.json").Single();
            string repairRequest=Directory.GetFiles(folder,"identity-*.repair-*.request.json").Single();
            string savedRepair=ResultStore.ReadText(repairRequest),savedStarted=ResultStore.ReadText(started);
            int calls=model.Calls;model.RejectRequests=true;
            try{var replay=await Run();assert(!replay.Complete,"An unfinished protocol repair became a completed review");}
            catch(InvalidDataException error){assert(error.Message.Contains("Попытка исправления JSON уже начата",StringComparison.Ordinal),"Restart failed for an unrelated reason");}
            assert(model.Calls==calls&&model.MainCalls==3&&model.ReviewCalls==1&&model.RepairCalls==1,"Restart paid again for the pending review or repair");
            assert(ResultStore.ReadText(state)==savedState&&ResultStore.ReadText(raw)==DeferredIdentityModel.Broken&&ResultStore.ReadText(repairRequest)==savedRepair&&ResultStore.ReadText(started)==savedStarted,"Graph growth changed the saved request or repair identity");
            assert(Directory.GetFiles(folder,"identity-*.repair-*.started.json").Length==1,"Restart created another repair attempt");
        });
    }

    static BookDocument Book(string text)
    {
        var structure = BookStructure.FromText(text);
        return new("pipeline-fixture.txt", "Fixture", "Test", text, "", structure.Paragraphs, structure.Boundaries);
    }
    static TextChunk[] Chunks(BookDocument book, int size) => TextIndex.For(book).Paragraphs.Chunk(size).Select((p, i) =>
        new TextChunk(i + 1, p[0].Start, p[^1].End, p[^1].End, "fixture", null, book.Text[p[0].Start..p[^1].End], [])).ToArray();

    // Frozen pre-optimization reference: compare full source addresses and strings,
    // not just counts, so context truncation and boundary behavior remain observable.
    static List<StoryWork> PreviousPlan(BookDocument book, IReadOnlyList<TextChunk> chunks, LogicalBlockIndex? logical)
    {
        var all = TextIndex.For(book).Sentences.Select(s => new StoryLine(s.Number, s.ParagraphNumber, s.Start, s.End, book.Text[s.Start..s.End])).ToArray();
        var result = new List<StoryWork>();
        foreach (var chunk in chunks)
        {
            var lines = all.Where(s => s.Start >= chunk.Start && s.End <= chunk.End).ToArray(); if (lines.Length == 0) continue;
            var queue = new Queue<StoryWork>(); queue.Enqueue(StoryText.Make(chunk.Number, lines, PreviousContext(book, lines[0].Start, logical)));
            while (queue.Count > 0) { var next = queue.Dequeue(); if (next.Lines.Sum(l => l.Text.Length) > 10000) foreach (var part in StoryText.Split(next, logical)) queue.Enqueue(part); else result.Add(next); }
        }
        if (!result.SelectMany(w => w.Lines).Select(l => l.Sentence).Distinct().Order().SequenceEqual(all.Select(l => l.Sentence))) throw new InvalidDataException("Cut sentence");
        return result.OrderBy(w => w.Lines[0].Start).ToList();
    }
    static StoryLine[] PreviousContext(BookDocument book, int position, LogicalBlockIndex? logical)
    {
        int section = BookStructure.For(book).Boundaries.Where(b => b.Position <= position).Select(b => b.Position).DefaultIfEmpty(0).Max();
        var lines = TextIndex.For(book).Sentences.Where(s => s.Start >= section && s.Start < position)
            .Select(s => new StoryLine(s.Number, s.ParagraphNumber, s.Start, Math.Min(s.End, position), book.Text[s.Start..Math.Min(s.End, position)])).ToArray();
        if (lines.Length == 0) return [];
        var block = logical == null ? null : LogicalBlocks.At(logical, lines[^1].Start); int paragraph = lines[^1].Paragraph, length = 0; var selected = new List<StoryLine>();
        foreach (var line in lines.Reverse()) { if ((block == null ? line.Paragraph != paragraph : line.Start < block.Start) || length + line.Text.Length > 1200) break; selected.Add(line); length += line.Text.Length; }
        if (selected.Count == 0)
        {
            var last = lines[^1]; int offset = Math.Max(0, last.Text.Length - 1200), space = last.Text.IndexOf(' ', offset);
            if (space >= 0 && space < last.Text.Length - 1) offset = space + 1;
            if (offset > 0 && char.IsLowSurrogate(last.Text[offset]) && char.IsHighSurrogate(last.Text[offset - 1])) offset++;
            return [last with { Start = last.Start + offset, Text = last.Text[offset..] }];
        }
        selected.Reverse(); return selected.ToArray();
    }
    sealed class ProtocolModel(bool events, bool syntax, bool rejectRepair) : IKinshipModel
    {
        public int MainCalls, RepairCalls, Calls;
        public bool RejectRequests;
        public string Broken => syntax ? "{\"broken\":" : events ? "{\"events\":\"wrong\",\"links\":[],\"identities\":[]}" : "{\"characters\":\"wrong\",\"relations\":[],\"identities\":[]}";
        public Task<int> CountAsync(string system, string input, CancellationToken token) => Task.FromResult(100);
        public Task<string> ExtractAsync(string system, string input, CancellationToken token)
        {
            if (RejectRequests) throw new Exception("Cached pipeline contacted the model"); Calls++;
            if (system == JsonResponseRecovery.Instructions)
            {
                RepairCalls++; using var request = JsonDocument.Parse(input);
                if (request.RootElement.GetProperty("response").GetString() != Broken) throw new Exception("Repair lost raw output");
                return Task.FromResult(rejectRepair ? "{}" : events
                    ? JsonSerializer.Serialize(new EventDelta([new("n1", "Наблюдение", "Анна увидела реку", "actual", "", "current", [], [1])], [], []), Camel)
                    : JsonSerializer.Serialize(new StoryDelta([new("n1", "Анна", "female", "Героиня", "central", "Наблюдает", [1], [])], [], []), Camel));
            }
            if (system.StartsWith("STORY_DELTA_V5", StringComparison.Ordinal) || system == EventProtocol.Instructions) { MainCalls++; return Task.FromResult(Broken); }
            if (system == StoryProtocol.ImportanceInstructions)
            {
                using var request = JsonDocument.Parse(input);
                return Task.FromResult(JsonSerializer.Serialize(new ImportanceReply(request.RootElement.GetProperty("characters").EnumerateArray()
                    .Select(c => new ImportanceChoice(c.GetProperty("card").GetProperty("Id").GetString()!, "main", "Действует")).ToArray())));
            }
            if (system == EventUnderstandingProtocol.Synthesize || system == EventUnderstandingProtocol.Finalize) return Task.FromResult(EventUnderstandingChecks.NoQuestions(["e00001"]));
            throw new Exception("Unexpected protocol: " + system);
        }
    }
    sealed class DeferredIdentityModel : IKinshipModel
    {
        public const string Broken="{\"characters\":[],\"relations\":[],\"identities\":\"wrong\"}";
        public const string LaterDescription="Позже вернулась к двери";
        public int Calls,MainCalls,ReviewCalls,RepairCalls;
        public string FirstId="";
        public bool RejectRequests;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token)
        {
            if(RejectRequests)throw new Exception("Restart regenerated a pending identity request");Calls++;
            if(system==JsonResponseRecovery.Instructions){RepairCalls++;throw new IOException("Interrupted repair transport");}
            if(system==StoryProtocol.IdentityInstructions){ReviewCalls++;return Task.FromResult(Broken);}
            using var request=JsonDocument.Parse(input);
            if(system.StartsWith("STORY_DELTA_V5",StringComparison.Ordinal)){
                MainCalls++;int sentence=request.RootElement.GetProperty("current")[0].GetProperty("sentence").GetInt32();
                if(sentence==2)FirstId=request.RootElement.GetProperty("known")[0].GetProperty("Id").GetString()!;
                string id=sentence==3?FirstId:"n1",description=sentence==3?LaterDescription:"Первое наблюдение";
                return Task.FromResult(JsonSerializer.Serialize(new StoryDelta([new(id,"Анна","female",description,"central","Действует",[sentence],[])],[],[])));
            }
            if(system==StoryProtocol.ImportanceInstructions)return Task.FromResult(JsonSerializer.Serialize(new ImportanceReply(request.RootElement.GetProperty("characters").EnumerateArray()
                .Select(c=>new ImportanceChoice(c.GetProperty("card").GetProperty("Id").GetString()!,"main","Действует")).ToArray())));
            throw new Exception("Unexpected identity fixture protocol: "+system);
        }
    }
}
