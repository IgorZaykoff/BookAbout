// Проверяет работу токенизатора при транспортных ошибках. Повтор ограничен, использует тот же вход и
// сохраняет понятную причину окончательного отказа.

using BookForm;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class TokenCounterChecks
{
    public static async Task Run(string root, Func<string,Func<Task>,Task> test, Action<bool,string> assert)
    {
        await test("tokenizer_recovers_transport_errors_without_changing_input", async () => {
            foreach (string failure in new[] { "fetch", "close", "timeout" }) {
                await using var server = new TokenServer(failure);
                using var counter = new LocalTokenCounter(server.Address, TimeSpan.FromSeconds(1), TimeSpan.Zero);
                int count = await counter.CountChat("gemma", "instruction", "Исходный текст", default);
                assert(count == 123 && server.Connections == 2, "No reconnect after " + failure);
                assert(server.Inputs.Count == 2 && server.Inputs.Distinct().Count() == 1, "Retry changed input");
                assert(await counter.CountChat("gemma", "instruction", "Исходный текст", default) == 123 && server.Connections == 2, "Healthy socket not reused");
            }
        });
        await test("tokenizer_bounds_retries_and_preserves_server_error", async () => {
            foreach (string failure in new[] { "persistent", "permanent" }) {
                await using var server = new TokenServer(failure);
                using var counter = new LocalTokenCounter(server.Address, TimeSpan.FromSeconds(3), TimeSpan.Zero);
                try { await counter.CountChat("gemma", "instruction", "text", default); throw new Exception("Failure accepted as a token count"); }
                catch (IOException e) { assert(e.ToString().Contains(failure == "persistent" ? "fetch failed" : "model not found"), "Server error lost"); }
                assert(server.Connections == (failure == "persistent" ? 3 : 1), "Wrong retry bound");
            }
        });
        await test("tokenizer_cancellation_resets_connection_without_retry", async () => {
            await using var server = new TokenServer("timeout");
            using var counter = new LocalTokenCounter(server.Address, TimeSpan.FromSeconds(3), TimeSpan.Zero);
            using var cancel = new CancellationTokenSource();
            var running = counter.CountChat("gemma", "instruction", "text", cancel.Token);
            await server.FirstCount.Task.WaitAsync(TimeSpan.FromSeconds(3)); cancel.Cancel();
            try { await running; throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { }
            assert(server.Connections == 1, "Cancellation retried");
            assert(await counter.CountChat("gemma", "instruction", "text", default) == 123 && server.Connections == 2, "Counter unusable after cancellation");
        });
        await test("failed_tokenization_saves_request_without_generation", async () => {
            string folder = Path.Combine(root, "tokenization-failed"); var model = new UnavailableCounter();
            try { await new SignificanceSession(folder, model, default).Request("rate-test", "instructions", new { text = "Полный исходник" }); throw new Exception("No failure"); }
            catch (IOException) { }
            string path = Directory.GetFiles(Path.Combine(folder, "requests"), "*.request.json").Single();
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            assert(saved.RootElement.GetProperty("Input").GetString()!.Contains("Полный исходник") && saved.RootElement.GetProperty("InputTokens").ValueKind == JsonValueKind.Null, "Pending input missing");
            assert(model.Generations == 0, "Generation started without a count");
        });
    }
    sealed class UnavailableCounter : IKinshipModel
    {
        public int Generations;
        public Task<int> CountAsync(string system,string input,CancellationToken token) => throw new IOException("Tokenizer unavailable");
        public Task<string> ExtractAsync(string system,string input,CancellationToken token) { Generations++; throw new Exception("Unexpected generation"); }
    }
    sealed class TokenServer : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0); readonly CancellationTokenSource stop = new(); readonly Task loop;
        readonly string failure; int counts;
        public int Connections; public List<string> Inputs = [];
        public TaskCompletionSource FirstCount = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Uri Address { get; }
        public TokenServer(string failure) {
            this.failure = failure; listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Address = new($"ws://127.0.0.1:{port}/llm"); loop = Serve();
        }
        async Task Serve() {
            try { while (!stop.IsCancellationRequested) {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                // Minimal loopback WebSocket upgrade; no HTTP.sys registration or admin rights.
                var header = new StringBuilder(); byte[] one = new byte[1];
                while (!header.ToString().EndsWith("\r\n\r\n")) {
                    if (header.Length > 8192 || await stream.ReadAsync(one, stop.Token) == 0) throw new IOException("Invalid test handshake");
                    header.Append((char)one[0]);
                }
                string key = header.ToString().Split("\r\n").Single(s=>s.StartsWith("Sec-WebSocket-Key:",StringComparison.OrdinalIgnoreCase)).Split(':',2)[1].Trim();
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key+"258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),stop.Token);
                using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan); Connections++;
                try {
                    await Read(socket); await Send(socket, new { success = true });
                    while (!stop.IsCancellationRequested) {
                        var call = await Read(socket); int id = call.GetProperty("callId").GetInt32(); string endpoint = call.GetProperty("endpoint").GetString()!;
                        if (endpoint == "applyPromptTemplate") {
                            string formatted = call.GetProperty("parameter").GetProperty("history").GetRawText(); Inputs.Add(formatted);
                            await Send(socket, new { type = "rpcResult", callId = id, result = new { formatted } });
                        } else if (endpoint == "countTokens") {
                            counts++; FirstCount.TrySetResult();
                            string mode = counts == 1 || failure is "persistent" or "permanent" ? failure : "success";
                            if (mode == "close") { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "restart", stop.Token); break; }
                            if (mode == "timeout") continue;
                            if (mode is "fetch" or "persistent" or "permanent") await Send(socket, new { type = "rpcError", callId = id, error = new { message = mode == "permanent" ? "model not found" : "Engine protocol tokenize request failed: fetch failed" } });
                            else await Send(socket, new { type = "rpcResult", callId = id, result = new { tokenCount = 123 } });
                        } else throw new Exception("Unexpected endpoint: " + endpoint);
                    }
                } catch (Exception e) when (e is WebSocketException or EndOfStreamException) { }
            }} catch (Exception e) when (stop.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        async Task<JsonElement> Read(WebSocket socket) {
            using var bytes = new MemoryStream(); byte[] buffer = new byte[4096]; ValueWebSocketReceiveResult part;
            do { part = await socket.ReceiveAsync(buffer.AsMemory(), stop.Token); if (part.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException(); bytes.Write(buffer, 0, part.Count); } while (!part.EndOfMessage);
            using var doc = JsonDocument.Parse(bytes.ToArray()); return doc.RootElement.Clone();
        }
        async Task Send(WebSocket socket, object value) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, stop.Token);
        public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); await loop; stop.Dispose(); }
    }
}
