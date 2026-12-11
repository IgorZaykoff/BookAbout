// Имитирует сброс соединения, тайм-аут и отмену в период ожидания. Контролирует неизменность тела
// повтора, единый лимит попыток и учёт неопределённых расходов.

using BookForm;
using BookForm.Providers;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

static class TransportRecoveryChecks
{
    static HttpRequestException Reset()=>new("Connection reset synthetic-secret",new IOException("Transport closed",new SocketException((int)SocketError.ConnectionReset)));
    static ModelInfo Model(string provider="openai")=>new(provider+"/gpt-6-luna","gpt-6-luna","gpt-6-luna",65536,Provider:provider);
    static HttpResponseMessage Answer(string provider="openai")=>new(HttpStatusCode.OK){Content=new StringContent(provider=="openai"?
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"{\\\"ok\\\":true}\"},\"finish_reason\":\"stop\"}]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":31,\"completion_tokens\":17}}\n\ndata: [DONE]\n\n":
        "{\"done\":true,\"message\":{\"content\":\"{\\\"ok\\\":true}\"},\"prompt_eval_count\":31,\"eval_count\":17}",Encoding.UTF8,provider=="openai"?"text/event-stream":"application/json")};
    static Task<ModelReply> Complete(CloudModelClient client,string folder,string provider="openai",CancellationToken token=default)=>
        client.Complete(Model(provider),"Return JSON","Synthetic source",8192,"fixture",folder,null,token,false,null,false);

    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        root=Path.Combine(root,"transport");
        await test("transport_reset_recovers_luna_and_reuses_cache",async()=>{
            const string provider="openai";
            var handler=new Handler((n,_)=>n<3?throw Reset():Task.FromResult(Answer(provider)));
            var delays=new List<TimeSpan>();using var http=new HttpClient(handler);
            using var client=new CloudModelClient(http,retryWait:(delay,token)=>{delays.Add(delay);token.ThrowIfCancellationRequested();return Task.CompletedTask;}){OpenAiKey="synthetic-secret"};
            string folder=Path.Combine(root,"reset-"+provider,"run");
            using(RetellingAccounting.Begin(folder)){
                assert((await Complete(client,folder,provider)).Text=="{\"ok\":true}","Recovery did not yield complete response");
                await Complete(client,folder,provider);
            }
            assert(handler.Bodies.Count==3&&handler.Bodies.Distinct().Count()==1,"Resend changed request or cache was ignored");
            assert(delays.Count==2&&delays[0].TotalSeconds>=2&&delays[1].TotalSeconds>=4,"Backoff missing");
            var diagnostics=Directory.GetFiles(folder,"*.transport-*.error.json",SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            assert(diagnostics.Length==2&&diagnostics.All(x=>!x.Contains("synthetic-secret")&&JsonDocument.Parse(x).RootElement.GetProperty("willRetry").GetBoolean()),"Diagnostics missing or key leaked");
            var charges=Directory.GetFiles(Path.Combine(folder,"accounting","charges"),"*.json").Select(ResultStore.Read<TokenCharge>).ToArray();
            assert(charges.Length==3&&charges.Count(c=>c.Usd==null)==2&&charges.Single(c=>c.Usd!=null).Output==17,"Ambiguous sends hidden by successful charge");
        });
        await test("transport_and_http_failures_share_one_retry_budget",async()=>{
            foreach(bool mixed in new[]{false,true}){
                var handler=new Handler((n,_)=>mixed&&n==2?Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("Unavailable")}):throw Reset());
                int waits=0;using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(_,_)=>{waits++;return Task.CompletedTask;}){OpenAiKey="synthetic-secret"};
                string folder=Path.Combine(root,"exhausted-"+mixed,"run");
                try{await Complete(client,folder);throw new Exception("Persistent network failure accepted");}
                catch(HttpRequestException e){assert(e.InnerException is HttpRequestException&&e.Message.Contains("3 попыток"),"Root failure or diagnostic lost");}
                assert(handler.Bodies.Count==3&&waits==2,"Nested retries exceeded total send budget");
                assert(!Directory.Exists(Path.Combine(Path.GetDirectoryName(folder)!,"cloud-response-cache")),"Failure was cached as success");
            }
        });
        await test("transport_cancellation_in_send_and_backoff_never_retries",async()=>{
            foreach(bool duringBackoff in new[]{false,true}){
                using var stop=new CancellationTokenSource();
                var handler=new Handler((_,token)=>{if(!duringBackoff){stop.Cancel();token.ThrowIfCancellationRequested();}throw Reset();});
                using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(_,token)=>{stop.Cancel();token.ThrowIfCancellationRequested();return Task.CompletedTask;}){OpenAiKey="synthetic-secret"};
                try{await Complete(client,Path.Combine(root,"cancel-"+duringBackoff,"run"),token:stop.Token);throw new Exception("Cancellation swallowed");}
                catch(OperationCanceledException){assert(stop.IsCancellationRequested,"Internal failure mistaken for cancellation");}
                assert(handler.Bodies.Count==1,"Cancelled request retried");
            }
        });
        await test("transport_startup_timeout_recovers_or_reports_timeout",async()=>{
            foreach(bool persistent in new[]{false,true}){
                var handler=new Handler(async(n,token)=>{if(persistent||n==1)await Task.Delay(Timeout.InfiniteTimeSpan,token);return Answer();});
                using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(_,token)=>{token.ThrowIfCancellationRequested();return Task.CompletedTask;}){OpenAiKey="synthetic-secret",StartupTimeout=TimeSpan.FromMilliseconds(30)};
                try{await Complete(client,Path.Combine(root,"timeout-"+persistent,"run"));assert(!persistent,"Persistent timeout accepted");}
                catch(TimeoutException){assert(persistent,"Recoverable timeout stopped processing");}
                assert(handler.Bodies.Count==(persistent?3:2),"Startup timeout not bounded");
            }
        });
        await test("transport_tls_configuration_and_unknown_failures_are_not_retried",async()=>{
            Exception[] failures=[new HttpRequestException(HttpRequestError.SecureConnectionError,"Invalid certificate",new AuthenticationException()),
                new HttpRequestException(HttpRequestError.ConnectionError,"Authentication wrapper",new AuthenticationException()),
                new HttpRequestException(HttpRequestError.ProxyTunnelError,"Proxy credentials"),new HttpRequestException(HttpRequestError.InvalidResponse,"Invalid headers"),
                new HttpRequestException("Unclassified"),new HttpRequestException("HTTP status",null,HttpStatusCode.Unauthorized)];
            for(int i=0;i<failures.Length;i++){
                var failure=failures[i];var handler=new Handler((_,_)=>throw failure);using var http=new HttpClient(handler);
                using var client=new CloudModelClient(http,retryWait:(_,_)=>throw new Exception("Non-transient failure retried")){OpenAiKey="synthetic-secret"};
                try{await Complete(client,Path.Combine(root,"permanent-"+i,"run"));throw new Exception("Failure accepted");}
                catch(HttpRequestException e){assert(ReferenceEquals(e,failure),"Non-transient failure replaced");}
                assert(handler.Bodies.Count==1,"Non-transient failure repeated");
            }
        });
        await test("transport_dotnet_classified_errors_recover",async()=>{
            foreach(var kind in new[]{HttpRequestError.ConnectionError,HttpRequestError.NameResolutionError,HttpRequestError.ResponseEnded}){
                var handler=new Handler((n,_)=>n==1?throw new HttpRequestException(kind,"Transient"):Task.FromResult(Answer()));
                using var http=new HttpClient(handler);using var client=new CloudModelClient(http,retryWait:(_,_)=>Task.CompletedTask){OpenAiKey="synthetic-secret"};
                await Complete(client,Path.Combine(root,"typed-"+kind,"run"));assert(handler.Bodies.Count==2,"Typed transport failure not recovered");
            }
        });
    }
    sealed class Handler(Func<int,CancellationToken,Task<HttpResponseMessage>> respond):HttpMessageHandler
    {
        public readonly List<string> Bodies=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){
            Bodies.Add(request.Content==null?"":await request.Content.ReadAsStringAsync(token));
            return await respond(Bodies.Count,token);
        }
    }
}
