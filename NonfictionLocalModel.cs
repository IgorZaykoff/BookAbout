// Готовит локального редактора и связывает его с настройками LM Studio. Выбор конкретного экземпляра и
// сетевой обмен выполняются в одном адаптере.

using System.Net.Http;
using BookForm.Providers;

namespace BookForm;

// Production nonfiction has two capabilities: no model, or this sealed local editor.
// A saved provider profile or a failing local request cannot enable a cloud client.
internal sealed class NonfictionLocalModel : IKinshipModel, IAsyncDisposable
{
    internal const string SourceIdentity = "original/offline";
    private const int Output = 4096;
    internal const int ReviewOutput = 2 * Output;
    private readonly HttpClient http;
    private readonly HttpMessageInvoker tokenizer;
    private readonly KinshipModel model;

    internal string Identity { get; }

    internal NonfictionLocalModel(string modelId, int outputTokens = Output)
    {
        if (string.IsNullOrWhiteSpace(modelId) || modelId.StartsWith('@'))
            throw new ArgumentException("Выберите установленную модель из каталога LM Studio.", nameof(modelId));
        Identity=EditorIdentity(modelId, outputTokens);
        var handler = CreateHandler();
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        tokenizer = new HttpMessageInvoker(handler, false);
        model = new KinshipModel(http, "LM Studio", modelId, "", localOutputTokens: outputTokens, localTokenizerTransport: tokenizer,
            adaptiveLocalOutput: true);
    }

    internal static bool Allows(IKinshipModel? candidate) => candidate is null or NonfictionLocalModel;
    internal static string EditorIdentity(string modelId, int outputTokens = Output) => $"LM Studio/{modelId}|context={LocalModelSettings.For(modelId).ContextTokens}|output={outputTokens}";
    public int Parallelism => model.Parallelism;

    internal static HttpClient CreateClient() => new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<string> ResolveWriter(CancellationToken token)
    {
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var catalog = await new ModelCatalog(client).LmStudio(deadline.Token);
            return StageModels.Resolve("@gemma4:26b", catalog.Language);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("LM Studio не ответил на запрос каталога для Gemma 4 26B.");
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException("Не удалось получить каталог LM Studio для Gemma 4 26B. " + error.Message, error);
        }
    }

    private static HttpMessageHandler CreateHandler() => new LocalRequestsOnly(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    });

    internal sealed class LocalRequestsOnly(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private static void Check(HttpRequestMessage request)
        {
            Uri? uri = request.RequestUri;
            if (uri is not { IsAbsoluteUri: true, Host: "127.0.0.1", Port: 1234, UserInfo: "" } ||
                (uri.Scheme, uri.AbsolutePath) is not (("http", "/api/v1/models" or "/api/v1/models/load" or "/api/v1/models/unload" or "/v1/chat/completions") or ("ws", "/llm")))
                throw new InvalidOperationException("Редактор научпопа принимает только локальные запросы к LM Studio.");
        }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Check(request);
            return base.Send(request, token);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request);
            return base.SendAsync(request, token);
        }
    }

    public async Task<ContextBudget> GetBudgetAsync(CancellationToken token)
    {
        return await model.GetBudgetAsync(token);
    }

    public async Task<int> CountAsync(string system, string input, CancellationToken token)
    {
        return await model.CountAsync(system, input, token);
    }

    public Task<string> ExtractAsync(string system, string input, CancellationToken token) =>
        ExtractAsync(system, input, token, null);

    internal async Task<string> ExtractAsync(string system, string input, CancellationToken token, object? responseSchema,
        IProgress<ProgressInfo>? progress = null)
    {
        return await model.ExtractAttempt(system, input, token, responseSchema, progress);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await model.ReleaseOwnedAsync();
        }
        finally { model.Dispose(); tokenizer.Dispose(); http.Dispose(); }
    }
}
