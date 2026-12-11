using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace BookForm;

// One immutable profile per operation. Request identity includes the actual
// provider/model, while the shared raw cache survives changes to other stages.
public sealed class StageModelRouter:IKinshipModel,IDisposable,IAsyncDisposable
{
    private readonly HttpClient http;
    private readonly StageModelProfile profile;
    private readonly string secret,cacheRoot;
    private readonly Func<StageModelChoice,IKinshipModel>? factory;
    private readonly ConcurrentDictionary<string,Lazy<IKinshipModel>> models=new();
    private readonly ConcurrentDictionary<string,SemaphoreSlim> slots=new();
    private readonly ConcurrentDictionary<string,string> resolved=new();
    private readonly SemaphoreSlim catalogGate=new(1,1);
    private readonly record struct ModelRoute(string Stage, StageModelChoice Choice, IKinshipModel Model);
    public string Identity=>"stages/"+profile.Signature("retelling");
    public int Parallelism=>profile.Stages.Values.Max(Workers);
    internal int ParallelismFor(string stage)=>Workers(profile.For(stage));
    private int Workers(StageModelChoice choice) => factory == null && choice.Provider == "LM Studio" ? LocalModelSettings.StreamsFor(resolved.GetValueOrDefault(choice.Model) ?? choice.Model) : choice.Parallelism;
    internal bool UsesDifferentModel(string first,string second){
        var a=profile.For(first);
        var b=profile.For(second);
        return a.Provider!=b.Provider||a.Model!=b.Model;
    }
    public StageModelRouter(HttpClient http,StageModelProfile profile,string secret,string cacheRoot,Func<StageModelChoice,IKinshipModel>? factory=null){
        profile.Validate();this.http=http;this.profile=profile.Snapshot();this.secret=secret;this.cacheRoot=cacheRoot;this.factory=factory;
    }
    public Task<ContextBudget> GetBudgetAsync(CancellationToken token){token.ThrowIfCancellationRequested();return Task.FromResult(new ContextBudget(StoryProtocol.Capacity,StoryProtocol.OutputLimit,1024,false));}
    internal Task<ContextBudget> GetBudgetAsync(string system, CancellationToken token) =>
        WithBindingRecovery(system, async route =>
        {
            using var lease = await Enter(route.Stage, route.Choice, route.Model, token);
            return EventUnderstandingProtocol.Handles(system) && route.Model is KinshipModel real
                ? await real.GetReceivingBudgetAsync(token) : await route.Model.GetBudgetAsync(token);
        }, token);

    private async Task<string> BindLocalModel(StageModelChoice choice, string? unavailable, CancellationToken token)
    {
        string selector = choice.Model;
        if (resolved.TryGetValue(selector, out var id) && id != unavailable) return id;
        await catalogGate.WaitAsync(token);
        try
        {
            if (resolved.TryGetValue(selector, out id) && id != unavailable) return id;
            string binding = Path.Combine(cacheRoot, "bindings", ResultStore.Hash(choice.Provider + "|" + selector) + ".json");
            if (unavailable == null && File.Exists(binding)) id = ResultStore.Read<string>(binding);
            else
            {
                var catalog = (await new ModelCatalog(http).LmStudio(token)).Language;
                id = unavailable != null && catalog.Any(option => option.Id == unavailable)
                    ? unavailable : StageModels.Resolve(selector, catalog);
                ResultStore.Write(binding, id);
                if (unavailable != null && id != unavailable)
                    AppLog.Write("local.model.binding.updated", new { Selector = selector, Previous = unavailable, Current = id });
            }
            return resolved[selector] = id;
        }
        finally { catalogGate.Release(); }
    }

    private async Task<T> WithBindingRecovery<T>(string system, Func<ModelRoute, Task<T>> run, CancellationToken token)
    {
        var route = await Resolve(system, token);
        try { return await run(route); }
        catch (LocalModelNotFoundException error) when (route.Choice.Provider == "LM Studio" &&
            route.Choice.Model == error.ModelId && profile.For(route.Stage).Model.StartsWith('@'))
        {
            return await run(await Resolve(system, token, error.ModelId));
        }
    }

    private async Task<ModelRoute> Resolve(string system, CancellationToken token, string? unavailable = null){
        string stage=StageModels.Classify(system);var choice=profile.For(stage);
        if(choice.Model.StartsWith('@')) choice=choice with{Model=await BindLocalModel(choice,unavailable,token)};
        if (factory == null && choice.Provider == "LM Studio")
        {
            var settings = LocalModelSettings.For(choice.Model);
            choice = choice with { Parallelism = settings.Streams, ContextTokens = settings.ContextTokens };
        }
        var selected=choice;
        int streams=choice.Parallelism;
        string key=choice.Provider+"|"+choice.Model+"|"+streams+"|"+choice.ContextTokens+"|"+choice.OutputTokens;
        var model=models.GetOrAdd(key,_=>new Lazy<IKinshipModel>(()=>factory?.Invoke(selected)??new KinshipModel(http,selected.Provider,selected.Model,secret,streams,selected.ContextTokens,selected.OutputTokens))).Value;
        return new(stage,choice,model);
    }
    private async Task<IDisposable> Enter(string stage,StageModelChoice choice,IKinshipModel model,CancellationToken token){
        var semaphore=slots.GetOrAdd(stage+"|"+choice.Parallelism,_=>new(choice.Parallelism,choice.Parallelism));
        await semaphore.WaitAsync(token);
        return new Lease(semaphore);
    }
    public Task<int> CountAsync(string system,string input,CancellationToken token) =>
        WithBindingRecovery(system, async route =>
        {
            using var attribution=RetellingAccounting.Route(route.Stage,"Планирование: подсчёт токенов",route.Choice.Provider+"/"+route.Choice.Model,"");
            using var timing=RetellingAccounting.Span("planning-tokenization");
            using var lease=await Enter(route.Stage,route.Choice,route.Model,token);
            int count=await route.Model.CountAsync(system,input,token);timing.Success=true;return count;
        }, token);

    public Task<string> ExtractAsync(string system,string input,CancellationToken token) =>
        WithBindingRecovery(system, async route =>
        {
            using var lease=await Enter(route.Stage,route.Choice,route.Model,token);
            return await route.Model.ExtractAsync(system,input,token);
        }, token);

    internal async Task<string> Execute(GenerationRequest request,CancellationToken token,IProgress<ProcessingProgress>? measured,Func<string,Task<string>>? read){
        token.ThrowIfCancellationRequested();
        var (selectedRoute, raw) = await WithBindingRecovery(request.System, async route =>
        {
            using var attribution=RetellingAccounting.Route(route.Stage,request.Stage,route.Choice.Provider+"/"+route.Choice.Model,request.Prefix);
            using var timing=RetellingAccounting.Span("request");
            // Completed replies remain reusable when the device's window or concurrency changes.
            var assignment = profile.For(route.Stage);
            string budgetIdentity = assignment.ContextTokens==0 && assignment.OutputTokens==0 ? "" :
                $"\ncontext={assignment.ContextTokens};output={assignment.OutputTokens}";
            string id=ResultStore.Hash(route.Choice.Provider+"\n"+route.Choice.Model+budgetIdentity);
            string prefix=Path.Combine(cacheRoot,route.Stage,id,ResultStore.Hash(request.System.ReplaceLineEndings("\n")+"\n"+request.Input));
            string response;
            // A cache hit neither occupies GPU memory nor requires a live provider.
            if(File.Exists(prefix+".response.json")){timing.Cached=true;response=ResultStore.ReadText(prefix+".response.json");}
            else{
                using var waiting=RetellingAccounting.Span("model-slot-wait");
                using var lease=await Enter(route.Stage,route.Choice,route.Model,token);
                waiting.Success=true;waiting.Dispose();
                response=await RequestExecutor.Execute(request with{Prefix=prefix,InputTokens=null,InputLimit=null},route.Model,token,measured);
            }
            ResultStore.Write(request.Prefix+".routing.json",new{route.Stage,route.Choice.Provider,route.Choice.Model,route.Choice.Parallelism,route.Choice.ContextTokens,route.Choice.OutputTokens,Response=prefix+".response.json"});
            timing.Success=true;
            return (route, response);
        }, token);
        using var validationRoute=RetellingAccounting.Route(selectedRoute.Stage,request.Stage,selectedRoute.Choice.Provider+"/"+selectedRoute.Choice.Model,request.Prefix);
        ResultStore.Text(request.Prefix+".response.json",raw);
        // Release model slots before validation can request a different stage/model.
        string accepted=read==null?raw:await read(raw);
        if(read!=null)ResultStore.Write(request.Prefix+".validation.json",new{selectedRoute.Stage,Policy="routed-validation-v1",RawHash=ResultStore.Hash(raw),AcceptedHash=ResultStore.Hash(accepted)});
        return accepted;
    }
    private sealed class Lease(SemaphoreSlim slot):IDisposable{public void Dispose()=>slot.Release();}
    public void Dispose(){foreach(var model in models.Values.Where(v=>v.IsValueCreated))if(model.Value is IDisposable d)d.Dispose();foreach(var s in slots.Values)s.Dispose();catalogGate.Dispose();}
    public async ValueTask DisposeAsync(){
        try { foreach (var model in models.Values.Where(v=>v.IsValueCreated).Select(v=>v.Value).OfType<KinshipModel>()) await model.ReleaseOwnedAsync(); }
        finally{Dispose();}
    }
}
