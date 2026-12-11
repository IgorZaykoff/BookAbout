// Подставляет ответы транспорта локального сервиса. Проверяет поведение при прерывании обмена и
// сохранение причин ошибки.

using BookForm;
using System.Net;
using System.Text.Json;
using System.Net.WebSockets;

static class NonfictionLocalTransportChecks
{
    public static async Task Run(Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("nonfiction_local_transport_refuses_external_and_unrelated_routes", async () =>
        {
            var recorder = new Recorder();
            using var invoker = new HttpMessageInvoker(new NonfictionLocalModel.LocalRequestsOnly(recorder));
            foreach (string address in new[] {
                "https://api.openai.com/v1/responses", "http://127.0.0.1:1234/v1/responses",
                "http://127.0.0.1:1235/api/v1/models", "http://localhost:1234/api/v1/models",
                "ws://elsewhere.invalid:1234/llm", "http://user@127.0.0.1:1234/api/v1/models"
            })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                try { using var unexpected = await invoker.SendAsync(request, default); throw new Exception("Blocked route reached transport: " + address); }
                catch (InvalidOperationException) { }
            }
            assert(recorder.Count == 0, "Contacted a destination outside the local endpoint list");
            using var catalog = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:1234/api/v1/models");
            using var response = await invoker.SendAsync(catalog, default);
            using var socket = new ClientWebSocket();
            try { await socket.ConnectAsync(new Uri("ws://127.0.0.1:1234/llm"), invoker, default); }
            catch (WebSocketException) { }
            assert(recorder.Count == 2, "Local catalogue or tokenizer handshake was blocked");
        });
        await test("nonfiction_admission_does_not_trust_an_existing_key_or_stage_profile", async () =>
        {
            using var client = new HttpClient(new Recorder());
            using var openai = new KinshipModel(client, "GPT API", StageModels.Luna, "fixture");
            using var ollama = new KinshipModel(client, "Ollama", "fixture", "");
            using var router = new StageModelRouter(client, StageModels.Defaults(), "fixture", "");
            await using var editor = new NonfictionLocalModel("local-fixture-12b");
            assert(NonfictionLocalModel.Allows(null) && NonfictionLocalModel.Allows(editor), "Offline options unavailable");
            assert(!NonfictionLocalModel.Allows(openai) && !NonfictionLocalModel.Allows(ollama) && !NonfictionLocalModel.Allows(router),
                "Generic model configuration bypassed the nonfiction transport restriction");
        });
        await test("nonfiction_local_editor_reuses_existing_instance_without_unloading", async () =>
        {
            using var http=new HttpClient(new LoadedLocalCatalog());
            using var model=new KinshipModel(http,"LM Studio","gemma-4-12b","",1,8192,4096);
            var budget=await model.GetBudgetAsync(default);
            assert(budget.Capacity==8192 && model.LocalInstance=="borrowed" && model.OwnedLocalInstance==null,
                "Using the existing instance changed its context or took ownership");
            assert(LocalModelSettings.For("unassigned-editor").Streams==1,"Unassigned model was multiplied");
            assert(LocalModelSettings.For("gemma-4-12b").Streams==3,"Local profile parallelism ignored");
        });
        await test("nonfiction_local_context_tolerates_two_percent_and_reuses_actual_window", async () =>
        {
            foreach (var example in new[] { (Actual: 16128, Preloaded: false), (Actual: 15680, Preloaded: false),
                (Actual: 16320, Preloaded: false), (Actual: 16128, Preloaded: true) })
            {
                using var handler = new AdjustedContextCatalog(example.Actual, example.Preloaded);
                using var http = new HttpClient(handler);
                using var model = new KinshipModel(http, "LM Studio", "context-fixture", "", 3, 16000, 4096);
                var first = await model.GetBudgetAsync(default);
                var repeated = await model.GetBudgetAsync(default);
                assert(first.Capacity == example.Actual && first.AvailableInput > 0 && repeated == first &&
                    model.LocalInstance == "context-fixture" && handler.Loads == (example.Preloaded ? 0 : 1),
                    "The actual context was rejected, budgeted incorrectly or caused a second load.");
            }
            foreach (int actual in new[] { 15679, 16321, 4096 })
            {
                using var handler = new AdjustedContextCatalog(actual, false);
                using var http = new HttpClient(handler);
                using var model = new KinshipModel(http, "LM Studio", "context-fixture", "", 3, 16000, 4096);
                try
                {
                    await model.GetBudgetAsync(default);
                    throw new Exception("Accepted a window outside the allowed range.");
                }
                catch (InvalidDataException e) when (e.Message.Contains("2%", StringComparison.Ordinal)) { }
            }
        });
        await test("nonfiction_local_writer_clears_memory_before_loading_three_slots", async () =>
        {
            using var handler = new SwitchingCatalog();
            using var http = new HttpClient(new NonfictionLocalModel.LocalRequestsOnly(handler));
            using var writer = new KinshipModel(http, "LM Studio", "gemma-26", "", 3, 16384, 4096);
            await writer.GetBudgetAsync(default);
            assert(handler.Loads == 1 && handler.Released.ToHashSet().SetEquals(["reader", "embed", "old-writer"]),
                "The previous models coexisted with the three-slot writer.");

            using var failing = new SwitchingCatalog { RejectUnload = true };
            using var blockedHttp = new HttpClient(failing);
            using var blocked = new KinshipModel(blockedHttp, "LM Studio", "gemma-26", "", 3, 16384, 4096);
            try
            {
                await blocked.GetBudgetAsync(default);
                throw new Exception("Unconfirmed release did not block writer load.");
            }
            catch (HttpRequestException error)
            {
                assert(failing.Loads == 0 && error.Message.Contains("не выгрузил"), "Wrong failure or writer loaded before cleanup.");
            }
        });
    }

    sealed class Recorder : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }
    sealed class LoadedLocalCatalog : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(request.Method!=HttpMethod.Get)throw new Exception("Borrowed model was reconfigured or unloaded");
            const string catalog="""{"models":[{"key":"gemma-4-12b","max_context_length":32768,"loaded_instances":[{"id":"borrowed","config":{"context_length":8192,"parallel":1}}]}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(catalog)});
        }
    }

    sealed class AdjustedContextCatalog(int actualContext, bool loaded) : HttpMessageHandler
    {
        internal int Loads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string id = "context-fixture";
            var config = new { context_length = actualContext, parallel = 3 };
            if (request.Method == HttpMethod.Get)
            {
                var instances = loaded ? new[] { new { id, config } } : [];
                return Json(new { models = new[] { new { key = id, max_context_length = 65536, loaded_instances = instances } } });
            }
            if (request.RequestUri!.AbsolutePath != "/api/v1/models/load" || loaded)
                throw new InvalidOperationException("An accepted instance was reconfigured.");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.RootElement.GetProperty("context_length").GetInt32() != 16000)
                throw new InvalidOperationException("The request did not use the configured context.");
            loaded = true;
            Loads++;
            return Json(new { instance_id = id, load_config = config });
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    sealed class SwitchingCatalog : HttpMessageHandler
    {
        readonly Dictionary<string, string> models = new()
            { ["gemma-12"] = "reader", ["embedding"] = "embed", ["gemma-26"] = "old-writer" };
        internal readonly List<string> Released = [];
        internal int Loads;
        internal bool RejectUnload;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                return Json(new { models = models.Select(m => new
                {
                    key = m.Key, max_context_length = 65536,
                    loaded_instances = string.IsNullOrEmpty(m.Value) ? [] :
                        new[] { new { id = m.Value, config = new { context_length = 16384, parallel = 1 } } }
                }) });
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri!.AbsolutePath.EndsWith("/unload"))
            {
                if (RejectUnload) return new(HttpStatusCode.Conflict);
                string id = body.RootElement.GetProperty("instance_id").GetString()!;
                models[models.Single(m => m.Value == id).Key] = "";
                Released.Add(id);
                return Json(new { });
            }
            int slots = body.RootElement.GetProperty("parallel").GetInt32();
            int context = body.RootElement.GetProperty("context_length").GetInt32();
            if (models.Values.Any(v => v.Length > 0) || slots != 3 || context != 16384)
                throw new Exception("Load did not wait for empty memory or use the requested context and slots.");
            Loads++;
            return Json(new { instance_id = "writer", load_config = new { context_length = context, parallel = slots } });
        }

        static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }
}
