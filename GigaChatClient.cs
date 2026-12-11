// Содержит клиент исторического подключения GigaChat. Каталог имеет собственную авторизацию, а на
// входе в генерацию действует общее правило разрешённых облачных моделей.

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookForm.Providers;

internal sealed class GigaChatClient(HttpClient http, string authorizationKey)
{
    internal const string ProviderName = "GigaChat API";
    internal const string Prefix = "gigachat/";
    internal const string Ultra = "GigaChat-3-Ultra";
    internal const string Pro = "GigaChat-2-Pro";
    private const string OAuthEndpoint = "https://ngw.devices.sberbank.ru:9443/api/v2/oauth";
    private const string ChatEndpoint = "https://api.giga.chat/v1/chat/completions";
    private readonly SemaphoreSlim requests = new(1);
    private AccessToken? access;
    private sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

    internal async Task<string> Complete(string model, string system, string input, int output,
        string? folder, CancellationToken token)
    {
        StageModels.RequireCloudLuna(ProviderName, model);
        system = PromptCatalog.Render(system);
        string canonicalSystem = system.ReplaceLineEndings("\n");
        string? cached = folder == null ? null : CachePath(folder, canonicalSystem);
        string? previousCache = folder == null || canonicalSystem == system ? null : CachePath(folder, system);
        await requests.WaitAsync(token);
        try
        {
            if (cached != null && File.Exists(cached)) return ResultStore.ReadText(cached);
            if (previousCache != null && File.Exists(previousCache)) return ResultStore.ReadText(previousCache);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                string? charge = RetellingAccounting.StartCharge(ProviderName + "/" + model);
                string text = await Generate(model, canonicalSystem, input, output, charge, deadline.Token);
                if (cached != null) ResultStore.Text(cached, text);
                return text;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("GigaChat не ответил за отведённое время."); }
        }
        finally { requests.Release(); }

        string CachePath(string root, string prompt) => Path.Combine(root, "gigachat-responses",
            ResultStore.Hash(Store.Serialize(new { model, system = prompt, input, output })) + ".txt");
    }

    internal async Task<ModelOption[]> Models(CancellationToken token)
    {
        await requests.WaitAsync(token);
        try
        {
            using var response = await SendCatalog(token);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return await ReadCatalog(response, token);
            access = null;
            using var retry = await SendCatalog(token);
            return await ReadCatalog(retry, token);
        }
        finally { requests.Release(); }
    }

    private async Task<HttpResponseMessage> SendCatalog(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.giga.chat/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Token(token));
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static async Task<ModelOption[]> ReadCatalog(HttpResponseMessage response, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Каталог GigaChat · HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        using var json = await ReadJson(response, token);
        return ModelCatalog.ReadModelList(json.RootElement, "chat");
    }

    private async Task<string> Generate(string model, string system, string input, int output, string? charge, CancellationToken token)
    {
        using var response = await SendChat(model, system, input, output, token);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return await ReadAnswer(response, model, charge, token);
        // The server rejected authentication, so the first request did not generate an answer.
        access = null;
        using var retry = await SendChat(model, system, input, output, token);
        return await ReadAnswer(retry, model, charge, token);
    }

    private async Task<HttpResponseMessage> SendChat(string model, string system, string input, int output, CancellationToken token)
    {
        string bearer = await Token(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model,
                messages = new[] { new { role = "system", content = system }, new { role = "user", content = input } },
                max_tokens = output, stream = false
            }, options: Store.Json)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private async Task<string> Token(CancellationToken token)
    {
        if (access is { } saved && saved.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return saved.Value;
        if (string.IsNullOrWhiteSpace(authorizationKey))
            throw new InvalidOperationException("Добавьте ключ через кнопку «Ключ GigaChat API».");
        if (!System.Text.RegularExpressions.Regex.IsMatch(authorizationKey, @"\A[A-Za-z0-9+/]+={0,2}\z"))
            throw new InvalidDataException("Ключ GigaChat должен содержать строку Base64 из проекта.");
        using var request = new HttpRequestMessage(HttpMethod.Post, OAuthEndpoint)
        {
            Content = new FormUrlEncodedContent([new("scope", "GIGACHAT_API_PERS")])
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", authorizationKey);
        request.Headers.Add("RqUID", Guid.NewGuid().ToString("D"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Авторизация GigaChat · HTTP {(int)response.StatusCode}. Проверьте ключ проекта физлица.");
        using var json = await ReadJson(response, token);
        var body = json.RootElement;
        string? value = body.GetProperty("access_token").GetString();
        long expires = body.GetProperty("expires_at").GetInt64();
        if (string.IsNullOrWhiteSpace(value) || expires <= 0)
            throw new InvalidDataException("GigaChat вернул некорректный токен или срок его действия.");
        var expiry = expires >= 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(expires)
            : DateTimeOffset.FromUnixTimeSeconds(expires);
        access = new(value, expiry);
        return value;
    }

    private static async Task<string> ReadAnswer(HttpResponseMessage response, string model, string? charge, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
        {
            string hint = response.StatusCode switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound => "Модель недоступна этому проекту.",
                HttpStatusCode.PaymentRequired or HttpStatusCode.TooManyRequests => "Проверьте остаток токенов и ограничения проекта.",
                HttpStatusCode.UnprocessableEntity => "Проверьте размер контекста и параметры запроса.",
                _ => "Сервис не принял запрос."
            };
            throw new HttpRequestException($"{model} · HTTP {(int)response.StatusCode}. {hint}", null, response.StatusCode);
        }

        using var json = await ReadJson(response, token);
        var body = json.RootElement;
        RetellingAccounting.RecordUnpricedUsage(charge, body, ProviderName);
        string? actual = body.GetProperty("model").GetString();
        if (actual != model && actual?.StartsWith(model + ":", StringComparison.Ordinal) != true)
            throw new InvalidDataException($"GigaChat не подтвердил выполнение запроса моделью {model}.");
        var choice = body.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() != "stop")
            throw new InvalidDataException($"{model} не завершила ответ. Проверьте лимит вывода или параметры запроса.");
        string? text = choice.GetProperty("message").GetProperty("content").GetString();
        return string.IsNullOrWhiteSpace(text)
            ? throw new InvalidDataException($"{model} вернула пустой ответ.") : text;
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }
}
