// Формирует диагностические записи. Удаление секретов из сообщений важно также для исключений
// провайдера, поскольку в них может оказаться содержимое HTTP-ошибки.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string Session = Guid.NewGuid().ToString("N");
    public static string Folder { get; set; } = Path.Combine(ResultStore.DefaultRoot, "logs");
    public static string FilePath => Path.Combine(Folder, $"bookabout-{DateTime.Now:yyyy-MM-dd}.jsonl");

    public static string Redact(string value)
    {
        value = Regex.Replace(value, @"\bsk-[A-Za-z0-9_-]+", "[REDACTED]");
        value = Regex.Replace(value, @"(?i)(Bearer\s+)[A-Za-z0-9._~+/-]+=*", "$1[REDACTED]");
        return Regex.Replace(value, "(?i)(\"(?:api[_-]?key|authorization|password|secret|token)\"\\s*:\\s*\")[^\"]*(\")", "$1[REDACTED]$2");
    }

    public static void Write(string action, object? data = null, Exception? error = null)
    {
        try
        {
            var entry = JsonSerializer.Serialize(new
            {
                Time = DateTimeOffset.Now, Session, Process = Environment.ProcessId,
                Level = error == null ? "info" : "error", Event = action, Data = data,
                Exception = error == null ? null : Redact(error.ToString())
            });
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(FilePath, Redact(entry) + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.WriteLine("BookAbout log unavailable: " + ex.Message); }
    }
}
