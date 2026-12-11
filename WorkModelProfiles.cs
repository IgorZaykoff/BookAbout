// Определяет профили моделей для каждого маршрута и ограничение обращений Luna. Подпись выбора
// учитывает назначения, влияющие на совместимость сохранённой работы.

using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using BookForm.Providers;

namespace BookForm;

internal enum BookWorkRoute { CompactPlan, Significance, FullGraph, FastGraph, FullFragments, FragmentDigest }
internal enum WorkModelProfile { Economy, Balanced, Quality }
internal sealed record WorkModelStage(string Key, string Title, string Operation);

internal sealed record WorkModelSelection(WorkModelProfile Profile, int PaidLimit)
{
    internal const string Small = "@gemma4:12b", Large = "@gemma4:26b", Luna = "openai/" + StageModels.Luna;
    internal const string CachePrefix = "work-profile/";
    public Dictionary<WorkModelProfile, Dictionary<string, string>>? ModelOverrides { get; init; }

    private static readonly WorkModelStage Map = new("map", "Карта", "scene-map");
    private static readonly WorkModelStage WriteScene = new("writing", "Написание", "scene-write");
    private static readonly WorkModelStage ReviewScene = new("review", "Проверка", "scene-review");
    private static readonly WorkModelStage[][] RouteStages =
    [
        [WriteScene, ReviewScene],
        [Map, WriteScene, ReviewScene],
        [new("extraction", "Извлечение", "experiment-entities-1"), new("graph", "Граф", "graph-local-1"),
            new("structure", "Формирование тезисов", "structure-1"), new("writing", "Текст и проверка", "theses-write-0001")],
        [new("extraction", "Извлечение", "fast-graph-cards"), new("writing", "Текст и проверка", "fast-graph-write")],
        [new("draft", "Черновик", "thesis-fragment-draft"), new("review", "Сверка и редактура", "thesis-fragment-review")],
        [new("cards", "Тезисы и примеры", "fast-fragment-cards")]
    ];

    internal static IReadOnlyList<WorkModelStage> Stages(BookWorkRoute route) => RouteStages[(int)route];
    internal bool UsesLuna(BookWorkRoute route) => Stages(route).Any(stage => Model(route, stage.Operation) == Luna);
    internal int RequestLimit(BookWorkRoute route) => UsesLuna(route) ? Math.Clamp(PaidLimit, 1, 50000) : 0;

    internal string Identity(BookWorkRoute route)
    {
        string key = CachePrefix + "v1/" + route + "/" + Profile;
        var changes = OverridesFor(route);
        return changes == null ? key : key + "/models-" + ResultStore.Hash(JsonSerializer.Serialize(changes));
    }

    internal Dictionary<string, string>? OverridesFor(BookWorkRoute route)
    {
        var changes = ModelOverrides?.GetValueOrDefault(Profile);
        if (changes == null) return null;
        var effective = Stages(route).Where(stage => changes.TryGetValue(stage.Key, out string? model) &&
            !string.IsNullOrWhiteSpace(model) && model != DefaultModel(stage.Operation))
            .ToDictionary(stage => stage.Key, stage => changes[stage.Key]);
        return effective.Count == 0 ? null : effective;
    }

    internal WorkModelSelection WithModel(BookWorkRoute route, string stage, string model)
    {
        if (!Stages(route).Any(item => item.Key == stage)) return this;
        var changes = OverridesFor(route) ?? new();
        changes[stage] = model;
        return WithOverrides(route, changes);
    }

    internal WorkModelSelection WithOverrides(BookWorkRoute route, Dictionary<string, string>? changes)
    {
        var profiles = ModelOverrides == null ? new Dictionary<WorkModelProfile, Dictionary<string, string>>() : new(ModelOverrides);
        if (changes == null) profiles.Remove(Profile);
        else
        {
            profiles[Profile] = changes;
            var effective = (this with { ModelOverrides = profiles }).OverridesFor(route);
            if (effective == null) profiles.Remove(Profile);
            else profiles[Profile] = effective;
        }
        return this with { ModelOverrides = profiles.Count == 0 ? null : profiles };
    }

    internal static WorkModelSelection Default(BookWorkRoute route) =>
        new(WorkModelProfile.Economy, route == BookWorkRoute.FullFragments ? 2000 : 800);

    internal static string? Family(string id,ModelOption[] catalogue)
    {
        var architecture=catalogue.FirstOrDefault(m=>m.Id.Equals(id,StringComparison.OrdinalIgnoreCase))?.Architecture;
        if(!string.IsNullOrWhiteSpace(architecture))return architecture.ToLowerInvariant();
        if(id.Contains("gemma-4",StringComparison.OrdinalIgnoreCase)||id.StartsWith("@gemma4",StringComparison.OrdinalIgnoreCase))return "gemma4";
        if(id.Equals(Luna,StringComparison.OrdinalIgnoreCase))return "Luna";
        return null;
    }

    private static string StageFor(BookWorkRoute route, string operation) => route switch
    {
        BookWorkRoute.CompactPlan or BookWorkRoute.Significance => operation switch
        {
            "scene-map" when route == BookWorkRoute.Significance => "map",
            "scene-review" or "scene-actors" => "review",
            _ => "writing"
        },
        BookWorkRoute.FullGraph when operation.StartsWith("experiment-entities-", StringComparison.Ordinal) => "extraction",
        BookWorkRoute.FullGraph when operation.StartsWith("graph-", StringComparison.Ordinal) => "graph",
        BookWorkRoute.FullGraph when operation.StartsWith("structure-", StringComparison.Ordinal) => "structure",
        BookWorkRoute.FastGraph when operation == "fast-graph-cards" => "extraction",
        BookWorkRoute.FullFragments => operation == "thesis-fragment-draft" ? "draft" : "review",
        BookWorkRoute.FragmentDigest => "cards",
        _ => "writing"
    };

    internal string Model(BookWorkRoute route, string operation)
    {
        string? selected = ModelOverrides?.GetValueOrDefault(Profile)?.GetValueOrDefault(StageFor(route, operation));
        return string.IsNullOrWhiteSpace(selected) ? DefaultModel(operation) : selected;
    }

    private string DefaultModel(string operation)
    {
        if (Profile == WorkModelProfile.Economy) return Small;
        bool extraction = operation is "scene-map" or "fast-graph-cards" || operation.StartsWith("experiment-entities-", StringComparison.Ordinal);
        bool graph = operation.StartsWith("graph-", StringComparison.Ordinal) || operation.StartsWith("structure-", StringComparison.Ordinal);
        bool draft = operation == "thesis-fragment-draft";
        if (Profile == WorkModelProfile.Balanced) return extraction || draft ? Small : Large;
        // Luna handles the prose and meaning checks. Local reading and structuring
        // cover the book before prose, including the combined cold path for fiction.
        return extraction || graph ? Large : Luna;
    }

    internal static string Label(string model) => model switch
    {
        "@gemma4:4b" => "Gemma 4B", Small => "Gemma 12B", Large => "Gemma 26B", Luna => "Luna", _ => model
    };

    internal string Summary(BookWorkRoute route) =>
        string.Join(" · ", Stages(route).Select(stage => stage.Title + " " + Label(Model(route, stage.Operation)))) +
        $" · Платных запросов за запуск до {RequestLimit(route):N0}";
}

internal sealed class WorkModelRun(BookWorkRoute route, WorkModelSelection selection, HttpClient http, string key,
    Func<string,CancellationToken,Task<string>> resolve) : IDisposable
{
    private readonly BookWorkRoute selectedRoute = route;
    private readonly WorkModelSelection selectedProfile = selection;
    private readonly Func<string,CancellationToken,Task<string>> resolveModel = resolve;
    private readonly CloudModelClient cloud = new(http) { OpenAiKey = key };
    private readonly SemaphoreSlim cloudSlots = new(3, 3);
    private readonly int priorPaid = MelloMeter.Current?.PaidRequests ?? 0;
    private int paid;
    internal int Paid => Volatile.Read(ref paid);

    private void Reserve(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (true)
        {
            int current = Paid;
            int limit = selectedProfile.RequestLimit(selectedRoute);
            if (current + priorPaid >= limit)
                throw new InvalidOperationException($"Достигнут лимит Luna за запуск ({limit:N0}). Для продолжения запустите обработку снова.");
            if (Interlocked.CompareExchange(ref paid,current+1,current)==current) return;
        }
    }

    internal async Task<string> Cloud(string operation, string system, string input, int output, string folder,
        object? schema, CancellationToken token, IProgress<ProgressInfo>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Для Luna сохраните ключ OpenAI в настройках подключения.");
        await cloudSlots.WaitAsync(token);
        try
        {
            var reply = await cloud.Complete(CloudModelClient.OpenAiModel(StageModels.Luna),system,input,output,operation,folder,
            progress,token,operation is "scene-review" or "scene-actors" or "fast-graph-review" or "thesis-fragment-review" ||
                operation.StartsWith("theses-audit-",StringComparison.Ordinal),
            null,false,schema:schema,sendAttempts:1,reserveSend:()=>Reserve(token));
            ModelAttribution.Confirm(reply.ReportedModel ?? StageModels.Luna);
            return reply.Text;
        }
        finally { cloudSlots.Release(); }
    }

    internal IThesisModel OpenTheses(int output) => new Theses(this,output);

    private sealed class Theses(WorkModelRun run, int output) : IThesisModel
    {
        private readonly ConcurrentDictionary<string,Lazy<Task<NonfictionLocalModel>>> locals = new();
        public int Parallelism => 3;
        public async Task<int> WorkersFor(string operation, CancellationToken token)
        {
            string selected = run.selectedProfile.Model(run.selectedRoute, operation);
            if (selected == WorkModelSelection.Luna) return 3;
            if (LocalModelSettings.SavedModels().Length == 0) return LocalModelSettings.Default(selected).Streams;
            try { return LocalModelSettings.For(await run.resolveModel(selected, token)).Streams; }
            catch (HttpRequestException) { return LocalModelSettings.StreamsFor(selected); }
        }
        public async Task<string> Ask(string operation,string system,string input,int requestedOutput,string folder,
            CancellationToken token,IProgress<ProgressInfo>? progress=null,string? legacyUser=null)
        {
            string model = run.selectedProfile.Model(run.selectedRoute,operation);
            AppLog.Write("work.model.selected",new {Route=run.selectedRoute.ToString(),run.selectedProfile.Profile,operation,model});
            object? schema=GraphThesisSchema.ForOperation(operation);
            if(model==WorkModelSelection.Luna) return await run.Cloud(operation,system,input,requestedOutput,folder,schema,token,progress);
            var local=locals.GetOrAdd(model,id=>new Lazy<Task<NonfictionLocalModel>>(()=>run.OpenLocal(id,output,token)));
            using var route = RetellingAccounting.Route(operation,operation,"LM Studio/" + model,folder);
            return await (await local.Value).ExtractAsync(system,input,token,schema);
        }

        public async ValueTask DisposeAsync()
        {
            foreach(var local in locals.Values)
                if(local.IsValueCreated && local.Value.IsCompletedSuccessfully)await local.Value.Result.DisposeAsync();
        }
    }

    private async Task<NonfictionLocalModel> OpenLocal(string selector,int output,CancellationToken token) =>
        new(await resolveModel(selector,token), outputTokens:output);

    internal async Task<string?> AskScene(string operation,string system,string input,object schema,string folder,
        SceneRetelling.Ask askLocal,CancellationToken token)
    {
        string model = selectedProfile.Model(selectedRoute,operation);
        AppLog.Write("work.model.selected",new {Route=selectedRoute.ToString(),selectedProfile.Profile,operation,model});
        if(model!=WorkModelSelection.Luna) return await askLocal(system,input,schema,token);
        var wrapped = new { type="object", properties=new { rows=schema }, required=new[]{"rows"}, additionalProperties=false };
        string answer=await Cloud(operation,system+PromptSupplement.ResponseRows.Text,input,6000,folder,wrapped,token);
        using var document=JsonDocument.Parse(answer);
        return document.RootElement.GetProperty("rows").GetRawText();
    }

    public void Dispose() { cloud.Dispose(); cloudSlots.Dispose(); }
}
