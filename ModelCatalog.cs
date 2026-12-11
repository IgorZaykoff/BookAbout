// Читает каталоги моделей, нормализует ID и отделяет языковые модели от эмбеддеров. Получение списка
// не требует запуска генерации.

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BookForm;

public sealed record ModelOption(string Id, string Name, int? Context=null, bool IsEmbedding=false)
{
    public string? Architecture {get;init;}
    public override string ToString() => Name;
}
public sealed record LocalModels(ModelOption[] Language, ModelOption[] Embedding);

public sealed class ModelCatalog(HttpClient http)
{
    public async Task<LocalModels> LmStudio(CancellationToken token)
    {
        using var json = await Get("http://127.0.0.1:1234/api/v1/models", null, token);
        var models = Array(json.RootElement, "models");
        ModelOption[] Select(string type) => models.Where(m => String(m, "type") == type)
            .Select(m => new ModelOption(Required(m, "key"), String(m, "display_name") ?? Required(m, "key"),
                m.TryGetProperty("max_context_length", out var size) && size.TryGetInt32(out var limit) ? limit : null, type == "embedding")
                {Architecture=String(m,"architecture")})
            .DistinctBy(m => m.Id).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(Select("llm"), Select("embedding"));
    }

    public async Task<ModelOption[]> Ollama(CancellationToken token)
    {
        using var cloud=new Providers.CloudModelClient(http);
        return (await cloud.Models("ollama",token)).Select(m=>new ModelOption(m.Name,m.Name,m.Context)).ToArray();
    }

    public async Task<ModelOption[]> OpenAi(string key, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("Введите ключ GPT API в поле ниже и повторите обновление.");
        using var cloud=new Providers.CloudModelClient(http){OpenAiKey=key};
        return (await cloud.Models("openai",token)).Select(m=>new ModelOption(m.Name,m.Name,m.Context)).ToArray();
    }

    internal async Task<ModelOption[]> Gateway(Providers.ThesisGateway gateway, string key, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"Сохраните ключ через кнопку «Ключ {gateway.Name}».");
        if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
            throw new InvalidDataException($"Ключ {gateway.Name} содержит недопустимые символы.");
        using var json = await Get(gateway.BaseUrl + "/models", key, token);
        return ReadModelList(json.RootElement);
    }

    internal static ModelOption[] ReadModelList(JsonElement json, string? type = null) =>
        Array(json, "data").Where(model => type == null || String(model, "type") is not { } actual || actual == type)
            .Select(model => Required(model, "id")).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase).Select(id => new ModelOption(id, id)).ToArray();


    private async Task<JsonDocument> Get(string url, string? key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            var reason = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Сервис не принял ключ доступа (HTTP 401).",
                HttpStatusCode.Forbidden => "Нет доступа к каталогу моделей (HTTP 403).",
                HttpStatusCode.TooManyRequests => "Сервис ограничил частоту запросов. Повторите позже (HTTP 429).",
                _ => $"Не удалось получить каталог (HTTP {(int)response.StatusCode})."
            };
            // Do not echo server bodies: authentication errors can include secret fragments.
            throw new HttpRequestException(reason, null, response.StatusCode);
        }
        using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }

    private static JsonElement[] Array(JsonElement root, string property) =>
        root.TryGetProperty(property, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().ToArray() : throw new InvalidDataException("Сервис вернул неверный формат каталога моделей.");
    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Required(JsonElement item, string name) =>
        String(item, name) is { Length: > 0 } value ? value : throw new InvalidDataException("В каталоге отсутствует идентификатор модели.");
}
