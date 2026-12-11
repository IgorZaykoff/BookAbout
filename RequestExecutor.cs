// Согласует исполнение, бюджет и повторное использование модельных запросов. Блокировка по запросу
// защищает параллельные обращения к одному результату.

namespace BookForm;

internal sealed record GenerationRequest(string Stage,string System,string Input,string Prefix,int? InputTokens=null,int? InputLimit=null);

// Serialize only identical durable requests, not all work on the same provider.
// Waiters share completion (including failure). Their cancellation does not cancel the producer.
internal static class RequestExecutor
{
    private sealed class Flight { internal readonly TaskCompletionSource<string> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);internal int Users; }
    private static readonly Dictionary<string,Flight> Requests=new(StringComparer.OrdinalIgnoreCase);
    private sealed class Entry { internal readonly SemaphoreSlim Gate=new(1,1);internal int Users; }
    private static readonly Dictionary<string,Entry> Flights=new(StringComparer.OrdinalIgnoreCase);
    internal static async Task<IDisposable> Lock(string key,CancellationToken token)
    {
        Entry entry;lock(Flights){if(!Flights.TryGetValue(key,out entry!))Flights[key]=entry=new();entry.Users++;}
        try{await entry.Gate.WaitAsync(token);return new Lease(key,entry);}
        catch{Release(key,entry,false);throw;}
    }
    private static void Release(string key,Entry entry,bool acquired){lock(Flights){if(acquired)entry.Gate.Release();if(--entry.Users==0){Flights.Remove(key);entry.Gate.Dispose();}}}
    private sealed class Lease(string key,Entry entry):IDisposable {private int disposed;public void Dispose(){if(Interlocked.Exchange(ref disposed,1)==0)Release(key,entry,true);}}
    internal static Task<ContextBudget> ReceivingBudget(IKinshipModel model,string system,CancellationToken token) =>
        model is StageModelRouter router ? router.GetBudgetAsync(system,token) :
        EventUnderstandingProtocol.Handles(system) && model is KinshipModel receiving
            ? receiving.GetReceivingBudgetAsync(token) : model.GetBudgetAsync(token);

    internal static int InputLimit(string system,ContextBudget budget) =>
        EventUnderstandingProtocol.Handles(system) ? budget.AvailableInput : budget.InputLimit;
    internal static async Task<string> Execute(GenerationRequest request,IKinshipModel model,CancellationToken token,
        IProgress<ProcessingProgress>? measured=null,Func<string,Task<string>>? read=null)
    {
        if(model is StageModelRouter router)return await router.Execute(request,token,measured,read);
        string key=Path.GetFullPath(request.Prefix);Flight flight;bool owner;
        lock(Requests){owner=!Requests.TryGetValue(key,out flight!);if(owner)Requests[key]=flight=new();flight.Users++;}
        if(owner)_=Produce();
        // Отмена прекращает ожидание этого подписчика. Другие подписчики того же выполняющегося запроса
        // по-прежнему могут получить его ответ.
        try{return await flight.Result.Task.WaitAsync(token);}
        finally{lock(Requests){if(--flight.Users==0&&flight.Result.Task.IsCompleted&&Requests.GetValueOrDefault(key)==flight)Requests.Remove(key);}}
        async Task Produce(){
            try{flight.Result.TrySetResult(await ExecuteCore(request,model,token,measured,read));}
            catch(OperationCanceledException e){flight.Result.TrySetCanceled(e.CancellationToken);}
            catch(Exception e){flight.Result.TrySetException(e);}
            finally{lock(Requests){if(flight.Users==0&&Requests.GetValueOrDefault(key)==flight)Requests.Remove(key);}}
        }
    }
    private static async Task<string> ExecuteCore(GenerationRequest request,IKinshipModel model,CancellationToken token,
        IProgress<ProcessingProgress>? measured,Func<string,Task<string>>? read)
    {
        using var attribution=RetellingAccounting.AttributeIfMissing(request,model);
        string response=request.Prefix+".response.json";
        object identity=new{request.System,request.Input,Model=model is KinshipModel real?real.Identity:model.GetType().FullName};
        string raw;
        // В кэше хранится исходный ответ. Его можно повторно проверить нынешними правилами без повторной
        // генерации.
        if(File.Exists(response))raw=ResultStore.ReadText(response);
        else{
            string cacheInput=request.Input;
            request=RetellingProtocol.PrepareEvidenceRequest(request);
            ResultStore.Write(request.Prefix+".request.json",new{request.System,request.Input,InputTokens=(int?)null});
            using var preparationTiming=RetellingAccounting.Span("budget-and-tokenization");
            var budget=await ReceivingBudget(model,request.System,token);
            int count=request.InputTokens??await model.CountAsync(request.System,request.Input,token);
            int limit=request.InputLimit??InputLimit(request.System,budget);
            ResultStore.Write(request.Prefix+".request.json",new{request.Stage,request.System,request.Input,CacheInput=cacheInput==request.Input?null:cacheInput,InputTokens=count,InputLimit=limit,OutputReserve=budget.AnswerReserve,ContextTokens=budget.Capacity});
            preparationTiming.Success=true;preparationTiming.Dispose();
            if(count>limit)throw new StoryBudgetException(count,limit);
            if(model is KinshipModel local)local.TracePrefix=request.Prefix;
            var progress=WorkflowState.Request(request.Stage);
            if(request.System==JsonResponseRecovery.Instructions)
                progress=progress with{Stage="Исправление формата ответа"};
            measured?.Report(progress);
            var timer=System.Diagnostics.Stopwatch.StartNew();
            using var generationTiming=RetellingAccounting.Span("generation");
            try{raw=await model.ExtractAsync(request.System,request.Input,token);ResultStore.Text(response,raw);Artifacts.Record(response,identity);generationTiming.Success=true;}
            catch{measured?.Report(progress with{Activity=ProcessingActivity.Failed});throw;}
            generationTiming.Dispose();
            measured?.Report(progress with{Activity=ProcessingActivity.Finished});
            AppLog.Write("generation.completed",new{request.Stage,InputTokens=count,ElapsedMs=timer.ElapsedMilliseconds});
        }
        // Validation has its own identity; changing a rule reuses the raw generation.
        string accepted=read==null?raw:await read(raw);
        if(read!=null)ResultStore.Write(request.Prefix+".validation.json",new{Policy="local-validation-v1",RawHash=ResultStore.Hash(raw),AcceptedHash=ResultStore.Hash(accepted),
            SchemaHash=request.System.StartsWith("BOOK_",StringComparison.Ordinal)||request.System.StartsWith("STORY_",StringComparison.Ordinal)?SignificanceSession.Hash(StoryProtocol.Schema(request.System,request.Input)):null});
        return accepted;
    }
}
