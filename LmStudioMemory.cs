// Выбирает загруженные экземпляры для освобождения памяти перед сменой модели. Текущий нужный
// экземпляр исключается из списка выгрузки.

using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookForm;

internal static class LmStudioMemory
{
    internal static async Task ClearExcept(HttpClient http, JsonElement catalog, string? keep, CancellationToken token)
    {
        var loaded = OtherInstances(catalog, keep);
        if (loaded.Length == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            foreach (string id in loaded)
            {
                using var response = await http.PostAsJsonAsync("http://127.0.0.1:1234/api/v1/models/unload",
                    new { instance_id = id }, deadline.Token);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                    throw new HttpRequestException($"LM Studio не выгрузил модель «{id}» (HTTP {(int)response.StatusCode}).");
            }

            while (true)
            {
                using var response = await http.GetAsync("http://127.0.0.1:1234/api/v1/models", deadline.Token);
                response.EnsureSuccessStatusCode();
                using var verified = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token),
                    cancellationToken: deadline.Token);
                if (OtherInstances(verified.RootElement, keep).Length == 0) break;
                await Task.Delay(200, deadline.Token);
            }
            AppLog.Write("lmstudio.memory.cleared", new { Released = loaded, Kept = keep });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("LM Studio не подтвердил освобождение памяти за 30 секунд.");
        }
    }

    private static string[] OtherInstances(JsonElement catalog, string? keep) => catalog.GetProperty("models").EnumerateArray()
        .Where(m => m.TryGetProperty("loaded_instances", out _))
        .SelectMany(m => m.GetProperty("loaded_instances").EnumerateArray())
        .Select(i => i.GetProperty("id").GetString() ?? throw new InvalidDataException("LM Studio не указал ID загруженной модели."))
        .Where(id => id != keep).Distinct(StringComparer.Ordinal).ToArray();
}
