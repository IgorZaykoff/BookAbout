// Воспроизводит остановку по бюджету и балансу, остановку пользователем и продолжение по снимкам. Для
// интерфейса проверяется конкретная строка оригинала, открытая по нажатию.

using BookForm;
using System.Text.Json;

static class NonfictionWorkChecks
{
    private sealed class BalanceRejectionHandler : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                { Content = new StringContent("{\"error\":{\"code\":\"credit_balance_exhausted\",\"type\":\"insufficient_quota\"}}") });
        }
    }

    private sealed class ParallelDraftFixture : IKinshipModel
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requests;
        internal int Requests => requests;
        public int Parallelism => 3;
        public Task<int> CountAsync(string system, string input, CancellationToken token) => Task.FromResult(input.Length);
        public Task<ContextBudget> GetBudgetAsync(CancellationToken token) => Task.FromResult(new ContextBudget(16384, 4096, 1024, true));
        public async Task<string> ExtractAsync(string system, string input, CancellationToken token)
        {
            if (Interlocked.Increment(ref requests) == 3) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            using var json = JsonDocument.Parse(input);
            var rows = json.RootElement.GetProperty("core").EnumerateArray().ToArray();
            var statement = rows.Single(r => !r.GetProperty("heading").GetBoolean());
            var title = rows.Single(r => r.GetProperty("heading").GetBoolean());
            return JsonSerializer.Serialize(new NonfictionPartReading.Reading("Единица измерения",
                [new(statement.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [statement.GetProperty("id").GetInt32()])],
                [new("omit", "", "Автор", [title.GetProperty("id").GetInt32()], 0, "Заголовок.")], []), NonfictionGraphModels.Json);
        }
    }

    private static BookDocument Book() => new("stages.txt", "Этапы", "Автор",
        "Глава 1. Давление\nДавление измеряют в паскалях.\nГлава 2. Энергия\nЭнергию измеряют в джоулях.", "");

    internal static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("nonfiction_blocks_accept_repair_and_only_request_missing_sources",async () =>
        {
            var sources=NonfictionSourceIndex.Build(Book()).Sources.Take(3).Select((s,i)=>s with
                {Heading=false,Text=new[]{"В опыте температура была 30 °C.","Нагрев увеличивал давление.","Рост наблюдался только в закрытом сосуде."}[i]}).ToArray();
            var part=new NonfictionPart("demo","body","Опыт",1,3,sources.Select(s=>s.Id).ToArray(),[],[],"","prepared");
            int calls=0;
            var input=new NonfictionParts.Input(part,sources,[]);
            var result=await NonfictionBlockDraft.Draft(input,(_,payload,_)=>{
                var json=JsonSerializer.SerializeToElement(payload,NonfictionGraphModels.Json);
                var ids=json.GetProperty("core").EnumerateArray().Select(r=>r.GetProperty("id").GetInt32()).ToArray();
                assert(++calls==1?ids is [1,2,3]:ids is [3],"Already accepted rows sent for repair.");
                NonfictionBlockDraft.Item[][] blocks=calls==1?
                    [[new("thesis","В опыте было 300 °C.","","author",[1],"В опыте было 30 °C."),
                    new("evidence","Нагрев увеличивал давление.","","author",[2],"")]]:
                    [[new("condition","Сосуд должен быть закрытым.","","author",[3],"")]];
                return Task.FromResult<NonfictionBlockDraft.Reply?>(new("Опыт",blocks,[]){Rows=calls==2?
                    new(){["3"]=new("condition","Сосуд должен быть закрытым.","","author","")}:null});
            },default);
            assert(calls==2 && result.Candidate is {BlockDraft:true,Difficult:true} candidate &&
                NonfictionPartReading.Matches(input,candidate) && candidate.Edition.Reading.Theses.Single().Text.Contains("30 °C"),
                "Same-response correction, coverage or source addresses lost.");
        });
        await test("nonfiction_blocks_resume_partial_window",async () =>
        {
            var sources=NonfictionSourceIndex.Build(Book()).Sources.Take(2).Select(s=>s with {Heading=false}).ToArray();
            var input=new NonfictionParts.Input(new("partial","body","Опыт",1,2,sources.Select(s=>s.Id).ToArray(),[],[],"","prepared"),sources,[]);
            int initial=0,repairs=0;
            Task<NonfictionBlockDraft.Reply?> Read(string prompt,object payload,CancellationToken token)
            {
                if(prompt is NonfictionBlockDraft.Prompt or NonfictionBlockDraft.RowDraftPrompt)
                {
                    initial++;
                    return Task.FromResult<NonfictionBlockDraft.Reply?>(new("Опыт",[[new("context",sources[0].Text,"Автор","author",[1],"")]],[]));
                }
                var ids=JsonSerializer.SerializeToElement(payload,NonfictionGraphModels.Json).GetProperty("core").EnumerateArray().Select(r=>r.GetProperty("id").GetInt32()).ToArray();
                assert(ids is [2],"Resume included a completed source.");
                return Task.FromResult<NonfictionBlockDraft.Reply?>(++repairs==1?null:new("Опыт",[],[]){Rows=new(){["2"]=new("thesis",sources[1].Text,"Автор","author","")}});
            }
            string cache=Path.Combine(root,"saved-window");
            var pending=await NonfictionBlockDraft.Draft(input,Read,default,saveFolder:cache);
            var finished=await NonfictionBlockDraft.Draft(input,Read,default,saveFolder:cache);
            assert(pending.Candidate==null&&finished.Candidate!=null&&initial==1&&repairs==2,"The valid partial window was lost on resume.");
        });
        await test("nonfiction_block_book_completes_literary_pass_and_reopens_without_requests",async () =>
        {
            string data=Path.Combine(root,"block-book");
            int requests=0, literaryRequests=0;
            var model=new NonfictionGraphChecks.SemanticFixture((prompt,input)=>{
                requests++;
                if(prompt==NonfictionLiteraryPass.Prompt)
                {
                    literaryRequests++;
                    var blocks = input.GetProperty("blocks").EnumerateArray().Select(block =>
                        new NonfictionLiteraryPass.Row(block.GetProperty("id").GetString()!,
                            block.GetProperty("text").GetString()!.Contains("паскалях") ? "Давление в Па." : "Энергия в Дж.", [])).ToArray();
                    return new NonfictionLiteraryPass.Reply(blocks);
                }
                if(prompt==NonfictionPartAudit.DoubtPrompt)return new NonfictionPartAudit.DoubtReport([]);
                if(prompt==NonfictionPartAudit.BlockReviewPrompt)return new NonfictionPartAudit.BlockReview([]);
                var fragment=input.TryGetProperty("fragment",out var f)?f:input;
                var rows=fragment.GetProperty("core").EnumerateArray().ToArray();
                var body=rows.Single(r=>!r.GetProperty("heading").GetBoolean());
                int id=body.GetProperty("id").GetInt32();
                string value=body.GetProperty("text").GetString()!;
                if(prompt==NonfictionBlockDraft.RowDraftPrompt)
                    return new NonfictionBlockDraft.Reply("",[],[]){Rows=rows.ToDictionary(r=>r.GetProperty("id").GetInt32().ToString(),
                        r=>r.GetProperty("heading").GetBoolean()?new NonfictionBlockDraft.RowRepair("omit","Заголовок","Автор","author",""):
                            new NonfictionBlockDraft.RowRepair("thesis",value,"Автор","author",""){Group=id})};
                return new NonfictionPartReading.Reading("Измерения",[new(value,"definition","Автор","author","",[id])],
                    [new("omit","","Автор",[rows.Single(r=>r.GetProperty("heading").GetBoolean()).GetProperty("id").GetInt32()],0,"Заголовок")],[]);
            });
            var prep=NonfictionGraphChecks.Preparation(model) with {Writer=model,WriterIdentity="fixture",Literary=true,FinalLiterary=true,BlockDrafts=true};
            Task<RetellingResult> RunBook()=>NonfictionGraphPipeline.RunAll(data,Book(),NonfictionGraphPipeline.Original,0,null,default,prep);
            var first=await RunBook();
            int before=requests;
            var second=await RunBook();
            assert(Nonfiction.Ready(first)&&Nonfiction.Ready(second)&&literaryRequests==first.Nonfiction!.Passages.Count(p=>p.Blocks.Length>0)&&before==requests&&first.Text==second.Text,
                "The experimental book did not finish its literary pass or regenerated a saved block.");
        });
        await test("nonfiction_repairs_content_validation", async () =>
        {
            var book = Book();
            var sources = NonfictionSourceIndex.Build(book).Sources;
            var part = new NonfictionPart("repair", "body", "Давление", 1, 2,
                sources.Take(2).Select(s => s.Id).ToArray(), [], [], "", "prepared");
            var input = new NonfictionParts.Input(part, sources.Take(2).ToArray(), []);
            int calls = 0;
            var (candidate, _) = await NonfictionPartReading.Draft(input, (prompt, _, _) =>
            {
                calls++;
                assert(calls <= 4, "Content repair is unbounded.");
                if (calls < 4) return Task.FromResult<NonfictionPartReading.Reading?>(new("Проверка", [], [], []));
                assert(prompt.Contains(NonfictionPartReading.ValidationRecoveryInstruction), "Recovery instruction missing.");
                return Task.FromResult<NonfictionPartReading.Reading?>(new("Единица давления",
                    [new("Давление измеряют в паскалях.", "definition", "Автор", "author", "", [2])],
                    [new("omit", "Заголовок", "Автор", [1], 0, "Заголовок")], []));
            }, default, literary: true);
            assert(candidate != null && calls == 4 && NonfictionPartReading.Matches(input, candidate),
                "A cached but semantically invalid draft has no recovery path.");
        });
        await test("nonfiction_local_draft_accepts_selective_sources", async () =>
        {
            var sources = NonfictionSourceIndex.Build(Book()).Sources.Take(4).Select((source, index) => source with
            {
                Heading = index == 0,
                Text = new[] { "Давление", "Давление измеряют в паскалях.",
                    "При одинаковой силе давление падает с увеличением площади.", "Барометр измеряет атмосферное давление." }[index]
            }).ToArray();
            var part = new NonfictionPart("local-repair", "body", "Давление", 1, 4,
                sources.Select(s => s.Id).ToArray(), [], [], "", "prepared");
            var input = new NonfictionParts.Input(part, sources, []);
            foreach (bool missingBody in new[] { false, true })
            {
                int calls = 0;
                var initial = new NonfictionPartReading.Reading("Давление",
                    [new(sources[1].Text, "definition", "Автор", "author", "", [2])],
                    [new("example", sources[3].Text, "Автор", missingBody ? [4] : [3, 4], 1, "Пример измерения.")],
                    [new([1], 1, "causes", "Неверная связь с самим собой.", "", [2])]);
                var (candidate, _) = await NonfictionPartReading.Draft(input, (prompt, payload, _) =>
                {
                    calls++;
                    return Task.FromResult<NonfictionPartReading.Reading?>(initial);
                }, default, literary: true);
                var reading = candidate?.Edition.Reading;
                assert(candidate != null && NonfictionPartReading.Matches(input,candidate) &&
                    calls == 1 && reading?.Links is [] && reading.Details.SequenceEqual(initial.Details),
                    "An uncited source row caused a retry or an invented detail.");
            }
        });
        await test("nonfiction_budget_quote_accounts_for_saved_work_and_held_cost_without_sending", () =>
        {
            var book = Book();
            var all = NonfictionBudgetQuote.Calculate(book, null, .2m, .01m);
            assert(all.EstimatedNewUsd > 0 && all.RecommendedLimitUsd >= .21m + all.EstimatedNewUsd * 3,
                "Quote lost existing cost, uncertainty or safety margin.");
            string folder = Path.Combine(root, "quote-readonly");
            string reservation = Path.Combine(folder, "graph-requests", "unknown.reserve.json");
            ResultStore.Write(reservation, new { Model = StageModels.Luna, Usd = .02m, Reconciled = false, ConfirmedUsd = .003m });
            string before = ResultStore.ReadText(reservation);
            var quote = NonfictionBudgetQuote.Read(folder, book);
            assert(quote.SpentUsd == .003m && quote.HeldUsd == .017m && ResultStore.ReadText(reservation) == before,
                "Preview changed ledger or lost an unresolved charge.");
            var sources = NonfictionSourceIndex.Build(book).Sources;
            var part = new NonfictionPart("saved", "body", "", 1, 1, sources.Select(s => s.Id).ToArray(), [], [], "", "accepted");
            var doc = new NonfictionDocument(Nonfiction.PartsPolicy, ResultStore.BookId(book), NonfictionSourceIndex.Fingerprint(book),
                sources, [], [], [], [], [], [], [], [], "") { SemanticParts = [part] };
            var finished = NonfictionBudgetQuote.Calculate(book, doc, .2m, 0);
            assert(finished.EstimatedNewUsd == 0 && finished.RecommendedLimitUsd == .2m && finished.SavedParts == 1,
                "Quote charges for completed work again.");
            doc = doc with { SemanticParts = [part with { Status = "boundary-unresolved", Review = "Спорная граница" }] };
            assert(NonfictionRunStatus.Describe(doc).Contains("Спорная граница") &&
                NonfictionRunStatus.Describe(doc).Contains("0 из 1"), "Status hid the actual unfinished part.");
            return Task.CompletedTask;
        });
        await test("nonfiction_invalid_paid_cache_is_deferred_without_blocking_other_requests", async () =>
        {
            string folder = Path.Combine(root, "invalid-paid-cache");
            int calls = 0;
            Task<string> Generate(string model, string prompt, string input, int output, int attempts, string trace, CancellationToken ct) =>
                Task.FromResult(++calls == 1 ? "null" : "{\"accepted\":[1]}");
            var first = new NonfictionGraphModels(folder, .20m, Generate);
            await first.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { id = 1 }, 500, "nf-read", default);
            var replay = new NonfictionGraphModels(folder, .20m, Generate);
            replay.Restore();
            try
            {
                await replay.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { id = 1 }, 500, "nf-read", default);
                throw new Exception("Invalid paid cache was not deferred.");
            }
            catch (NonfictionDeferredRequestException e)
            {
                assert(e.InvalidResponse && e.PartialResponse == "null" && calls == 1 && replay.StopCode == null,
                    "Invalid cache was resent or blocked the book.");
            }
            var other = await replay.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { id = 2 }, 500, "nf-read", default);
            assert(other?.Accepted is [1] && calls == 2, "Later independent request did not proceed.");
        });

        await test("nonfiction_defers_incomplete_request_and_continues_other_parts_without_repayment", async () =>
        {
            string data = Path.Combine(root, "deferred-request");
            var book = Book();
            int sent = 0;
            const string partial = "{\"focus\":\"Оборванный ответ";
            Task<string> Generate(string model, string prompt, string input, int output, int attempts, string folder, CancellationToken ct)
            {
                if (++sent == 1)
                {
                    string trace = Path.Combine(folder, "requests", "interrupted");
                    ResultStore.Write(trace + ".cloud-request.json", new { stage = "nonfiction-graph", provider = "openai",
                        payload = new { model, messages = new[] { new { role = "system", content = prompt }, new { role = "user", content = input } }, max_completion_tokens = output } });
                    ResultStore.Text(trace + ".partial.txt", partial);
                    return Task.FromException<string>(new TimeoutException("Interrupted stream"));
                }
                if (prompt == NonfictionPartAudit.DoubtPrompt)
                    return Task.FromResult(JsonSerializer.Serialize(new NonfictionPartAudit.DoubtReport([])));
                var payload = JsonSerializer.Deserialize<JsonElement>(input);
                if (payload.TryGetProperty("originalRequest", out var originalRequest)) payload = originalRequest;
                var fragment = payload.TryGetProperty("fragment", out var nested) ? nested : payload;
                var rows = fragment.GetProperty("core").EnumerateArray().ToArray();
                var body = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                var heading = rows.Single(r => r.GetProperty("heading").GetBoolean());
                return Task.FromResult(JsonSerializer.Serialize(new NonfictionPartReading.Reading("Единица измерения",
                    [new(body.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [body.GetProperty("id").GetInt32()])],
                    [new("omit", "Заголовок", "Автор", [heading.GetProperty("id").GetInt32()], 0, "Заголовок")], []), NonfictionGraphModels.Json));
            }
            var reader = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("Unexpected local call"));
            var prep = NonfictionGraphChecks.Preparation(reader) with { Literary = true, WriterIdentity = StageModels.Luna };
            var interrupted = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .20m, Generate, default, prep);
            assert(interrupted.Nonfiction?.GraphRun?.RunStatus?.StopCode == "timeout" && sent == 1, "Fixture did not retain interrupted request.");
            string folder = NonfictionWork.Workspace(data, book, NonfictionGraphPipeline.Hybrid);
            string reservation = Directory.GetFiles(Path.Combine(folder, "graph-requests"), "*.reserve.json").Single();
            string retained = File.ReadAllText(reservation);
            var resumed = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .20m, Generate, default, prep);
            assert(resumed.Nonfiction?.GraphRun?.DeferredFragments is [{ PartialResponse: partial, FirstParagraph: 1 }] &&
                resumed.Nonfiction.GraphRun.RunStatus is { StopCode: null, DeferredCount: 1 } &&
                resumed.Nonfiction.Claims.Any(c => c.Text.Contains("Энергию")) && !Nonfiction.Ready(resumed) &&
                File.ReadAllText(reservation) == retained && sent == 4,
                "Deferral blocked later parts, lost the partial response/reserve or falsely completed the book.");
            int paid = sent;
            var replay = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .20m, Generate, default, prep);
            assert(sent == paid && replay.Nonfiction?.GraphRun?.DeferredFragments?.Length == 1 &&
                File.ReadAllText(reservation) == retained, "Replay retried a deferred or already completed request.");
            var approved = prep with { RepairResponses = true };
            var recovered = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .20m, Generate, default, approved);
            assert(Nonfiction.Ready(recovered) && recovered.Nonfiction?.GraphRun?.DeferredFragments == null &&
                File.ReadAllText(reservation) == retained && sent == paid + 3,
                "Approved repair did not finish the book, changed the old reserve or redid completed work.");
            int afterRepair = sent;
            var completedReplay = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .20m, Generate, default, approved);
            assert(Nonfiction.Ready(completedReplay) && sent == afterRepair,
                "Completed repair was charged again on replay.");
        });

        await test("nonfiction_context_counts_tokens_instead_of_utf8_bytes_and_keeps_cache", async () =>
        {
            string data = Path.Combine(root, "context-tokens");
            int calls = 0;
            Task<string> Generate(string model, string prompt, string input, int output, int attempts, string folder, CancellationToken ct)
            {
                calls++;
                return Task.FromResult("{\"accepted\":[1]}");
            }
            string russian = string.Concat(Enumerable.Repeat("Русский текст. ", 1800));
            string input = JsonSerializer.Serialize(new { text = russian }, NonfictionGraphModels.Json);
            assert(System.Text.Encoding.UTF8.GetByteCount(input) > 24_000 &&
                NonfictionGraphModels.InputTokens("test", input) < NonfictionGraphModels.MaxInputTokens,
                "Fixture does not distinguish bytes from tokens.");
            using var accounting = RetellingAccounting.Begin(data);
            var model = new NonfictionGraphModels(data, 1m, Generate);
            var accepted = await model.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { text = russian }, 900, "nf-read", default);
            assert(accepted?.Accepted is [1] && calls == 1 && model.StopCode == null, "Valid Russian request was rejected by byte count.");
            var replay = new NonfictionGraphModels(data, 1m, Generate);
            replay.Restore();
            await replay.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test", new { text = russian }, 900, "nf-read", default);
            assert(calls == 1, "Token admission change invalidated an already paid response.");
            var oversized = await replay.Ask<NonfictionGraphEditorial.Verification>(StageModels.Luna, "test",
                new { text = string.Concat(Enumerable.Repeat(" a", 30_000)) }, 900, "nf-read", default);
            assert(oversized == null && replay.StopCode == "context" && calls == 1, "Actual token overflow was sent to the API.");
        });

        await test("nonfiction_budget_pause_resume_preserves_paid_work_and_reports_real_reason", async () =>
        {
            string data = Path.Combine(root, "budget-resume");
            var book = Book() with { Notes = "" };
            var paid = new List<string>();
            var reader = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("Unexpected local request"));
            var prep = NonfictionGraphChecks.Preparation(reader) with
                { Literary = true, WriterIdentity = StageModels.Luna };
            Task<string> Generate(string model, string prompt, string input, int output, int attempts, string folder, CancellationToken ct)
            {
                paid.Add(SignificanceSession.Hash(new { prompt, input, output }));
                long upper = System.Text.Encoding.UTF8.GetByteCount(prompt) + System.Text.Encoding.UTF8.GetByteCount(input) + 512L;
                RetellingAccounting.CompleteCharge(RetellingAccounting.StartCharge(model), upper, 0, output, "default");
                if (prompt == NonfictionPartAudit.DoubtPrompt)
                    return Task.FromResult(JsonSerializer.Serialize(new NonfictionPartAudit.DoubtReport([]), NonfictionGraphModels.Json));
                var payload = JsonSerializer.Deserialize<JsonElement>(input);
                var fragment = payload.TryGetProperty("fragment", out var nested) ? nested : payload;
                var rows = fragment.GetProperty("core").EnumerateArray().ToArray();
                var body = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                var heading = rows.Single(r => r.GetProperty("heading").GetBoolean());
                var reading = new NonfictionPartReading.Reading("Единица измерения",
                    [new(body.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [body.GetProperty("id").GetInt32()])],
                    [new("omit", "Заголовок", "Автор", [heading.GetProperty("id").GetInt32()], 0, "Заголовок")], []);
                return Task.FromResult(JsonSerializer.Serialize(reading, NonfictionGraphModels.Json));
            }
            var stages = new List<NonfictionWorkStage>();
            var paused = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .005m,
                Generate, default, prep, stageChanged: stages.Add);
            var status = paused.Nonfiction?.GraphRun?.RunStatus;
            assert(status is { StopCode: "budget", SpentUsd: > 0, RequiredUsd: > 0 } &&
                status.RemainingUsd < status.RequiredUsd && status.Summary.Contains("Недостаточно бюджета") &&
                status.Summary.Contains("расход") && status.Summary.Contains("остаток") && !Nonfiction.Ready(paused),
                "Budget refusal was hidden, misreported or published as ready.");
            int sent = paid.Count;
            stages.Clear();
            var replay = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, .005m,
                Generate, default, prep, stageChanged: stages.Add);
            assert(paid.Count == sent && replay.Nonfiction?.GraphRun?.RunStatus?.StopCode == "budget",
                "Same-limit retry repeated paid requests.");
            var resumed = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, 1m,
                Generate, default, prep);
            assert(Nonfiction.Ready(resumed) && paid.Count > sent && paid.Distinct().Count() == paid.Count &&
                resumed.Nonfiction?.GraphRun?.RunStatus is { LimitUsd: 1m, StopCode: null, HeldUsd: 0 },
                "Raised limit failed to resume or sent a paid request twice.");
            string workspace = NonfictionWork.Workspace(data, book, NonfictionGraphPipeline.Hybrid);
            var persisted = ResultStore.Read<NonfictionRunStatus>(Path.Combine(workspace, "run-status.json"));
            assert(persisted == resumed.Nonfiction!.GraphRun!.RunStatus, "Budget state was not persisted for reopening.");
        });

        await test("nonfiction_openai_balance_stops_immediately_and_resumes_saved_work", async () =>
        {
            string data = Path.Combine(root, "openai-balance");
            var book = Book() with { Text = Book().Text + "\nГлава 3. Время\nВремя измеряют в секундах." };
            var sent = new List<string>();
            var reader = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("Unexpected local request."));
            var prep = NonfictionGraphChecks.Preparation(reader) with
                { Literary = true, WriterIdentity = StageModels.Luna, RepairResponses = true };
            using var transport = new BalanceRejectionHandler();
            using var http = new HttpClient(transport);
            using var cloud = new BookForm.Providers.CloudModelClient(http) { OpenAiKey = "synthetic" };
            bool funded = false;
            async Task<string> Generate(string model, string prompt, string input, int output, int attempts, string folder, CancellationToken ct)
            {
                sent.Add(SignificanceSession.Hash(new { prompt, input, output }));
                // Первый черновик уже сохранён. На втором запросе транспорт имитирует реальный отказ в балансе, после пополнения разрешает повтор.
                if (!funded && sent.Count == 2)
                    return (await cloud.Complete(new("openai/" + model, model, null, null, Provider: "openai"),
                        prompt, input, output, "nonfiction-graph", folder, null, ct,
                        reasoning: false, canStart: null, allowPartialOutput: false, sendAttempts: attempts)).Text;
                RetellingAccounting.CompleteCharge(RetellingAccounting.StartCharge(model), 100, 0, 50, "default");
                var payload = JsonSerializer.Deserialize<JsonElement>(input);
                var fragment = payload.TryGetProperty("fragment", out var nested) ? nested : payload;
                if (prompt == NonfictionPartAudit.DoubtPrompt) return "{\"doubts\":[]}";
                var rows = fragment.GetProperty("core").EnumerateArray().ToArray();
                var body = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                var heading = rows.Single(r => r.GetProperty("heading").GetBoolean());
                return JsonSerializer.Serialize(new NonfictionPartReading.Reading("Единица измерения",
                    [new(body.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [body.GetProperty("id").GetInt32()])],
                    [new("omit", "", "Автор", [heading.GetProperty("id").GetInt32()], 0, "Заголовок")], []),
                    NonfictionGraphModels.Json);
            }
            var paused = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, 1,
                Generate, default, prep);
            assert(paused.Nonfiction?.GraphRun?.RunStatus is { StopCode: "openai-balance", HeldUsd: 0, SpentUsd: > 0 } &&
                sent.Count == 2 && transport.Calls == 1 && paused.Nonfiction!.SemanticParts!.Count(p => p.Status == "draft") == 1,
                "Balance exhaustion triggered repair or continued sending, or lost the saved draft.");
            funded = true;
            var resumed = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Hybrid, 1,
                Generate, default, prep);
            assert(Nonfiction.Ready(resumed) && sent.Count(key => key == sent[0]) == 1 && sent.Count(key => key == sent[1]) == 2 &&
                resumed.Nonfiction?.GraphRun?.RunStatus is { StopCode: null, HeldUsd: 0 },
                "The rejected request remained blocked after funding or the saved draft was charged again.");
        });

        await test("nonfiction_work_stages_run_independently_and_reuse_saved_input", async () =>
        {
            var book = Book();
            string data = Path.Combine(root, "work-stages");
            var requests = new List<string>();
            int scoring = 0;
            var model = new NonfictionGraphChecks.SemanticFixture((prompt, input) =>
            {
                requests.Add(prompt);
                const string feedback = "Указать, что паскаль — единица измерения давления.";
                if (prompt == NonfictionPartAudit.Prompt || prompt == NonfictionPartAudit.RetryPrompt)
                {
                    var schema = JsonSerializer.SerializeToElement(StoryProtocol.Schema(prompt));
                    assert(schema.GetProperty("properties").TryGetProperty("findings", out _) &&
                        StageModels.Classify(prompt) == "nf-verify", "The model transport used an unrelated response schema.");
                    string text = input.GetProperty("draft").GetProperty("theses")[0].GetProperty("text").GetString()!;
                    assert(!text.Contains("барах"), "Verifier received the original draft instead of the revision.");
                    int[] originalIds = input.GetProperty("fragment").GetProperty("core").EnumerateArray()
                        .Select(row => row.GetProperty("id").GetInt32()).ToArray();
                    NonfictionPartAudit.Finding[] findings = text.StartsWith("Давление")
                        ? [new("thesis", 1, "Давление", [originalIds[^1]], feedback)]
                        : [];
                    int[] checkedDetails = text.StartsWith("Энергию") && prompt == NonfictionPartAudit.Prompt ? [] : [1];
                    return new NonfictionPartAudit.Report([1], checkedDetails, [], originalIds, findings);
                }

                bool revising = prompt == NonfictionPartReading.RevisionPrompt;
                assert(revising || prompt == NonfictionPartReading.ReadPrompt, "Unexpected model phase.");
                var fragment = revising ? input.GetProperty("fragment") : input;
                var rows = fragment.GetProperty("core").EnumerateArray().ToArray();
                var headline = rows.Single(r => r.GetProperty("heading").GetBoolean());
                var statement = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                string textFromBook = statement.GetProperty("text").GetString()!;
                string thesis = textFromBook;
                if (textFromBook.StartsWith("Давление"))
                {
                    if (revising)
                    {
                        var previous = input.GetProperty("feedback");
                        string draftText = input.GetProperty("draft").GetProperty("theses")[0].GetProperty("text").GetString()!;
                        assert(draftText == (previous.ValueKind == JsonValueKind.Null
                            ? "Давление измеряют в барах." : textFromBook), "Revision missed its saved predecessor.");
                        if (previous.ValueKind != JsonValueKind.Null)
                        {
                            assert(previous.GetString() is { } review && review.Contains("Тезис 1 «Давление» [абз.") &&
                                review.EndsWith(feedback, StringComparison.Ordinal), "Reviewer quote or reference lost on retry.");
                            thesis = "Паскаль — единица измерения давления.";
                        }
                    }
                    else thesis = "Давление измеряют в барах.";
                }

                return new NonfictionPartReading.Reading("Какова единица измерения?",
                    [new(thesis, "definition", "Автор", "author", "", [statement.GetProperty("id").GetInt32()])],
                    [new("omit", "", "Автор", [headline.GetProperty("id").GetInt32()], 0, "Заголовок.")], []);
            });
            var preparation = NonfictionGraphChecks.Preparation(model) with
            {
                Score = (_, _) =>
                {
                    scoring++;
                    return Task.FromResult(new Dictionary<int, double>());
                }
            };
            var index = await Stage(NonfictionWorkStage.Index);
            assert(index.Nonfiction?.Sources.Length > 0 && scoring == 0 && requests.Count == 0,
                "Index triggered computation for a later stage.");
            try
            {
                await Stage(NonfictionWorkStage.Draft);
                throw new Exception("Draft did not require a saved part plan.");
            }
            catch (InvalidDataException e) when (e.Message.Contains("Границы смысловых частей")) { }
            var parts = await Stage(NonfictionWorkStage.Parts);
            assert(parts.Nonfiction?.SemanticParts?.Length == 2 && scoring == 1 && requests.Count == 0,
                "Part preparation started the draft.");
            var draft = await Stage(NonfictionWorkStage.Draft);
            assert(draft.Nonfiction?.Claims.Length == 2 && !Nonfiction.Ready(draft) &&
                requests.SequenceEqual(Enumerable.Repeat(NonfictionPartReading.ReadPrompt, 2)), "Draft was not isolated.");
            requests.Clear();
            var partial = await Stage(NonfictionWorkStage.Review);
            string[] reviewCalls = [NonfictionPartReading.RevisionPrompt, NonfictionPartAudit.Prompt];
            assert(!Nonfiction.Ready(partial) && requests.SequenceEqual(reviewCalls.Concat(reviewCalls).Append(NonfictionPartAudit.RetryPrompt)) && scoring == 1 &&
                partial.Nonfiction?.SemanticParts is [{ Status: "draft", Review: var finding }, { Status: "accepted" }] &&
                finding?.Contains("Тезис 1 «Давление» [абз.") == true &&
                LibraryCatalog.LoadIndex(data).Variants.All(v => v.Status != "Готов"),
                "A rejected revision was published or the saved stages were regenerated.");
            requests.Clear();
            var review = await Stage(NonfictionWorkStage.Review);
            assert(Nonfiction.Ready(review) && requests.SequenceEqual(reviewCalls) && scoring == 1 &&
                review.Nonfiction?.Claims.Any(t => t.Text == "Паскаль — единица измерения давления.") == true &&
                draft.Nonfiction?.Claims.Any(t => t.Text == "Давление измеряют в барах.") == true &&
                LibraryCatalog.LoadIndex(data).Variants.Any(v => v.Status == "Готов"),
                "Review failed to publish the corrected material or did not reuse the accepted part and preserve the draft.");

            Task<RetellingResult> Stage(NonfictionWorkStage stage) =>
                NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Original, 0, null, default,
                    preparation: preparation, stage: stage);
        });

        await test("nonfiction_literary_writer_retains_thesis_and_publishes_linked_doubt", async () =>
        {
            var book = Book();
            string data = Path.Combine(root, "work-literary");
            var prompts = new List<string>();
            var writer = new NonfictionGraphChecks.SemanticFixture((prompt, input) =>
            {
                prompts.Add(prompt);
                if (prompt == NonfictionPartAudit.DoubtPrompt)
                    return new NonfictionPartAudit.DoubtReport([new("thesis", 1, "Проверьте, о какой единице говорит автор.")]);
                assert(prompt.EndsWith(NonfictionGraphPipeline.LiteraryStyle, StringComparison.Ordinal), "Literary prompt omitted.");
                var fragment = input.TryGetProperty("fragment", out var value) ? value : input;
                var rows = fragment.GetProperty("core").EnumerateArray().ToArray();
                int heading = rows.Single(r => r.GetProperty("heading").GetBoolean()).GetProperty("id").GetInt32();
                var source = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                int line = source.GetProperty("id").GetInt32();
                return new NonfictionPartReading.Reading("Что здесь измеряют?",
                    [new(source.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [line])],
                    [new("example", "Пример для проверки оформления.", "Автор", [line], 1, "Пример."),
                     new("transition", "О какой единице идёт речь?", "Автор", [heading], 1, "Подводка.")],
                    [new([1], 2, "causes", "Недопустимый адрес второго тезиса.", "", [line])]);
            });
            var reader = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("The preparation model wrote the thesis."));
            var prep = NonfictionGraphChecks.Preparation(reader) with
            {
                Literary = true, Writer = writer, WriterIdentity = "Gemma 4 26B fixture"
            };
            var stages = new List<NonfictionWorkStage>();
            var statuses = new List<ProcessingProgress>();
            var result = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Original,
                0, null, default, prep, progress: new NonfictionWork.Progress<ProcessingProgress>(statuses.Add),
                stageChanged: stages.Add);
            assert(stages.SequenceEqual(Enum.GetValues<NonfictionWorkStage>().Where(s=>s!=NonfictionWorkStage.Literary)) &&
                statuses.Any(p => p.Activity == ProcessingActivity.Started) &&
                statuses.Count(p => p.Activity == ProcessingActivity.Started) == statuses.Count(p => p.Activity == ProcessingActivity.Finished) &&
                statuses.Any(p => p.Total == 2), "Full run omitted a stage, part counter or request activity.");
            assert(Nonfiction.Ready(result) && prompts.Count == 6 && prompts.Count(p => p == NonfictionPartAudit.DoubtPrompt) == 2 &&
                result.Nonfiction?.Arguments.Length == 0 &&
                result.Nonfiction!.Passages.All(p => p.Blocks.Select(b => b.Kind).SequenceEqual(["transition", "thesis", "example"])) &&
                result.Parts.All(p => p.Paragraphs.All(b => b.Sources.Length > 0) &&
                    !p.Paragraphs[1].Text.Contains("Сомнение ИИ", StringComparison.Ordinal)) &&
                result.Nonfiction.Passages.All(p=>p.Blocks.Any(b=>!string.IsNullOrEmpty(b.Doubt))),
                "An advisory doubt blocked publication, detached a link, or changed thesis layout.");

            int previousRequests = prompts.Count;
            var replay = await NonfictionGraphPipeline.RunAll(data, book, NonfictionGraphPipeline.Original,
                0, null, default, prep);
            assert(Nonfiction.Ready(replay) && prompts.Count == previousRequests,
                "Full run repeated model requests instead of using saved results.");

        });

        await test("nonfiction_switch_to_gemma_preserves_luna_drafts_and_plan", async () =>
        {
            var book = Book();
            string data = Path.Combine(root, "work-switch-writer");
            var luna = new NonfictionGraphChecks.SemanticFixture((_, input) =>
            {
                var rows = input.GetProperty("core").EnumerateArray().ToArray();
                var text = rows.Single(r => !r.GetProperty("heading").GetBoolean());
                var title = rows.Single(r => r.GetProperty("heading").GetBoolean());
                return new NonfictionPartReading.Reading("Единица измерения",
                    [new(text.GetProperty("text").GetString()!, "definition", "Автор", "author", "", [text.GetProperty("id").GetInt32()])],
                    [new("omit", "", "Автор", [title.GetProperty("id").GetInt32()], 0, "Заголовок.")], []);
            });
            var before = NonfictionGraphChecks.Preparation(luna) with
                { Literary = true, Writer = luna, WriterIdentity = StageModels.Luna };
            await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, 0, null, default,
                preparation: before, stage: NonfictionWorkStage.Parts);
            var original = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Hybrid, 0, null, default,
                preparation: before, stage: NonfictionWorkStage.Draft);
            var gemma = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("An existing draft was regenerated."));
            var after = before with
            {
                Writer = gemma, WriterIdentity = "Gemma fixture",
                Score = (_, _) => throw new Exception("A compatible part plan was regenerated.")
            };
            await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Original, 0, null, default,
                preparation: after, stage: NonfictionWorkStage.Parts);
            var resumed = await NonfictionGraphPipeline.Run(data, book, NonfictionGraphPipeline.Original, 0, null, default,
                preparation: after, stage: NonfictionWorkStage.Draft);
            assert(original.Nonfiction?.Claims.Length == 2 && resumed.Nonfiction?.Claims.Length == 2 &&
                resumed.Text == original.Text && resumed.Nonfiction.GraphRun?.RunStatus is { StopCode: null, SpentUsd: 0 },
                "Switching the writer lost drafts or changed their original references.");
        });

        await test("nonfiction_local_drafts_use_three_workers_and_resume_without_requests", async () =>
        {
            var book = Book() with { Text = "Глава 1. Давление\nДавление измеряют в паскалях.\n" +
                "Глава 2. Энергия\nЭнергию измеряют в джоулях.\nГлава 3. Время\nВремя измеряют в секундах." };
            string data = Path.Combine(root, "work-parallel-writer");
            var writer = new ParallelDraftFixture();
            var prep = NonfictionGraphChecks.Preparation(writer) with
                { Literary = true, Writer = writer, WriterIdentity = "three-slot-writer" };
            await Stage(NonfictionWorkStage.Parts);
            var draft = await Stage(NonfictionWorkStage.Draft);
            var replay = await Stage(NonfictionWorkStage.Draft);
            assert(writer.Requests == 3 && draft.Nonfiction?.SemanticParts?.All(p => p.Status == "draft") == true &&
                draft.Nonfiction.Claims.Length == 3 && replay.Text == draft.Text,
                "Draft workers did not overlap, did not save all parts, or repeated saved work.");

            Task<RetellingResult> Stage(NonfictionWorkStage stage) => NonfictionGraphPipeline.Run(data, book,
                NonfictionGraphPipeline.Original, 0, null, default, preparation: prep, stage: stage);
        });

        await test("nonfiction_work_boundaries_move_only_on_valid_local_review_and_resume", async () =>
        {
            var book = Book() with { Text = string.Join("\n", Enumerable.Range(1, 145)
                .Select(i => $"Наблюдение {i:D2} описывает условия испытания.")) };
            string data = Path.Combine(root, "work-local-boundaries");
            string identity = NonfictionGraphPipeline.Hybrid;
            var settings = new ChunkSettings(400);
            var sources = NonfictionSourceIndex.Build(book).Sources;
            var logical = NonfictionParts.Assemble(book, ResultStore.SaveBook(data, book), sources);
            var baseline = await NonfictionParts.Divide(logical, new Dictionary<int, double>(), settings, [], default);
            int localCalls = 0, cloudCalls = 0, scoreCalls = 0;
            var moves = new Dictionary<int, int>();
            using var stop = new CancellationTokenSource();
            var reader = new NonfictionGraphChecks.SemanticFixture((prompt, input) =>
            {
                assert(prompt == NonfictionParts.BoundaryReviewPrompt, "A different stage was started.");
                localCalls++;
                var seams = input.GetProperty("seams").EnumerateArray().ToArray();
                if (localCalls == 1)
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
                if (localCalls == 3) throw new TimeoutException("Local review timed out.");
                return new NonfictionParts.BoundaryReview(seams.Select((s, i) =>
                {
                    int before = s.GetProperty("before").GetInt32();
                    int alternative = s.GetProperty("alternatives")[0].GetProperty("before").GetInt32();
                    if (i == 0)
                    {
                        moves.Add(before, alternative);
                        return new NonfictionParts.BoundaryMove(before, alternative, "move", "Довод завершается перед новым стыком.");
                    }
                    return i == 1 ? new(before, alternative, "keep", "Не хватает контекста.") :
                        new(before, 9999, "move", "Граница вне списка допустимых.");
                }).ToArray());
            });
            var prep = NonfictionGraphChecks.Preparation(reader) with
            {
                Settings = settings,
                Score = (_, _) => { scoreCalls++; return Task.FromResult(new Dictionary<int, double>()); }
            };
            Task<string> Cloud(string _, string _1, string _2, int _3, int _4, string _5, CancellationToken _6)
            {
                cloudCalls++;
                throw new InvalidOperationException("Boundary review reached the paid API.");
            }
            var outline = await NonfictionGraphPipeline.Run(data, book, identity, 1, Cloud, default,
                preparation: prep, stage: NonfictionWorkStage.Index);
            string folder = NonfictionWork.Workspace(data, book, identity);
            string planPath = Path.Combine(folder, "working", "part-plan.json");
            var first = baseline[0].Part with { BoundaryReason = "Уже подтверждено в предыдущем запуске." };
            var tail = outline.Nonfiction!.SemanticParts!.Single() with
            {
                Id = baseline[1].Part.Id,
                FirstParagraph = baseline[1].Part.FirstParagraph,
                Sources = sources.Skip(baseline[0].Rows.Length).Select(s => s.Id).ToArray(),
                Context = baseline[0].Rows.TakeLast(3).Select(s => s.Id).ToArray()
            };
            ResultStore.Write(planPath, new { Inputs = outline.Nonfiction.InputsHash, Parts = new[] { first, tail } });
            string savedPlan = ResultStore.ReadText(planPath);
            try
            {
                await NonfictionGraphPipeline.Run(data, book, identity, 1, Cloud, stop.Token,
                    preparation: prep, stage: NonfictionWorkStage.Parts);
                throw new Exception("Stage stop was ignored.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            assert(ResultStore.ReadText(planPath) == savedPlan, "Cancellation replaced the saved part plan.");

            var result = await NonfictionGraphPipeline.Run(data, book, identity, 1, Cloud, default,
                preparation: prep, stage: NonfictionWorkStage.Parts);
            var parts = result.Nonfiction!.SemanticParts!;
            assert(moves.Count > 0 && localCalls == 3 && cloudCalls == 0 &&
                parts.All(p => p.Status == "prepared") && parts.SelectMany(p => p.Sources).SequenceEqual(sources.Select(s => s.Id)),
                "Local refusal or timeout interrupted the stage or triggered a paid request.");
            assert(parts.Select(p => p.FirstParagraph).SequenceEqual(
                baseline.Select(p => moves.GetValueOrDefault(p.Part.FirstParagraph, p.Part.FirstParagraph))),
                "An uncertain or unlisted recommendation moved a seam, or an eligible move was lost.");
            var plan = ResultStore.Read<JsonElement>(planPath);
            var savedFirst = JsonSerializer.Deserialize<NonfictionPart>(plan.GetProperty("Parts")[0].GetRawText());
            assert(JsonSerializer.Serialize(savedFirst) == JsonSerializer.Serialize(first),
                "An already prepared part changed and invalidated its cache.");
            await NonfictionGraphPipeline.Run(data, book, identity, 1, Cloud, default,
                preparation: prep, stage: NonfictionWorkStage.Parts);
            assert(localCalls == 3 && cloudCalls == 0 && scoreCalls == 2,
                "A completed part plan recomputed embeddings or repeated model calls.");
        });

        await test("nonfiction_work_button_opens_selected_stage_with_original", () =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                string? previous = Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
                try
                {
                    string data = Path.Combine(root, "work-ui");
                    var book = Book();
                    Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", data);
                    using var form = new BookSettingsForm(false);
                    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name, flags)!.GetValue(form)!;
                    form.Show();
                    string bookFolder = ResultStore.SaveBook(data, book);
                    var opening = form.LoadBookAsync(Path.Combine(bookFolder, "book.json"), true);
                    Pump(() => opening.IsCompleted);
                    opening.GetAwaiter().GetResult();
                    Field<TabControl>("mainTabs").SelectedTab = Field<TabPage>("boundaryPage");
                    var archive = Field<Button>("nonfictionArchive");
                    assert(archive.Visible && archive.Enabled, "Saved stages are unreachable from the thesis workspace.");
                    archive.PerformClick();
                    Field<ComboBox>("nonfictionWorkStages").SelectedIndex = (int)NonfictionWorkStage.Index;
                    Pump(() => form.ViewRestoration.IsCompleted);
                    assert(Field<Button>("createRetelling").Text == "Запустить всё", "Full-run button is not labelled clearly.");
                    var prepareIndex = Task.Run(() => NonfictionGraphPipeline.Run(data, book,
                        NonfictionGraphPipeline.Original, 0, null, default, stage: NonfictionWorkStage.Index));
                    Pump(() => prepareIndex.IsCompleted);
                    prepareIndex.GetAwaiter().GetResult();
                    string folder = NonfictionWork.Workspace(data, book, NonfictionGraphPipeline.Original);
                    assert(File.Exists(NonfictionWork.Snapshot(folder, NonfictionWorkStage.Index)) &&
                        !File.Exists(NonfictionWork.Snapshot(folder, NonfictionWorkStage.Parts)), "The saved index is missing.");
                    var stop = Field<Button>("nonfictionStopShow");
                    assert(stop.Visible && stop.Enabled && stop.Text == "Stop&Show", "Stop&Show is inaccessible.");
                    stop.PerformClick();
                    Pump(() => form.OwnedForms.OfType<NonfictionReaderForm>().Any());
                    using var reader = form.OwnedForms.OfType<NonfictionReaderForm>().Single();
                    var split = reader.Controls.OfType<SplitContainer>().Single();
                    const System.Reflection.BindingFlags readerFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var tabs = (TabControl)typeof(NonfictionReaderForm).GetField("tabs", readerFlags)!.GetValue(reader)!;
                    assert(split.Panel1.Controls.OfType<RichTextBox>().Single().Text.Contains("Давление измеряют") &&
                        tabs.SelectedTab?.Text == "Индекс оригинала", "Comparison missed the original or working index.");
                    var grid = tabs.SelectedTab!.Controls.OfType<DataGridView>().Single();
                    grid.CurrentCell = grid[0, 1];
                    var source = NonfictionSourceIndex.Build(book).Sources.Single(s => s.Text.Contains("Давление измеряют"));
                    Pump(() => reader.SelectedSourceId == source.Id);
                    var evidence = (DataGridView)typeof(NonfictionReaderForm).GetField("evidence", readerFlags)!.GetValue(reader)!;
                    assert(evidence.Rows.Count == 1 && (string?)evidence[1, 0].Value == source.Text,
                        "The working index displayed evidence from a different original range.");

                    var pausedBudget = new NonfictionRunStatus("budget", "Недостаточно бюджета для следующего запроса.",
                        "Черновик тезисов", .10m, .0979014m, 0, .003m);
                    string hybridFolder = NonfictionWork.Workspace(data, book, NonfictionGraphPipeline.Hybrid);
                    ResultStore.Write(Path.Combine(hybridFolder, "run-status.json"), pausedBudget);
                    Field<ComboBox>("nonfictionEditor").SelectedIndex = 0;
                    Pump(() => form.ViewRestoration.IsCompleted);
                    var resume = Field<Button>("nonfictionContinue");
                    var limit = Field<NumericUpDown>("nonfictionLimit");
                    limit.Value = .10m;
                    assert(resume.Visible && !resume.Enabled &&
                        Field<TextBox>("chunkStatus").Text.Contains("Недостаточно бюджета") &&
                        Field<TextBox>("chunkStatus").Text.Contains("$0.0979014") &&
                        Field<TextBox>("chunkStatus").Text.Contains("$0.0020986"),
                        "Reopened UI hid the true stop reason, precise spend or remainder.");
                    limit.Value = .11m;
                    assert(resume.Enabled, "Raising the total book limit did not enable resume.");

                    using var active = new CancellationTokenSource();
                    typeof(BookSettingsForm).GetField("nonfictionWorkRunning", flags)!.SetValue(form, true);
                    typeof(BookSettingsForm).GetField("chunkCancellation", flags)!.SetValue(form, active);
                    typeof(BookSettingsForm).GetMethod("SetChunkBusy", flags)!.Invoke(form, [true]);
                    assert(stop.Enabled, "The form disabled Stop&Show during processing.");
                    stop.PerformClick();
                    assert(active.IsCancellationRequested && !stop.Enabled, "Stop&Show did not request cancellation.");
                    typeof(BookSettingsForm).GetField("chunkCancellation", flags)!.SetValue(form, null);
                    typeof(BookSettingsForm).GetField("nonfictionWorkRunning", flags)!.SetValue(form, false);
                    done.SetResult();

                    void Pump(Func<bool> completed)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        while (!completed() && timer.Elapsed < TimeSpan.FromSeconds(8))
                        {
                            Application.DoEvents();
                            Thread.Sleep(10);
                        }
                        assert(completed(), "The UI operation did not finish.");
                    }
                }
                catch (Exception ex) { done.SetException(ex); }
                finally { Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", previous); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return done.Task;
        });
    }
}
