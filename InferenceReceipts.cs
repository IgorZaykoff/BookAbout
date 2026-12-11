// Записывает длительность, модель, результат и доступные показатели использования запроса. Компактная
// квитанция остаётся доступной после удаления тяжёлого потока успешного ответа.

using System.Diagnostics;
using System.Text.Json;

namespace BookForm;

internal sealed class InferenceReceipt(string prefix, string provider, string model, string stage, int attempt = 1)
{
    private readonly (string Run, string Book, string Stage)? context = MelloMeter.Current?.ReceiptContext();
    private readonly RequestContext? route = RetellingAccounting.CurrentRequest;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset timestamp = DateTimeOffset.UtcNow;
    private static readonly object Gate = new();
    internal static bool KeepSuccessfulStreams =>
        string.Equals(Environment.GetEnvironmentVariable("BOOKABOUT_TRACE_STREAMS"),"1",StringComparison.Ordinal);

    internal void Complete(string status, JsonElement? usage = null, bool retry = false, decimal? usd = null)
    {
        long? Count(string name) => usage is { ValueKind: JsonValueKind.Object } data &&
            data.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long count) ? count : null;
        try
        {
            string folder = Path.GetDirectoryName(prefix)!;
            Directory.CreateDirectory(folder);
            var row = JsonSerializer.Serialize(new { id=Path.GetFileName(prefix), run=context?.Run, book=context?.Book, provider, model,
                stage=route?.Stage ?? context?.Stage ?? stage, operation=route?.Operation ?? stage, attempt, timestamp,
                seconds=Stopwatch.GetElapsedTime(started).TotalSeconds, status, retry,
                inputTokens=Count("prompt_tokens"), outputTokens=Count("completion_tokens"), usd });
            lock (Gate) File.AppendAllText(Path.Combine(folder,"inference-receipts.jsonl"),row + "\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { AppLog.Write("inference.receipt.failed",error:error); }
    }

    internal static void DiscardSuccessfulStream(string path)
    {
        if (KeepSuccessfulStreams) return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { AppLog.Write("inference.stream.cleanup.failed",error:error); }
    }
}
