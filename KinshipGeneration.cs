// Читает поток локального ответа и отслеживает повторяющиеся записи. Это место обработки частичных
// данных до публикации итогового графа.

using System.Net.Http;
using System.Text;
using System.Text.Json;
using BookForm.Providers;

namespace BookForm;

public sealed class GenerationInterruptedException(string reason, string trace, string message) : IOException(message)
{
    public string Reason { get; } = reason;
    public string Trace { get; } = trace;
    internal bool IsLocalLimit { get; init; }
    internal ExperimentDependencyGraph.Draft? PartialGraph { get; init; }
}

public sealed partial class KinshipModel
{
    internal TimeSpan StreamIdleTimeout { get; set; } = GenerationTimeouts.Idle;
    internal TimeSpan StreamTimeout { get; set; } = GenerationTimeouts.Total;

    // Retain only unfinished JSON, and count each completed record exactly once.
    internal sealed class RepeatedRecordDetector(bool graphNodes = false)
    {
        byte[] buffer=new byte[4096];
        int length;
        JsonReaderState state;
        readonly Encoder encoder=Encoding.UTF8.GetEncoder();
        readonly Dictionary<(string Container, string Member, string Record),int> counts=new();
        readonly Dictionary<ExperimentDependencyGraph.NodeContent,int> graphCounts=new();
        readonly List<ExperimentDependencyGraph.DraftNode> nodes = [];
        readonly List<ExperimentDependencyGraph.DraftEdge> edges = [];
        bool invalid,repeated; string container="",member="";
        internal ExperimentDependencyGraph.Draft? PartialGraph =>
            graphNodes && nodes.Count > 0 ? new(nodes.ToArray(), edges.ToArray()) : null;

        private int CountRecord(JsonElement record)
        {
            if (graphNodes && member.Length == 0)
            {
                try
                {
                    if (container == "nodes" && record.Deserialize<ExperimentDependencyGraph.DraftNode>(Store.Json) is { } node)
                    {
                        nodes.Add(node);
                        var key = ExperimentDependencyGraph.ContentOf(node);
                        return graphCounts[key] = graphCounts.GetValueOrDefault(key) + 1;
                    }
                    if (container == "edges" && record.Deserialize<ExperimentDependencyGraph.DraftEdge>(Store.Json) is { } edge)
                        edges.Add(edge);
                }
                catch (JsonException) { }
            }
            var item = (container, member, JsonSerializer.Serialize(record));
            return counts[item] = counts.GetValueOrDefault(item) + 1;
        }
        public bool Append(string text)
        {
            if(invalid||repeated)return repeated;
            int required=length+Encoding.UTF8.GetMaxByteCount(text.Length);
            if(required>buffer.Length)Array.Resize(ref buffer,Math.Max(required,buffer.Length*2));
            length+=encoder.GetBytes(text.AsSpan(),buffer.AsSpan(length),flush:false);
            var reader=new Utf8JsonReader(buffer.AsSpan(0,length),isFinalBlock:false,state);
            int consumed=0;
            try{
                while(true){
                    var previous=reader.CurrentState;int before=(int)reader.BytesConsumed;
                    if(!reader.Read()){state=reader.CurrentState;consumed=(int)reader.BytesConsumed;break;}
                    if(reader.TokenType==JsonTokenType.PropertyName&&reader.CurrentDepth==1){
                        container=reader.GetString()!;member="";
                    }
                    if(reader.TokenType==JsonTokenType.PropertyName&&reader.CurrentDepth==2)member=reader.GetString()!;
                    if(reader.TokenType==JsonTokenType.StartObject&&reader.CurrentDepth==2){
                        int start=(int)reader.TokenStartIndex;
                        if(!reader.TrySkip()){state=previous;consumed=before;break;}
                        using var doc=JsonDocument.Parse(buffer.AsMemory(start,(int)reader.BytesConsumed-start));
                        if(CountRecord(doc.RootElement)>=4){repeated=true;return true;}
                    }
                }
            }catch(JsonException){invalid=true;return false;}
            buffer.AsSpan(consumed,length-consumed).CopyTo(buffer);length-=consumed;
            return false;
        }
    }

    // Inspect complete records in top-level collections.
    // Проверяет содержимое накопившихся записей. Изменяющиеся служебные ID не должны маскировать повтор
    // одной и той же карточки.
    public static bool HasRepeatedRecords(string text)=>new RepeatedRecordDetector().Append(text);

    internal sealed class LiveResponse
    {
        internal readonly long Started = System.Diagnostics.Stopwatch.GetTimestamp();
        internal int Characters;
    }
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LiveResponse> LiveResponses = new();

    // Обрабатывает очередные элементы потока по мере поступления. Отмена пользователем, отсутствие новых
    // данных и достижение общего предела времени различаются при выходе.
    internal async Task<string> ReadLocalStream(HttpResponseMessage response, string trace, CancellationToken token,
        IProgress<ProgressInfo>? progress = null, InferenceReceipt? receipt = null, bool graphNodes = false)
    {
        var content = new StringBuilder(); string? finish = null; JsonElement? usage = null;
        bool accepted = false;
        string? reportedModel = null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(StreamTimeout);
        using var idle=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var detector=new RepeatedRecordDetector(graphNodes);
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var reader = new StreamReader(stream);
        await using var journal = new StreamWriter(trace + ".events.jsonl", false, new UTF8Encoding(false));
        var lastFlush=System.Diagnostics.Stopwatch.StartNew();
        long lastReport = 0;
        var live = LiveResponses[trace] = new LiveResponse();
        try
        {
            while (true)
            {
                idle.CancelAfter(StreamIdleTimeout);
                var line=await reader.ReadLineAsync(idle.Token);
                if(line is null)break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line[5..].Trim();
                if (data == "[DONE]") break;
                await journal.WriteLineAsync(data);
                if(lastFlush.Elapsed>=TimeSpan.FromSeconds(2)){await journal.FlushAsync();lastFlush.Restart();}
                using var chunk = JsonDocument.Parse(data);
                var root = chunk.RootElement;
                if (reportedModel == null && root.TryGetProperty("model",out var served) && served.ValueKind == JsonValueKind.String)
                    reportedModel = served.GetString();
                if(root.TryGetProperty("error",out var error)&&error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)){
                    string message=error.ValueKind==JsonValueKind.Object&&error.TryGetProperty("message",out var detail)?detail.GetString()??error.ToString():error.ToString();
                    finish=message.Contains("context",StringComparison.OrdinalIgnoreCase)&&message.Contains("exceed",StringComparison.OrdinalIgnoreCase)?"context_exceeded":"provider_error";
                    throw new GenerationInterruptedException(finish,trace,"LM Studio: "+AppLog.Redact(message)+" Ответ сохранён: "+trace+".content.txt")
                    { IsLocalLimit = finish == "context_exceeded" };
                }
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object) usage = u.Clone();
                if (!root.TryGetProperty("choices", out var choices)) continue;
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String) finish = f.GetString();
                    if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;
                    if ((delta.TryGetProperty("reasoning_content", out var thought) || delta.TryGetProperty("reasoning", out thought)) &&
                        thought.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(thought.GetString()))
                        throw new InvalidDataException($"LM Studio вернул reasoning для {model} при выключенном режиме.");
                    if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String){
                        string part=c.GetString()!;content.Append(part);
                        Volatile.Write(ref live.Characters, content.Length);
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 300)
                        {
                            lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
                            MelloMeter.Current?.Stream(trace, content.Length);
                            progress?.Report(new("local", "") { OutputCharacters = content.Length });
                        }
                        if(detector.Append(part)){
                            finish="repetition";
                            throw new GenerationInterruptedException(finish,trace,$"Модель {model} повторяет одинаковые записи. Ответ сохранён для восстановления.")
                            { PartialGraph = detector.PartialGraph };
                        }
                    }
                }
            }
            if (finish != "stop") throw new GenerationInterruptedException(finish ?? "connection_closed", trace, $"Причина завершения: {finish ?? "connection_closed"}. Ответ сохранён: {trace}.content.txt")
            { IsLocalLimit = finish is "length" or "context_exceeded" };
            progress?.Report(new("local", "") { OutputCharacters = content.Length });
            accepted = true;
            ModelAttribution.Confirm(reportedModel ?? model);
            return content.ToString();
        }
        catch(OperationCanceledException)when(!token.IsCancellationRequested&&(deadline.IsCancellationRequested||idle.IsCancellationRequested))
        {
            finish="timeout";
            throw new GenerationInterruptedException(finish,trace,"Истекло время ожидания потока LM Studio. Частичный ответ сохранён; автоматического повтора нет.");
        }
        finally
        {
            await journal.FlushAsync();
            receipt?.Complete(accepted ? "stop" : finish ?? (token.IsCancellationRequested ? "cancelled" : "connection_closed"),usage,usd:0m);
            LiveResponses.TryRemove(trace, out _);
            ResultStore.Text(trace + ".content.txt", content.ToString());
            ResultStore.Write(trace + ".completion.json", new { FinishReason = finish ?? (token.IsCancellationRequested ? "cancelled" : "connection_closed"), Usage = usage, Characters = content.Length });
            if (accepted) { await journal.DisposeAsync(); InferenceReceipt.DiscardSuccessfulStream(trace + ".events.jsonl"); }
            AppLog.Write("kinship.response", new { model, FinishReason = finish, usage, Characters = content.Length, Trace = trace });
        }
    }
}
