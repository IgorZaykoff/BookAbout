// Считает токены через локальный сервис и управляет соединением для таких запросов. Подсчёт
// выполняется для текста в формате, который должен получить генератор.

using System.Net.WebSockets;
using System.Text.Json;

namespace BookForm;

// LM Studio SDK's local WebSocket RPC protocol. Never generates text or loads a model.
public sealed class LocalTokenCounter : IDisposable
{
    private ClientWebSocket? socket;
    private readonly Uri endpoint;
    private readonly TimeSpan requestTimeout;
    private readonly TimeSpan retryDelay;
    private int callId;

    private readonly HttpMessageInvoker? transport;
    public LocalTokenCounter() : this(null) { }
    internal LocalTokenCounter(HttpMessageInvoker? transport) : this(new Uri("ws://127.0.0.1:1234/llm"), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(2)) { this.transport = transport; }
    internal LocalTokenCounter(Uri endpoint, TimeSpan requestTimeout, TimeSpan retryDelay)
    { this.endpoint = endpoint; this.requestTimeout = requestTimeout; this.retryDelay = retryDelay; }

    public async Task<int> CountChat(string instance, string system, string input, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(requestTimeout);
            try
            {
                await Connect(timeout.Token);
                var specifier = new { type = "query", query = new { identifier = instance } };
                var history = new { messages = new[] {
                    new { role = "system", content = new[] { new { type = "text", text = system } } },
                    new { role = "user", content = new[] { new { type = "text", text = input } } }
                } };
                var template = await Rpc("applyPromptTemplate", new { specifier, history,
                    predictionConfigStack = new { layers = Array.Empty<object>() }, opts = new { } }, timeout.Token);
                var count = await Rpc("countTokens", new { specifier, inputString = template.GetProperty("formatted").GetString() }, timeout.Token);
                int total = count.GetProperty("tokenCount").GetInt32();
                if (total < 0) throw new InvalidDataException("Токенизатор вернул отрицательное число токенов.");
                if (attempt > 1) AppLog.Write("tokenizer.recovered", new { instance, attempt, Tokens = total });
                return total;
            }
            catch (Exception ex)
            {
                // A cancelled/failed WebSocket cannot be reused; discard stale RPC replies too.
                Reset();
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                bool transient = ex is WebSocketException or EndOfStreamException or OperationCanceledException
                    || ex is TokenizerRpcException { Retryable: true };
                AppLog.Write("tokenizer.failed", new { instance, attempt, transient }, ex);
                if (!transient || attempt >= 3)
                    throw new IOException("Не удалось точно посчитать токены через LM Studio" +
                        (attempt > 1 ? $" после {attempt} попыток" : "") +
                        ". Генерация не запущена. Причина: " + AppLog.Redact(ex.Message), ex);
                AppLog.Write("tokenizer.retry", new { instance, NextAttempt = attempt + 1 });
                await Task.Delay(retryDelay * attempt, token);
            }
        }
    }

    private async Task Connect(CancellationToken token)
    {
        if (socket?.State == WebSocketState.Open) return;
        Reset(); socket = new ClientWebSocket();
        await socket.ConnectAsync(endpoint, transport, token);
        await Send(new { authVersion = 1, clientIdentifier = "bookabout-" + Guid.NewGuid().ToString("N"),
            clientPasskey = Guid.NewGuid().ToString("N") }, token);
        var auth = await Receive(token);
        if (!auth.TryGetProperty("success", out var ok) || !ok.GetBoolean())
            throw new InvalidDataException("LM Studio не разрешил подключение к токенизатору.");
    }

    private async Task<JsonElement> Rpc(string endpoint, object parameter, CancellationToken token)
    {
        int id = ++callId;
        await Send(new { type = "rpcCall", endpoint, callId = id, parameter }, token);
        while (true)
        {
            var message = await Receive(token);
            if (!message.TryGetProperty("callId", out var reply) || reply.GetInt32() != id) continue;
            if (message.GetProperty("type").GetString() != "rpcResult")
            {
                string detail = AppLog.Redact(message.TryGetProperty("error", out var error) ? error.GetRawText() : message.GetRawText());
                AppLog.Write("tokenizer.rpc_error", new { endpoint, callId = id, Detail = detail });
                bool transient = new[] { "fetch failed", "ECONNRESET", "ECONNREFUSED", "ETIMEDOUT", "socket hang up", "temporarily unavailable", "connection closed" }
                    .Any(marker => detail.Contains(marker, StringComparison.OrdinalIgnoreCase));
                throw new TokenizerRpcException($"{endpoint}: {detail}", transient);
            }
            return message.GetProperty("result").Clone();
        }
    }

    private async Task Send(object value, CancellationToken token) =>
        await socket!.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, token);

    private async Task<JsonElement> Receive(CancellationToken token)
    {
        using var stream = new MemoryStream();
        var buffer = new byte[16384];
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket!.ReceiveAsync(buffer.AsMemory(), token);
            if (part.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException("LM Studio закрыл соединение токенизатора.");
            stream.Write(buffer, 0, part.Count);
            if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("Слишком большой ответ токенизатора.");
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(stream.ToArray());
        return json.RootElement.Clone();
    }

    private void Reset() { socket?.Abort(); socket?.Dispose(); socket = null; }
    public void Dispose() => Reset();
    private sealed class TokenizerRpcException(string message, bool retryable) : Exception(message)
    { public bool Retryable { get; } = retryable; }
}
