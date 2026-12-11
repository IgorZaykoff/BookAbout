// Проверяет короткий контекст, совместное использование устройства и восстановление эмбеддера.
// Существенный случай — повторная проверка после уже выполненной загрузки.

using BookForm;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

static class EmbeddingRecoveryChecks
{
    const string Llm = "fixture-llm", Embedding = "fixture-embedding";
    static JsonElement Configuration() => JsonSerializer.SerializeToElement(new
    {
        context_length = 4096, eval_batch_size = 128, flash_attention = true,
        offload_kv_cache_to_gpu = false, num_experts = 4, parallel = 1
    });
    static JsonElement Instance(string id, JsonElement config) => JsonSerializer.SerializeToElement(new { id, config });
    static JsonElement Changed(JsonElement config, string name, bool remove = false)
    {
        var values = config.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        if (remove) values.Remove(name);
        else values[name] = values[name].ValueKind is JsonValueKind.True or JsonValueKind.False
            ? JsonSerializer.SerializeToElement(!values[name].GetBoolean())
            : JsonSerializer.SerializeToElement(values[name].GetInt32() + 1);
        return JsonSerializer.SerializeToElement(values);
    }
    static string Journal(string folder, JsonElement config)
    {
        string path = Path.Combine(folder, "lmstudio-memory.json");
        ResultStore.Write(path, new MemoryJournal(Llm, Instance("original", config), Embedding, null, false, true));
        return path;
    }

    public static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        root = Path.Combine(root, "embedding-recovery");
        await test("embedding_small_loaded_context_fails_before_model_changes", async () =>
        {
            string folder = Path.Combine(root, "preflight");
            using var handler = new ModelsHandler(Configuration()) { EmbeddingContext = 128 };
            handler.Instances.Add(Instance("original", Configuration()));
            using var http = new HttpClient(handler);
            await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null))
            {
                try { await session.GetAsync([new string('x', 512)], default); throw new Exception("Small embedding context accepted"); }
                catch (InvalidDataException error) { assert(error.Message.Contains("128"), "Missing context diagnostic"); }
            }
            assert(handler.Requests == 1 && handler.Loads == 0 && handler.Unloads == 0, "Preflight changed model state or triggered recovery");
            assert(!File.Exists(Path.Combine(folder, "lmstudio-memory.json")), "Rejected preflight created a recovery journal");
        });

        await test("embedding_shared_session_preserves_loaded_llm", async () =>
        {
            using var handler = new ModelsHandler(Configuration()) { EmbeddingContext = 4096 };
            handler.Instances.Add(Instance("original", Configuration()));
            using var http = new HttpClient(handler);
            await using (var session = new EmbeddingSession(http, Path.Combine(root, "shared"), Embedding, Llm, false, null))
                await session.GetAsync(["shared window"], default);
            assert(handler.Unloads == 0 && handler.Loads == 0 && handler.Instances.Count == 1, "Shared embedding session changed a loaded model");
        });

        foreach (string failure in new[] { "verify", "load-response" })
            await test("embedding_recovery_resumes_after_" + failure + "_without_duplicate_load", async () =>
            {
                string folder = Path.Combine(root, failure); var config = Configuration(); string path = Journal(folder, config);
                using var handler = new ModelsHandler(config) { FailVerificationOnce = failure == "verify", FailLoadResponseOnce = failure == "load-response" };
                using var http = new HttpClient(handler);
                await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null))
                {
                    try { await session.RecoverAsync(); throw new Exception("Injected recovery failure missing"); }
                    catch (HttpRequestException) { }
                }
                var saved = ResultStore.Read<MemoryJournal>(path);
                assert(saved.RestoreLlm && saved.LlmInstance is { } previous && JsonElement.DeepEquals(previous.GetProperty("config"), config), "Failure lost the saved configuration or recovery intent");
                assert(saved.LlmInstance!.Value.GetProperty("id").GetString() == (failure == "verify" ? "restored-1" : "original"), "Returned instance ID was not saved before verification");
                await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null))
                {
                    await session.RecoverAsync();
                    int requests = handler.Requests;
                    await session.RecoverAsync();
                    assert(handler.Requests == requests, "Completed recovery contacted the server again");
                }
                assert(handler.Loads == 1 && handler.Unloads == 0 && handler.Instances.Count == 1, "Recovery loaded a duplicate or unloaded an existing model");
                assert(!File.Exists(path), "Successful recovery left the journal pending");
                foreach (var option in config.EnumerateObject())
                    assert(handler.LoadBodies[0].TryGetProperty(option.Name, out var value) && JsonElement.DeepEquals(value, option.Value), "Restore omitted saved option " + option.Name);
            });

        await test("embedding_recovery_clears_incompatible_instance_before_restoring", async () =>
        {
            var config = Configuration();
            foreach (string option in config.EnumerateObject().Select(p => p.Name).Append("missing-option"))
            {
                string folder = Path.Combine(root, "foreign-" + option); string path = Journal(folder, config);
                var foreignConfig = option == "missing-option" ? Changed(config, "flash_attention", remove: true) : Changed(config, option);
                using var handler = new ModelsHandler(config);
                handler.Instances.Add(Instance("foreign", foreignConfig));
                using var http = new HttpClient(handler);
                await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null)) await session.RecoverAsync();
                assert(handler.Loads == 1 && handler.Unloads == 1 && handler.Instances.Count == 1, "An incompatible instance remained loaded: " + option);
                assert(!File.Exists(path), "Compatible restored instance was not verified");
            }
        });

        await test("embedding_recovery_ignores_unsent_catalog_options_without_duplicate_load", async () =>
        {
            // These additional fields occur in the project's saved LM Studio catalog.
            var savedValues = Configuration().EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            savedValues["physical_batch_size"] = JsonSerializer.SerializeToElement(1120);
            savedValues["context_checkpoints"] = JsonSerializer.SerializeToElement(32);
            savedValues["speculative_draft_model"] = JsonSerializer.SerializeToElement("");
            savedValues["speculative_draft_max_tokens"] = JsonSerializer.SerializeToElement(3);
            var savedConfig = JsonSerializer.SerializeToElement(savedValues);
            var restoredValues = Configuration().EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            restoredValues["physical_batch_size"] = JsonSerializer.SerializeToElement(256);
            var restoredConfig = JsonSerializer.SerializeToElement(restoredValues);
            foreach (bool interrupt in new[] { false, true })
            {
                string folder = Path.Combine(root, "extra-catalog-options-" + interrupt); string path = Journal(folder, savedConfig);
                using var handler = new ModelsHandler(restoredConfig) { FailVerificationOnce = interrupt };
                using var http = new HttpClient(handler);
                await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null))
                {
                    if (interrupt)
                    {
                        try { await session.RecoverAsync(); throw new Exception("Injected verification failure missing"); }
                        catch (HttpRequestException) { }
                        var pending = ResultStore.Read<MemoryJournal>(path);
                        assert(pending.RestoreLlm && JsonElement.DeepEquals(pending.LlmInstance!.Value.GetProperty("config"), savedConfig), "Recovery discarded unrecognized saved options");
                    }
                    else await session.RecoverAsync();
                }
                await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null)) await session.RecoverAsync();
                assert(handler.Loads == 1 && handler.Unloads == 0 && handler.Instances.Count == 1 && !File.Exists(path), "Unsent catalog options caused repeated load or pending recovery");
                foreach (string name in new[] { "physical_batch_size", "context_checkpoints", "speculative_draft_model", "speculative_draft_max_tokens" })
                    assert(!handler.LoadBodies[0].TryGetProperty(name, out _), "Recovery forwarded an unsupported catalog option " + name);
            }
        });

        await test("embedding_recovery_keeps_journal_when_loaded_configuration_differs", async () =>
        {
            string folder = Path.Combine(root, "wrong-restored-config"); var config = Configuration(); string path = Journal(folder, config);
            using var handler = new ModelsHandler(Changed(config, "eval_batch_size"));
            using var http = new HttpClient(handler);
            await using (var session = new EmbeddingSession(http, folder, Embedding, Llm, true, null))
            {
                try { await session.RecoverAsync(); throw new Exception("Wrong restored configuration accepted"); }
                catch (InvalidDataException) { }
            }
            assert(handler.Loads == 1 && ResultStore.Read<MemoryJournal>(path).RestoreLlm, "Unverified restoration was marked complete or retried during disposal");
        });
    }

    sealed class ModelsHandler(JsonElement restoredConfig) : HttpMessageHandler
    {
        public readonly List<JsonElement> Instances = [];
        public readonly List<JsonElement> LoadBodies = [];
        public int Requests, Loads, Unloads;
        public int? EmbeddingContext;
        public bool FailVerificationOnce, FailLoadResponseOnce;
        bool failNextCatalog;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Requests++;
            string endpoint = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && endpoint == "/api/v1/models")
            {
                if (failNextCatalog) { failNextCatalog = false; throw new HttpRequestException("Synthetic verification disconnect"); }
                JsonElement[] embeddingInstances = EmbeddingContext is { } context
                    ? [Instance("external-embedding", JsonSerializer.SerializeToElement(new { context_length = context }))] : [];
                return Json(new { models = new[] {
                    new { key = Llm, type = "llm", max_context_length = 8192, loaded_instances = Instances.ToArray() },
                    new { key = Embedding, type = "embedding", max_context_length = 8192, loaded_instances = embeddingInstances }
                } });
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (request.Method == HttpMethod.Post && endpoint == "/v1/embeddings")
                return Json(new { data = new[] { new { index = 0, embedding = new[] { 0.5f, 1f } } } });
            if (request.Method == HttpMethod.Post && endpoint == "/api/v1/models/load")
            {
                if (body.RootElement.GetProperty("model").GetString() != Llm) throw new Exception("Unexpected model load");
                LoadBodies.Add(body.RootElement.Clone());
                string id = "restored-" + ++Loads;
                Instances.Add(Instance(id, restoredConfig));
                if (FailLoadResponseOnce) { FailLoadResponseOnce = false; throw new HttpRequestException("Synthetic lost load response"); }
                if (FailVerificationOnce) { FailVerificationOnce = false; failNextCatalog = true; }
                return Json(new { instance_id = id, load_config = restoredConfig });
            }
            if (request.Method == HttpMethod.Post && endpoint == "/api/v1/models/unload")
            {
                Unloads++;
                string? id = body.RootElement.GetProperty("instance_id").GetString();
                Instances.RemoveAll(i => i.GetProperty("id").GetString() == id);
                return Json(new { });
            }
            throw new Exception("Unexpected fixture request: " + request.Method + " " + endpoint);
        }
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
