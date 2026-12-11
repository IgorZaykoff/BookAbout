// Собирает расход токенов и стоимость обращений внутри операции. По неполным квитанциям сохраняет
// доступные данные, чтобы неизвестная цена была различима в отчёте.

using System.Diagnostics;
using System.Text.Json;
namespace BookForm;

public sealed record CreationCost(DateTimeOffset CompletedUtc,decimal KnownUsd,bool Complete,int PaidResponses,int UnknownResponses,string Scope,string TariffSource);
internal sealed record AccountingContext(string Folder,string Session,Action<TokenCharge>? OnCharge);
internal sealed record RequestContext(string Stage,string Operation,string Model,string Prefix);
internal sealed record AccountingSpan(string Id,string Session,string Stage,string Operation,string Model,string Kind,string Prefix,DateTimeOffset Started,DateTimeOffset? Finished,double Seconds,bool Success,bool Cached);
internal sealed record TokenCharge(string Id,string Session,string Stage,string Operation,string Model,DateTimeOffset Started,long Input,long CachedInput,long Output,decimal? Usd,decimal? InputRate,decimal? CachedRate,decimal? OutputRate,string Tier,string TariffDate,string Source)
{
    public string? RequestPrefix { get; init; }
}

internal static class RetellingAccounting {
    internal static RequestContext? CurrentRequest => request.Value;
    internal const string TariffSource="https://developers.openai.com/api/docs/pricing";
    static readonly AsyncLocal<AccountingContext?> current=new();
    static readonly AsyncLocal<RequestContext?> request=new();
    internal static IDisposable Begin(string modeFolder, Action<TokenCharge>? onCharge = null){
        var previous=current.Value;
        var context=new AccountingContext(Path.Combine(modeFolder,"accounting"),Guid.NewGuid().ToString("N"),onCharge);
        bool legacy=!Directory.Exists(context.Folder)&&Directory.Exists(modeFolder)&&Directory.EnumerateFiles(modeFolder,"*.json",SearchOption.AllDirectories).Any();
        current.Value=context;
        if(legacy)StartCharge("Ранее сохранённая работа: стоимость не записывалась");
        return new Session(previous,Span("session"));
    }
    sealed class Session(AccountingContext? previous,SpanTimer timer):IDisposable {
        public void Dispose(){timer.Success=true;timer.Dispose();current.Value=previous;}
    }
    internal static IDisposable Route(string stage,string operation,string model,string prefix){
        var previous=request.Value;request.Value=new(stage,operation,model,prefix);return new RouteLease(previous);
    }
    sealed class RouteLease(RequestContext? previous):IDisposable {public void Dispose()=>request.Value=previous;}
    internal static IDisposable? AttributeIfMissing(GenerationRequest value,IKinshipModel model){
        if(request.Value!=null)return null;
        string stage;
        try{stage=StageModels.Classify(value.System);}catch(InvalidDataException){stage=value.Stage;}
        return Route(stage,value.Stage,model is KinshipModel real?real.Identity:model.GetType().Name,value.Prefix);
    }
    internal static SpanTimer Span(string kind)=>new(current.Value,request.Value,kind);
    internal sealed class SpanTimer:IDisposable {
        readonly AccountingContext? context;readonly AccountingSpan row;readonly Stopwatch clock=Stopwatch.StartNew();
        public bool Success,Cached;bool disposed;
        internal SpanTimer(AccountingContext? context,RequestContext? request,string kind){
            this.context=context;row=new(Guid.NewGuid().ToString("N"),context?.Session??"",request?.Stage??"",request?.Operation??"",request?.Model??"",kind,request?.Prefix??"",DateTimeOffset.UtcNow,null,0,false,false);
            Save(row);
        }
        void Save(AccountingSpan value){if(context!=null)ResultStore.Write(Path.Combine(context.Folder,"spans",row.Id+".json"),value);}
        public void Dispose(){if(disposed)return;disposed=true;Save(row with{Finished=DateTimeOffset.UtcNow,Seconds=clock.Elapsed.TotalSeconds,Success=Success,Cached=Cached});}
    }
    internal static string? StartCharge(string model){
        var c=current.Value;if(c==null)return null;var r=request.Value;string id=Guid.NewGuid().ToString("N");
        string path=Path.Combine(c.Folder,"charges",id+".json");
        ResultStore.Write(path,new TokenCharge(id,c.Session,r?.Stage??"",r?.Operation??"",model,DateTimeOffset.UtcNow,0,0,0,null,null,null,null,"unknown","2026-11-12",TariffSource){RequestPrefix=r?.Prefix});return path;
    }
    internal static TokenCharge[] ChargesFor(string prefix)
    {
        var context = current.Value;
        if (context == null) return [];
        string directory = Path.Combine(context.Folder, "charges");
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json")
            .Select(ResultStore.Read<TokenCharge>)
            .Where(row => row.RequestPrefix == prefix && row.Session == context.Session).ToArray() : [];
    }

    internal static decimal? Price(string model,long input,long cached,long output,string tier,out decimal? inputRate,out decimal? cacheRate,out decimal? outputRate){
        inputRate=cacheRate=outputRate=null;
        if(input<0||cached<0||cached>input||output<0||input>272000)return null;
        decimal factor=tier switch{"default" or "standard" or ""=>1m,"flex" or "batch"=>.5m,"priority" or "fast"=>2m,_=>0m};
        if(factor==0)return null;
        (decimal i,decimal c,decimal o)? rates=model switch{
            "gpt-6-luna"=>(.10m,.01m,.50m),"gpt-6.1-terra"=>(1m,.05m,5m),_=>null};
        if(rates==null)return null;
        inputRate=rates.Value.i*factor;cacheRate=rates.Value.c*factor;outputRate=rates.Value.o*factor;
        return ((input-cached)*inputRate+cached*cacheRate+output*outputRate)/1000000m;
    }
    internal static void CompleteCharge(string? path,long input,long cached,long output,string tier){
        if(path==null)return;var row=ResultStore.Read<TokenCharge>(path);
        var usd=Price(row.Model,input,cached,output,tier,out var i,out var c,out var o);
        var completed=row with{Input=input,CachedInput=cached,Output=output,Usd=usd,InputRate=i,CachedRate=c,OutputRate=o,Tier=tier};
        ResultStore.Write(path,completed);
        current.Value?.OnCharge?.Invoke(completed);
    }
    internal static void RecordUnpricedUsage(string? path, JsonElement response, string provider)
    {
        if (path == null || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object ||
            !TryTokens(usage, "prompt_tokens", out long input) ||
            !TryTokens(usage, "completion_tokens", out long output)) return;
        var row = ResultStore.Read<TokenCharge>(path);
        long cached = 0;
        if (usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
            TryTokens(details, "cached_tokens", out long count) && count <= input) cached = count;
        ResultStore.Write(path, row with { Input = input, CachedInput = cached, Output = output, Source = provider, Tier = "unpriced" });

        static bool TryTokens(JsonElement fields, string key, out long value)
        {
            value = 0;
            return fields.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
                field.TryGetInt64(out value) && value >= 0;
        }
    }
    internal static void RejectCharge(string? path)
    {
        if (path == null) return;
        var charge = ResultStore.Read<TokenCharge>(path);
        if (charge.Usd == null && charge.Input == 0 && charge.Output == 0)
            ResultStore.Write(path, charge with { Usd = 0, Tier = "rejected" });
    }
    internal static CreationCost? ForResult(string resultPath,RetellingResult result,bool capture){
        var directory=new DirectoryInfo(Path.GetDirectoryName(resultPath)!);
        if(directory.Name=="history"&&directory.Parent?.Name==result.Mode)directory=directory.Parent;
        string folder=Path.Combine(directory.FullName,"accounting");
        string key=ResultStore.Hash(result.Version+"|"+result.IntegrityPolicy+"|"+result.Text);
        string snapshot=Path.Combine(folder,"completed",key+".json");
        if(File.Exists(snapshot))return ResultStore.Read<CreationCost>(snapshot);
        if(!capture||!ResultReadiness.Ready(result)||!string.Equals(current.Value?.Folder,folder,StringComparison.OrdinalIgnoreCase))return null;
        var charges=Directory.Exists(Path.Combine(folder,"charges"))?Directory.GetFiles(Path.Combine(folder,"charges"),"*.json").Select(ResultStore.Read<TokenCharge>).ToArray():[];
        var cost=new CreationCost(DateTimeOffset.UtcNow,charges.Sum(c=>c.Usd??0),charges.All(c=>c.Usd!=null),charges.Count(c=>c.Usd!=null && c.Tier!="rejected"),charges.Count(c=>c.Usd==null),
            result.Mode==Nonfiction.Mode?"Научпоп: новые API-запросы извлечения, связей, изложения и проверок в этом варианте. Повторное использование ответов и локальные модели: $0 API. Расчёт по токенам, без налогов.":result.Mode==QuickAbout.Mode?"Быстрое знакомство без графов; написание и коррекция объёма. Расчёт по токенам, без налогов.":"После анализа событий; новые API-запросы, включая исправления. Кэш и локальные модели: $0. Расчёт по токенам, без налогов.",TariffSource);
        ResultStore.Write(snapshot,cost);return cost;
    }
    internal static string CostLabel(CreationCost? cost)=>cost==null?"Нет данных":(cost.Complete?"≈ $":"≥ $")+cost.KnownUsd.ToString("F4",System.Globalization.CultureInfo.InvariantCulture);
}
