// Описывает исторические шлюзы для сохранённых конфигураций тезисов. Проверка облачной политики стоит
// перед формированием запроса и передачей учётных данных.

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookForm.Providers;

internal sealed record ThesisGateway(string Name, string Prefix, string BaseUrl, string DefaultModel)
{
    internal static readonly ThesisGateway Polza = new("Polza AI", "polza/", "https://polza.ai/api/v1", "openai/gpt-6-luna");
    internal static readonly ThesisGateway AiTunnel = new("AI Tunnel", "aitunnel/", "https://api.aitunnel.ru/v1", "gpt-5.6-sol");
    internal static readonly ThesisGateway[] All = [Polza, AiTunnel];

    internal static ThesisGateway? ForWriter(string writer) =>
        All.FirstOrDefault(gateway => writer.StartsWith(gateway.Prefix, StringComparison.Ordinal));

    internal static ThesisGateway? ForProvider(string provider) =>
        All.FirstOrDefault(gateway => gateway.Name == provider);
}

internal sealed class ThesisGatewayClient(HttpClient http, ThesisGateway gateway, string key) : IDisposable
{
    private readonly SemaphoreSlim requests = new(1);

    internal async Task<string> Complete(string model, string system, string input, int output,
        string? folder, CancellationToken token)
    {
        StageModels.RequireCloudLuna(gateway.Name, model);
        var payload = new
        {
            model,
            messages = new[] { new { role = "system", content = PromptCatalog.Render(system).ReplaceLineEndings("\n") }, new { role = "user", content = input } },
            max_tokens = output,
            stream = false
        };
        string? cache = folder == null ? null : Path.Combine(folder, "gateway-responses",
            ResultStore.Hash(gateway.BaseUrl + "\n" + Store.Serialize(payload)) + ".txt");

        await requests.WaitAsync(token);
        try
        {
            if (cache != null && File.Exists(cache)) return ResultStore.ReadText(cache);
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException($"Сохраните ключ через кнопку «Ключ {gateway.Name}».");
            if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
                throw new InvalidDataException($"Ключ {gateway.Name} содержит недопустимые символы.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, gateway.BaseUrl + "/chat/completions")
                {
                    Content = JsonContent.Create(payload, options: Store.Json)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                string? charge = RetellingAccounting.StartCharge(gateway.Name + "/" + model);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode)
                {
                    string hint = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "Проверьте ключ выбранного сервиса.",
                        HttpStatusCode.Forbidden => "Проверьте права ключа и доступ к модели.",
                        HttpStatusCode.PaymentRequired => "Недостаточно средств или исчерпан лимит ключа.",
                        HttpStatusCode.NotFound => "Проверьте идентификатор модели.",
                        HttpStatusCode.TooManyRequests => "Сервис ограничил частоту запросов.",
                        _ => "Сервис не обработал запрос."
                    };
                    throw new HttpRequestException($"{gateway.Name} · HTTP {(int)response.StatusCode}. {hint}", null, response.StatusCode);
                }

                var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline.Token);
                RetellingAccounting.RecordUnpricedUsage(charge, result, gateway.Name);
                if (result.ValueKind != JsonValueKind.Object ||
                    !result.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                    throw new InvalidDataException($"{gateway.Name} не вернул ответ модели {model}.");
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var reason) &&
                    reason.GetString() is "length" or "content_filter" or "error")
                    throw new InvalidDataException($"{gateway.Name} вернул незавершённый ответ модели {model}.");
                var text = choice.GetProperty("message").GetProperty("content").GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException($"{gateway.Name} вернул пустой ответ модели {model}.");
                string fence = new((char)96, 3);
                if (text.StartsWith(fence, StringComparison.Ordinal) && text.EndsWith(fence, StringComparison.Ordinal))
                {
                    int start = text.IndexOf('\n');
                    if (start > 0 && start < text.Length - fence.Length) text = text[(start + 1)..^3].Trim();
                }
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException($"{gateway.Name} вернул пустой ответ модели {model}.");
                if (cache != null) ResultStore.Text(cache, text);
                return text;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException($"{gateway.Name} не ответил за отведённое время."); }
        }
        finally { requests.Release(); }
    }

    public void Dispose() => requests.Dispose();
}
