// Распределяет индексы между ограниченным числом исполнителей, записывая результат на исходную
// позицию. После ошибки новые задания не выдаются, а уже начатая запись контрольной точки может
// завершиться.

namespace BookForm;

// Bounded workers preserve input order. After failure no new jobs are started;
// already running jobs finish their own durable checkpoints before the caller returns.
public static class ParallelWork
{
    // Индекс выдаётся под общей блокировкой до запуска делегата. Присваивание результата в ячейку
    // исходного индекса восстанавливает порядок даже при разной скорости задач.
    public static async Task<R[]> Map<T,R>(IReadOnlyList<T> items,int concurrency,Func<T,Task<R>> action,CancellationToken token, Func<R,bool>? stopAfter = null)
    {
        var results=new R[items.Count];int next=0;bool failed=false;object gate=new();
        async Task Worker(){
            while(true){int index;lock(gate){if(failed||next==items.Count)return;token.ThrowIfCancellationRequested();index=next++;}
                try
                {
                    results[index]=await action(items[index]);
                    if (stopAfter?.Invoke(results[index]) == true) { lock(gate) failed=true; }
                }
                catch{lock(gate)failed=true;throw;}
            }
        }
        await Task.WhenAll(Enumerable.Range(0,Math.Min(Math.Max(1,concurrency),items.Count)).Select(_=>Worker()));
        return results;
    }
}
