// Определяет данные облачного обмена, ошибки получения ответа и формат артефактов запроса. Код
// восстановления использует эти типы для различения причин остановки.

using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BookForm.Providers;

// Compatibility types for the provider client ported from BookAbout_old_ver (28bc920).
public sealed record ModelInfo(string Key,string Name,string? InstanceId,int? Context,int Parallel=1,bool SupportsReasoningOff=false,string Provider="lmstudio");
public sealed record ModelReply(string Text,int InputTokens,int OutputTokens,int ReasoningTokens,bool Truncated=false)
{
    public int CachedInputTokens {get;init;}
    public string? ReportedModel {get;init;}
}
public sealed record ProgressInfo(string Stage,string Message,int ActiveRequests=-1)
{
    public int? OutputCharacters { get; init; }
    public decimal? EstimatedUsd { get; init; }
}
public sealed class ModelContextException(string message):IOException(message);
internal sealed class OpenAiBalanceExhaustedException(bool rejectedOnFirstAttempt)
    : HttpRequestException("Исчерпан баланс OpenAI API.", null, HttpStatusCode.TooManyRequests)
{
    internal bool RejectedOnFirstAttempt { get; } = rejectedOnFirstAttempt;
}
public sealed class IncompleteResponseException(string message,string reason="connection_closed"):IOException(message)
{ public string Reason { get; }=reason; }
internal static class Store
{
    public static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web)
    {WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};
    public static string Serialize<T>(T value)=>JsonSerializer.Serialize(value,Json);
    public static T Read<T>(string path)=>JsonSerializer.Deserialize<T>(ResultStore.ReadText(path),Json)??throw new InvalidDataException("Пустой файл: "+path);
    public static string Hash(string value)=>ResultStore.Hash(value);
    public static void Write<T>(string path,T value)=>ResultStore.Text(path,Serialize(value));
    public static void Text(string path,string value)=>ResultStore.Text(path,value);
}
