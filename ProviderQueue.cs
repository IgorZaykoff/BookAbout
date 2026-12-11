// Ограничивает одновременную работу провайдера и учитывает полученные ограничения его сервиса. Очередь
// освобождает занятое место по окончании запроса.

using System.Net.Http.Headers;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BookForm;

// Provider limits are discovered from response headers, never guessed from a
// subscription tier. Reservations stop ready jobs before another paid request.
internal sealed class ProviderQueue
{
    private readonly int maximum;
    internal ProviderQueue(int maximum){this.maximum=maximum;limit=maximum;}
    private readonly object gate=new();
    private int active,limit,successes;
    private long? requests,tokens;
    private DateTimeOffset requestReset,tokenReset,cooldown;
    internal async Task<IDisposable> Enter(int estimate,CancellationToken token)
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while(true){
            token.ThrowIfCancellationRequested();
            lock(gate){
                var now=DateTimeOffset.UtcNow;
                if(now>=requestReset)requests=null;if(now>=tokenReset)tokens=null;
                if(active<limit&&now>=cooldown&&(requests==null||requests>0)&&(tokens==null||tokens>=estimate)){
                    active++;if(requests!=null)requests--;if(tokens!=null)tokens-=estimate;
                    AppLog.Write("generation.queue",new{WaitMs=timer.ElapsedMilliseconds,Active=active,Limit=limit,ReservedTokens=estimate});
                    return new Lease(this);
                }
            }
            await Task.Delay(100,token);
        }
    }
    // Обновляет представление о доступной пропускной способности по ответу провайдера. Следующие ожидающие
    // операции используют актуальные ограничения.
    internal void Observe(HttpResponseHeaders headers,int status)
    {
        lock(gate){
            var now=DateTimeOffset.UtcNow;
            string? Header(string name)=>headers.TryGetValues(name,out var values)?values.FirstOrDefault():null;
            if(long.TryParse(Header("x-ratelimit-remaining-requests"),out var r)){requests=Math.Max(0,r-active+1);requestReset=now+Duration(Header("x-ratelimit-reset-requests"));}
            if(long.TryParse(Header("x-ratelimit-remaining-tokens"),out var t)){tokens=Math.Max(0,t);tokenReset=now+Duration(Header("x-ratelimit-reset-tokens"));}
            if(status==429||status>=500){limit=Math.Max(1,limit/2);successes=0;
                cooldown=now+(headers.RetryAfter?.Delta??(headers.RetryAfter?.Date-now)??TimeSpan.FromSeconds(2));}
            else if(status is >=200 and <300&&++successes>=8){limit=Math.Min(maximum,limit+1);successes=0;}
        }
    }
    internal static TimeSpan Duration(string? value)
    {
        if(value==null)return TimeSpan.FromSeconds(1);
        double milliseconds=0;
        foreach(Match m in Regex.Matches(value,@"([\d.]+)(ms|s|m|h)"))if(double.TryParse(m.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n))
            milliseconds+=n*(m.Groups[2].Value switch{"h"=>3600000,"m"=>60000,"s"=>1000,_=>1});
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds,100,3600000));
    }
    private sealed class Lease(ProviderQueue queue):IDisposable {private int disposed;public void Dispose(){if(Interlocked.Exchange(ref disposed,1)==0)lock(queue.gate)queue.active--;}}
}
