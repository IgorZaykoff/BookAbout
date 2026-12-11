// Описывает словарь и данные графа персонажей, а также контракт адаптера модели. Бюджеты и извлечение
// вынесены в интерфейс, используемый рабочими и тестовыми клиентами.

using System.Text;
using System.Text.Json;

namespace BookForm;

public sealed record KinshipTerm(string Id, string Term, string Gender, string ReferenceGender, string Definition, string Notes,
    string Category = "", bool Symmetric = false, bool ReviewOnly = false);
public sealed class KinshipDictionary
{
    public string Hash { get; }
    public string Version { get; }
    public IReadOnlyDictionary<string, KinshipTerm> Terms { get; }
    public string Prompt { get; }
    public KinshipDictionary(params string[] paths)
    {
        var sources = paths.Select(File.ReadAllText).ToArray();
        Hash = ResultStore.Hash(string.Join("\n---dictionary---\n", sources));
        Version = "bookabout-relations-dictionaries-1";
        string S(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
        bool B(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
        var terms = new List<KinshipTerm>();
        foreach (var source in sources)
        {
            using var json = JsonDocument.Parse(source);
            if (S(json.RootElement, "schemaVersion") is not ("bookabout-kinship-1" or "bookabout-social-1"))
                throw new InvalidDataException("Неизвестная версия справочника отношений.");
            terms.AddRange(json.RootElement.GetProperty("terms").EnumerateArray().Select(t => new KinshipTerm(
                S(t, "id"), S(t, "term"), S(t, "subjectGender"), S(t, "referenceGender"), S(t, "definition"), S(t, "notes"),
                S(t, "category"), B(t, "symmetric"), B(t, "reviewOnly"))));
        }
        Terms = terms.ToDictionary(t => t.Id);
        // Keep all senses available; do not prefilter by literal words (inflection, paraphrase, other languages).
        Prompt = string.Join('\n', Terms.Values.Select(t => $"{t.Id} | {t.Term} | A:{t.Gender}" +
            (t.ReferenceGender.Length > 0 ? $" B:{t.ReferenceGender}" : "") + (t.Symmetric ? " ↔" : " →") + $" | {t.Definition}")) +
            "\nDictionary qualifications:\n" + string.Join('\n', Terms.Values.Where(t => t.Notes.Length > 0).Select(t => t.Notes).Distinct());
    }
    public static KinshipDictionary LoadDefault()
    {
        var external = Path.Combine(ResultStore.DefaultRoot, "reference", "kinship", "kinship-ru-v1.json");
        var social = Path.Combine(ResultStore.DefaultRoot, "reference", "social", "social-relations-en-v1.json");
        return new(File.Exists(external) ? external : Path.Combine(AppContext.BaseDirectory, "Reference", "kinship-ru-v1.json"),
            File.Exists(social) ? social : Path.Combine(AppContext.BaseDirectory, "Reference", "social-relations-en-v1.json"));
    }
}

public sealed record KinshipCitation(string BookId, int ChunkNumber, int ParagraphNumber, int SentenceNumber,
    int NumberInParagraph, int Start, int End, string Quote, string Kind = "relation")
{
    public string CheckStatus { get; init; } = "unchecked";
    public string CheckNote { get; init; } = "";
    public string SourceSentence { get; init; } = "";
    public string MatchedText { get; init; } = "";
}
public sealed record KinshipCharacter(string Id, string Name, string Gender, KinshipCitation[] Mentions)
{
    public string[] Aliases { get; init; } = [];
    public string Description { get; init; } = "";
    public NarrativeRole[] Roles { get; init; } = [];
}
public sealed record KinshipRelation(string Id, string SubjectId, string ObjectId, string TermId, string Term,
    string Status, string Explanation, string NarrativeTime, KinshipCitation[] Evidence, string Category = "", bool Symmetric = false);
public sealed record KinshipGraph(string Version, string BookId, string DictionaryHash, string Provider, string Model,
    string ChunkHash, int CompletedUnits, int TotalUnits, bool Complete, KinshipCharacter[] Characters,
    KinshipRelation[] Relations, string[] Warnings)
{
    public string Mode { get; init; } = "A";
    public CharacterImportance[] Importance { get; init; } = [];
    public bool ImportanceFinal { get; init; }
    public StoryBinding[] Bindings { get; init; } = [];
    public AliasFact[] AliasFacts { get; init; } = [];
    public IdentityDecision[] IdentityDecisions { get; init; } = [];
    public CharacterRedirect[] Redirects { get; init; } = [];
    public KinshipCharacter[] SourceCharacters { get; init; } = [];
    public KinshipRelation[] SourceRelations { get; init; } = [];
    public string SafetyVersion { get; init; } = "";
    public StoryFactIssue[] FactIssues { get; init; } = [];
}
public interface IKinshipModel
{
    int Parallelism => 1;
    Task<string> ExtractAsync(string system, string input, CancellationToken token);
    Task<ContextBudget> GetBudgetAsync(CancellationToken token) => Task.FromResult(new ContextBudget(32768, 4096, 1024, false));
    async Task<ContextBudget> FitBudgetAsync(int inputTokens, CancellationToken token) =>
        (await GetBudgetAsync(token)).Fit(inputTokens);
    Task<int> CountAsync(string system, string input, CancellationToken token) =>
        Task.FromResult(System.Text.Encoding.UTF8.GetByteCount(system + input) + 64);
}

public static partial class KinshipAnalysis
{
    public const string Version = "relations-v5-registry";
    private static readonly JsonSerializerOptions ModelJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions PromptJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public const string Instructions = StoryProtocol.Instructions;

    public static string ChunkHash(IEnumerable<TextChunk> chunks) => ResultStore.Hash(JsonSerializer.Serialize(chunks.Select(c => new { c.Number, c.Start, c.End })));
    public static string Folder(string chunkFolder, KinshipDictionary dictionary, string provider, string model, string mode = "A") =>
        Path.Combine(chunkFolder, "kinship", ResultStore.Hash($"{Version}|{dictionary.Hash}|{provider}|{model}|{mode}"+PromptCatalog.Revision(PromptRoute.LiteraryTools)));

    private static void SaveGraph(string folder, KinshipGraph graph)
    {
        ResultStore.Write(Path.Combine(folder, "relations.json"), graph);
        ResultStore.Write(Path.Combine(folder,"fact-review.json"),new{Policy=StoryFactSafety.Version,graph.BookId,Pending=graph.FactIssues});
        SaveAliasReport(folder, graph);
        ResultStore.Write(Path.Combine(folder, "quote-checks.json"), new
        {
            graph.BookId,
            graph.CompletedUnits,
            Policy = "verbatim original sentences selected by the model; literary interpretation is not automatically verified",
            Citations = AllCitations(graph)
        });
        var people = graph.Characters.ToDictionary(c => c.Id);
        var report = new StringBuilder($"Связи персонажей: {graph.Relations.Length}\nКнига ID: {graph.BookId}\n" +
            $"Обработано {graph.CompletedUnits}/{graph.TotalUnits}. Направление: A приходится B указанным родственником.\n" +
            "Цитаты получены из оригинала по номерам предложений. Трактовка персонажей и отношений — вывод модели.\n\n");
        foreach (var r in graph.Relations)
        {
            report.AppendLine($"{people[r.SubjectId].Name} — {r.Term} {(r.Symmetric ? "↔" : "→")} {people[r.ObjectId].Name} [{r.Status}] {r.NarrativeTime}");
            report.AppendLine(r.Explanation);
            foreach (var e in r.Evidence)
            {
                report.AppendLine($"{(e.Kind == "identity" ? "Упоминание персонажа" : "Доказательство связи")}: чанк {e.ChunkNumber}, абзац {e.ParagraphNumber}, предложение {e.SentenceNumber}: «{e.Quote}» [{e.CheckStatus}]");
                if (e.CheckStatus == "review") report.AppendLine($"  {e.CheckNote}\n  Оригинал: {e.SourceSentence}");
            }
            report.AppendLine();
        }
        if (graph.Warnings.Length > 0) report.AppendLine("Замечания для просмотра (данные сохранены):\n" + string.Join('\n', graph.Warnings));
        ResultStore.Text(Path.Combine(folder, "relations.txt"), report.ToString());
    }

}
