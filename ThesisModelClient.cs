// Отправляет запрос выбранной для тезисов модели. Рабочий профиль определяет параметры исполнителя, а
// папка операции задаёт место для повторного использования ответа.

using System.Net.Http;
using BookForm.Providers;

namespace BookForm;

// The selected provider applies only to generation and review, never to source segmentation.
internal interface IThesisModel : IAsyncDisposable
{
    int Parallelism { get; }
    Task<int> WorkersFor(string operation, CancellationToken token) => Task.FromResult(Parallelism);
    Task<string> Ask(string operation, string system, string input, int output, string folder,
        CancellationToken token, IProgress<ProgressInfo>? progress = null, string? legacyUser = null);
}

internal sealed class ThesisModelClient : IThesisModel
{
    private readonly string writer;
    private readonly NonfictionLocalModel? local;
    private readonly CloudModelClient? cloud;
    private readonly GigaChatClient? giga;
    private readonly ThesisGatewayClient? gatewayClient;
    private Task<ModelInfo>? cloudModel;
    private readonly object sync = new();

    internal ThesisModelClient(HttpClient http, string openAiKey, string writer, StageModelProfile profile,
        int localOutput, int? localParallelism, GigaChatClient? gigaChat = null, string gatewayKey = "")
    {
        this.writer = writer;
        if (writer.StartsWith(GigaChatClient.Prefix, StringComparison.Ordinal))
            giga = gigaChat ?? throw new InvalidOperationException("Клиент GigaChat не настроен.");
        else if (ThesisGateway.ForWriter(writer) is { } gateway)
            gatewayClient = new ThesisGatewayClient(http, gateway, gatewayKey);
        else if (CloudModelClient.IsCloud(writer))
            cloud = new CloudModelClient(http) { OpenAiKey = openAiKey };
        else
            local = new NonfictionLocalModel(writer, localOutput);
    }

    public int Parallelism => local?.Parallelism ?? (writer.StartsWith("openai/", StringComparison.Ordinal) ? 3 : 1);

    public async Task<string> Ask(string operation, string system, string input, int output, string folder,
        CancellationToken token, IProgress<ProgressInfo>? progress = null, string? legacyUser = null)
    {
        if (local != null)
        {
            using var route = RetellingAccounting.Route(operation,operation,"LM Studio/" + writer,folder);
            return await local.ExtractAsync(system, input, token, GraphThesisSchema.ForOperation(operation),
                system is QuickAbout.Prompt or QuickAbout.SupplementPrompt ? progress : null);
        }
        if (giga != null) return await giga.Complete(LlmProviderOption.ModelId(writer), system, input, output,
            operation == "theses-connection" ? null : folder, token);
        if (gatewayClient != null) return await gatewayClient.Complete(LlmProviderOption.ModelId(writer), system, input, output,
            operation == "theses-connection" ? null : folder, token);
        bool quickOverview = system is QuickAbout.Prompt or QuickAbout.SupplementPrompt;
        ModelInfo model;
        if (quickOverview && writer == "openai/" + StageModels.Luna) model = CloudModelClient.OpenAiModel(StageModels.Luna);
        else
        {
            Task<ModelInfo> ready;
            lock (sync)
                ready = cloudModel ??= writer.StartsWith("ollama/", StringComparison.Ordinal)
                    ? cloud!.EnsureKnownOllamaCloud(LlmProviderOption.ModelId(writer), token)
                    : cloud!.EnsureReady(writer, progress, token);
            model = await ready;
        }
        object? schema = quickOverview && writer.StartsWith("openai/", StringComparison.Ordinal) ? QuickAbout.Schema(system) : null;
        var reply = await cloud!.Complete(model, system, input, output, operation, folder,
            progress, token, false, null, false, schema: schema, legacyUser: legacyUser, sendAttempts: quickOverview ? 1 : CloudModelClient.MaxSendAttempts);
        return reply.Text;
    }

    public async ValueTask DisposeAsync()
    {
        if (local != null) await local.DisposeAsync();
        cloud?.Dispose();
        gatewayClient?.Dispose();
    }
}
