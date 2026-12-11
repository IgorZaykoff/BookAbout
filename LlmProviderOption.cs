// Преобразует сохранённые имена провайдеров и моделей в значения селекторов. Нормализация нужна для
// конфигураций предыдущих версий.

namespace BookForm;

public sealed record LlmProviderOption(string Id,string Label)
{
    public override string ToString()=>Label;
    public static readonly LlmProviderOption[] All=[new("LM Studio","LM Studio"),new("Ollama","Ollama — облачные модели"),new("GPT API","GPT — OpenAI API")];
    internal static readonly LlmProviderOption[] ForSettings = All.Where(provider => provider.Id != "Ollama").ToArray();
    public static string Normalize(string value)=>All.FirstOrDefault(p=>p.Id==value||p.Label==value)?.Id??value switch
    {"lmstudio"=>"LM Studio","ollama"=>"Ollama","openai"=>"GPT API",_=>value};
    public static string ModelId(string value) => value.StartsWith("openai/", StringComparison.Ordinal) ||
        value.StartsWith("ollama/", StringComparison.Ordinal) ? value[7..] :
        value.StartsWith(Providers.GigaChatClient.Prefix, StringComparison.Ordinal) ? value[Providers.GigaChatClient.Prefix.Length..] :
        Providers.ThesisGateway.ForWriter(value) is { } gateway ? value[gateway.Prefix.Length..] : value;
}
