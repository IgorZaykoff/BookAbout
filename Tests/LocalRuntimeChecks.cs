// Проверяет настройки локальных моделей и порядок векторизации. Для аппаратного прогона предусмотрена
// отдельная команда с явным выбором данных.

using System.Text.Json;
using BookForm;

internal static class LocalRuntimeChecks
{
    internal static Task Settings()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var view = new MelloWorkspace();
                ModelOption[] options = [new("runtime-a", "A", 32768), new("runtime-b", "B", 32768)];
                view.ShowLocalModels(options);
                foreach (var (idx, window, slots) in new[] { (0,8192,2), (1,12288,5) })
                {
                    view.RuntimeModel.SelectedIndex = idx;
                    view.RuntimeContext.Text = window.ToString();
                    view.RuntimeStreams.Text = slots.ToString();
                    view.SaveLocalRuntime();
                }
                var restored = new MelloWorkspace();
                restored.ShowLocalModels([]);
                foreach (var (id, window, slots) in new[] { ("runtime-a",8192,2), ("runtime-b",12288,5) })
                {
                    restored.RuntimeModel.SelectedItem = restored.RuntimeModel.Items.Cast<ModelOption>().Single(m => m.Id == id);
                    using var http = new HttpClient();
                    using var client = new KinshipModel(http, "LM Studio", id, "", localParallelism:1, localContextTokens:4096);
                    if (restored.RuntimeStreams.Text != slots.ToString() || restored.RuntimeContext.Text != window.ToString() ||
                        client.Parallelism != slots || LocalModelSettings.For(id).ContextTokens != window)
                        throw new Exception("Настройки рабочего интерфейса не дошли до клиента модели.");
                }
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal static async Task Embeddings(string folder)
    {
        const string model = "runtime-test-embedding";
        new LocalModelSettings(4096, 2).Save(model, 8192, true);
        using var http = new HttpClient(new EmbeddingBatches(model));
        await using var session = new EmbeddingSession(http, folder, model, "", false, null);
        var ids = Enumerable.Range(1, 16).Append(1).ToArray();
        var vectors = await session.GetAsync(ids.Select(i => i.ToString()).ToArray(), default);
        if (session.Computed != 16 || !vectors.Select(v => (int)v[0]).SequenceEqual(ids))
            throw new Exception("Нарушен порядок векторов двух пакетов или потерян повторяющийся фрагмент.");
    }

    private sealed class EmbeddingBatches(string model) : HttpMessageHandler
    {
        private readonly TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object result;
            if (request.Method == HttpMethod.Get)
                result = new { models = new[] { new { key=model, type="embedding", max_context_length=8192,
                    loaded_instances=new[] { new { id=model, config=new {context_length=4096} } } } } };
            else if (request.RequestUri!.AbsolutePath == "/v1/embeddings")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var inputs = body.RootElement.GetProperty("input").EnumerateArray().Select(e=>int.Parse(e.GetString()!)).ToArray();
                if (inputs[0] == 1) await second.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                else second.TrySetResult();
                result = new { data = inputs.Select((id, index) => new { index, embedding = new[]{ id, 1 } }).Reverse() };
            }
            else throw new Exception("Неожиданный запрос " + request.RequestUri);
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)) };
        }
    }

    // Use an isolated settings root and an already-loaded instance, so a smoke test never evicts the user's models.
    internal static async Task Live(string folder, string model)
    {
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", Path.Combine(folder, "data"));
        using var http = NonfictionLocalModel.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        using var catalog = JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:1234/api/v1/models", token));
        var entry = catalog.RootElement.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("key").GetString() == model);
        var config = entry.GetProperty("loaded_instances").EnumerateArray().First().GetProperty("config");
        var settings = new LocalModelSettings(config.GetProperty("context_length").GetInt32(), config.GetProperty("parallel").GetInt32());
        settings.Save(model, entry.GetProperty("max_context_length").GetInt32());
        using var kinship = new KinshipModel(http, "LM Studio", model, "", localOutputTokens:128);
        var schema = new { type="object", properties=new { id = new { type="integer" } }, required=new[]{"id"}, additionalProperties=false };
        int count = Math.Min(settings.Streams + 1, 10);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var results = await ParallelWork.Map(Enumerable.Range(1, count).ToArray(), kinship.Parallelism, async i =>
        {
            kinship.TracePrefix = Path.Combine(folder, $"part-{i}");
            var answer = await kinship.ExtractAttempt("Верни номер фрагмента в поле id.", $"Фрагмент {i}.", token, schema);
            using var doc = JsonDocument.Parse(answer);
            return doc.RootElement.GetProperty("id").GetInt32();
        }, token);
        if (!results.SequenceEqual(Enumerable.Range(1, count))) throw new Exception("Нарушен порядок фрагментов.");
        var traces = Directory.GetFiles(folder, "*.request.json");
        if (traces.Length != count || traces.Any(p => ResultStore.Read<JsonElement>(p).GetProperty("reasoning_effort").GetString() != "none"))
            throw new Exception("Расходятся количество запросов или режим reasoning.");
        var report = new { model, settings, requests=count, results, seconds=watch.Elapsed.TotalSeconds };
        ResultStore.Write(Path.Combine(folder, "local-runtime.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(report));
    }
}
