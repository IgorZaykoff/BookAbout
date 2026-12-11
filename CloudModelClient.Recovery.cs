// Решает, можно ли повторить отправку после транспортной ошибки или ответа HTTP. Исчерпание баланса и
// отмена останавливают цепочку запросов.

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace BookForm.Providers;

public sealed partial class CloudModelClient
{
    readonly Func<TimeSpan,CancellationToken,Task> retryWait;
    internal TimeSpan StartupTimeout {get;set;}=GenerationTimeouts.Startup;
    internal const int MaxSendAttempts=3;

    // One budget for HTTP and transport failures, only until response headers arrive.
    // A transport failure can have reached the provider: retain its unknown charge.
    // Never replay a stream after successful headers or disable TLS verification.
    // Одна последовательность попыток охватывает транспортные ошибки и повторяемые статусы HTTP. Ожидание
    // между попытками прерывается тем же токеном отмены.
    async Task<HttpResponseMessage> SendWithRecovery(string provider,HttpMethod method,string url,object? payload,
        string path,string stage,IProgress<ProgressInfo>? progress,CancellationToken token,Action? transportRetry=null,int sendAttempts=MaxSendAttempts, Action<InferenceReceipt>? streamReceipt=null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sendAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sendAttempts, MaxSendAttempts);
        for(int attempt=1;;attempt++){
            token.ThrowIfCancellationRequested();
            using var request=new HttpRequestMessage(method,url);
            if(provider=="openai"){
                if(string.IsNullOrWhiteSpace(apiKey))throw new InvalidOperationException("Введите и сохраните ключ OpenAI в форме приложения.");
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",apiKey);
            }
            if(payload is not null)request.Content=JsonContent.Create(payload,options:Store.Json);
            long requestBytes=request.Content==null?0:(await request.Content.ReadAsByteArrayAsync(token)).LongLength;
            var clock=System.Diagnostics.Stopwatch.StartNew();
            string requestModel = payload is Dictionary<string,object?> trackedPayload
                ? trackedPayload.GetValueOrDefault("model")?.ToString() ?? "" : "";
            MelloMeter.Current?.Sent(path, provider == "openai", streamReceipt != null ? requestModel : null, stage);
            AppLog.Write("model.http.started",new{RequestId=Path.GetFileName(path),stage,provider,attempt,RequestBytes=requestBytes});
            var receipt = streamReceipt == null ? null : new InferenceReceipt(path,provider,requestModel,stage,attempt);
            HttpResponseMessage response;
            using var startup=CancellationTokenSource.CreateLinkedTokenSource(token);startup.CancelAfter(StartupTimeout);
            try{response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,startup.Token);}
            catch(Exception ex)when(ex is HttpRequestException or OperationCanceledException){
                bool timedOut=ex is OperationCanceledException&&startup.IsCancellationRequested&&!token.IsCancellationRequested;
                bool transient=timedOut||TransientTransport(ex);
                bool recover=attempt<sendAttempts&&!token.IsCancellationRequested&&transient;
                var pause=Backoff(attempt);
                string diagnostic=path+".transport-"+attempt+".error.json";
                Store.Write(diagnostic,new{Time=DateTimeOffset.UtcNow,Provider=provider,Method=method.Method,Url=url,Stage=stage,
                    Attempt=attempt,WillRetry=recover,DelaySeconds=recover?(double?)pause.TotalSeconds:null,
                    Cancelled=token.IsCancellationRequested,TimedOut=timedOut,Reason=ex.GetType().Name,
                    Error=AppLog.Redact(apiKey.Length>0?ex.Message.Replace(apiKey,"[REDACTED]",StringComparison.Ordinal):ex.Message)});
                AppLog.Write("model.http.failed",new{RequestId=Path.GetFileName(path),stage,attempt,ElapsedMs=clock.ElapsedMilliseconds,Reason=ex.GetType().Name,Retry=recover,Diagnostic=diagnostic});
                receipt?.Complete(token.IsCancellationRequested ? "cancelled" : timedOut ? "timeout" : ex.GetType().Name, retry:recover);
                token.ThrowIfCancellationRequested();
                if(!recover){
                    if(timedOut)throw new TimeoutException($"{provider}: истекло время ожидания ответа ({attempt} попыток). Готовые этапы сохранены.",ex);
                    if(transient&&ex is HttpRequestException network)throw new HttpRequestException(network.HttpRequestError,
                        $"{provider}: соединение прервано до получения ответа ({attempt} попыток). Готовые этапы сохранены; запуск продолжит работу из кэша.",network,network.StatusCode);
                    throw;
                }
                progress?.Report(new(stage,$"{provider}: временный сетевой сбой; повтор {attempt}/{sendAttempts-1} через {Math.Ceiling(pause.TotalSeconds)} с."));
                AppLog.Write("cloud.transport.retry",new{provider,stage,Retry=attempt,DelaySeconds=pause.TotalSeconds});
                await retryWait(pause,token);
                token.ThrowIfCancellationRequested();
                transportRetry?.Invoke();
                continue;
            }
            AppLog.Write("model.http.headers",new{RequestId=Path.GetFileName(path),stage,attempt,Status=(int)response.StatusCode,ElapsedMs=clock.ElapsedMilliseconds});
            if(payload is Dictionary<string,object?> body&&body.TryGetValue("model",out var model))Queue(provider,model?.ToString()??"").Observe(response.Headers,(int)response.StatusCode);
            response.Content=new MeasuredHttpContent(response.Content,new{RequestId=Path.GetFileName(path),stage,provider,attempt});
            if (response.IsSuccessStatusCode)
            {
                if (receipt != null) streamReceipt?.Invoke(receipt);
                return response;
            }
            string text;int status=(int)response.StatusCode;TimeSpan delay;bool retry;
            using(response){
                text=await response.Content.ReadAsStringAsync(token);
                string Safe(string value)=>AppLog.Redact(apiKey.Length>0?value.Replace(apiKey,"[REDACTED]",StringComparison.Ordinal):value);
                var headers=new Dictionary<string,string>();
                foreach(string name in new[]{"x-request-id","cf-ray","retry-after","x-should-retry","date"})
                    if(response.Headers.TryGetValues(name,out var values))headers[name]=Safe(string.Join(", ",values));
                RetryConditionHeaderValue.TryParse(headers.GetValueOrDefault("retry-after"),out var hint);
                var minimum=hint?.Delta??(hint?.Date-DateTimeOffset.UtcNow)??TimeSpan.Zero;
                delay=Backoff(attempt,minimum);
                retry=attempt<sendAttempts&&Transient(status,text)&&minimum<=TimeSpan.FromMinutes(1)&&
                    !string.Equals(headers.GetValueOrDefault("x-should-retry"),"false",StringComparison.OrdinalIgnoreCase);
                string diagnostic=path+".http-"+attempt+".error.json";
                Store.Write(diagnostic,new{Time=DateTimeOffset.UtcNow,Provider=provider,Method=method.Method,Url=url,Stage=stage,
                    Status=status,Attempt=attempt,WillRetry=retry,DelaySeconds=retry?(double?)delay.TotalSeconds:null,Headers=headers,Body=Safe(text)});
                AppLog.Write("cloud.http.failure",new{provider,stage,status,attempt,retry,Diagnostic=diagnostic});
            }
            receipt?.Complete("http_" + status, retry:retry);
            if (provider == "openai" && IsBalanceRejection(status, text))
                throw new OpenAiBalanceExhaustedException(attempt == 1);
            if(!retry){ThrowError(provider,status,text,url);throw new InvalidOperationException("HTTP failure was not rejected.");}
            progress?.Report(new(stage,$"{provider}: временный сбой HTTP {status}; повтор {attempt}/{sendAttempts-1} через {Math.Ceiling(delay.TotalSeconds)} с."));
            AppLog.Write("cloud.http.retry",new{provider,stage,status,Retry=attempt,DelaySeconds=delay.TotalSeconds});
            await retryWait(delay,token);
        }
    }

    static TimeSpan Backoff(int attempt,TimeSpan minimum=default)=>
        TimeSpan.FromSeconds(Math.Max(Math.Max(0,minimum.TotalSeconds),Math.Pow(2,attempt))+Random.Shared.NextDouble());

    internal static bool IsBalanceRejection(int status, string body)
    {
        if (status != 429) return false;
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() == "credit_balance_exhausted";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
    }

    internal static bool TransientTransport(Exception error)
    {
        if(error is not HttpRequestException {StatusCode:null} request)return false;
        // Security/configuration and malformed protocol failures are not transient.
        for(Exception? cause=error;cause!=null;cause=cause.InnerException)
            if(cause is AuthenticationException)return false;
        if(request.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)return true;
        if(request.HttpRequestError!=HttpRequestError.Unknown)return false;
        // Older/custom handlers often wrap SocketException without HttpRequestError.
        for(Exception? cause=error.InnerException;cause!=null;cause=cause.InnerException)
            if(cause is SocketException socket)return socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or
                SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.NetworkDown or SocketError.NetworkReset or
                SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.HostUnreachable or SocketError.TryAgain;
        return false;
    }

    internal static bool Transient(int status,string text)
    {
        if(status==408||status>=500&&status<=599&&status is not (501 or 505))return true;
        if(status!=429)return false;
        // Unknown 429 responses are not assumed to be recoverable billing errors.
        try{
            using var doc=JsonDocument.Parse(text);var error=doc.RootElement.GetProperty("error");
            string Field(string name)=>error.TryGetProperty(name,out var field)&&field.ValueKind==JsonValueKind.String?field.GetString()!:"";
            string code=Field("code"),type=Field("type"),detail=code+" "+type+" "+Field("message");
            if(new[]{"quota","billing","spend_limit","usage_limit","credit","balance"}.Any(word=>detail.Contains(word,StringComparison.OrdinalIgnoreCase)))return false;
            return code is "rate_limit_exceeded" or "slow_down"||code.Length==0&&type=="rate_limit_error";
        }catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException){return false;}
    }
}

