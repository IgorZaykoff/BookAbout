// Записывает историю выполненных операций для оценки оставшегося времени. Оценка использует измерения
// прошлой работы и текущий объём.

using System.Text.Json;

namespace BookForm;

public sealed record ProcessingTiming(string Run,string BookId,string Title,int Characters,string Profile,string Mode,
    string Stage,DateTimeOffset Started,DateTimeOffset Finished,double Seconds,bool Success,bool Resumed);
public sealed record TimeForecast(double Seconds,int Samples,double Low,double High);

// Wall-clock history, not token throughput: includes model loading, queues and local work.
public static class ProcessingHistory
{
    public static double? Remaining(TimeForecast? forecast,double elapsed,double? currentStep){
        if(forecast==null)return null;
        double remaining=Math.Max(0,forecast.Seconds-elapsed);
        if(currentStep is double live&&double.IsFinite(live)&&live>0)remaining=Math.Max(remaining,live);
        return remaining>0?remaining:null;
    }
    static readonly object Gate=new();
    public static string PathName=>Path.Combine(ResultStore.DefaultRoot,"processing-history.jsonl");
    public static void Append(ProcessingTiming row)
    {
        try{lock(Gate){Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);File.AppendAllText(PathName,JsonSerializer.Serialize(row)+Environment.NewLine);}}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){AppLog.Write("timing.save.failed",error:e);}
    }
    public static ProcessingTiming[] Load()
    {
        var rows=new List<ProcessingTiming>();
        try{lock(Gate){if(File.Exists(PathName))foreach(string line in File.ReadLines(PathName))try{if(JsonSerializer.Deserialize<ProcessingTiming>(line) is {} row)rows.Add(row);}catch(JsonException){}}}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){AppLog.Write("timing.load.failed",error:e);}
        return rows.ToArray();
    }
    public static TimeForecast? Estimate(IEnumerable<ProcessingTiming> history,string profile,string mode,string stage,int characters)
    {
        if(characters<=0)return null;
        // Same model configuration and route only. Cache replays and failed/partial runs
        // are recorded for diagnosis but cannot train the cost of a full new book.
        var samples=history.Where(r=>r.Success&&!r.Resumed&&r.Characters>0&&r.Seconds>=1&&r.Profile==profile&&r.Stage==stage&&(stage!="retelling"||r.Mode==mode))
            .GroupBy(r=>r.BookId).Select(g=>g.OrderByDescending(r=>r.Finished).First())
            .OrderBy(r=>Math.Abs(Math.Log((double)r.Characters/characters))).Take(12).ToArray();
        if(samples.Length==0)return null;
        var predictions=samples.Select(r=>r.Seconds*Math.Pow((double)characters/r.Characters,.85)).Order().ToArray();
        double median=predictions.Length%2==1?predictions[predictions.Length/2]:(predictions[predictions.Length/2-1]+predictions[predictions.Length/2])/2;
        return new(median,samples.Length,Math.Min(predictions[0],median*.65),Math.Max(predictions[^1],median*1.5));
    }
}
