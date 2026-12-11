// Сверяет вопросы и выводы о событиях с материалом книги. Адресные свидетельства позволяют перейти от
// результата проверки к источнику.

using System.Text.Json;
using System.Text.Encodings.Web;

namespace BookForm;

// Reuses the completed interpretation and source checks. Never repeats extraction.
internal static class EventUnderstandingGrounding
{
    internal const string Policy = "original-grounded-interpretation-v1";
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static async Task<EventUnderstandingReport> Run(BookDocument book, EventGraph graph, EventUnderstandingReport draft,
        string folder, IKinshipModel model, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (draft.GroundingPolicy == Policy) return draft;
        string Serialize(object value) => JsonSerializer.Serialize(value, Json);
        string root = Path.Combine(folder, "understanding", "grounding", ResultStore.Hash(Policy + Serialize(draft)));
        string path = Path.Combine(root, "result.json");
        if (File.Exists(path)) {
            var saved = ResultStore.Read<EventUnderstandingReport>(path);
            if (saved.GroundingPolicy != Policy || saved.InputHash != draft.InputHash || !saved.CoveredWorks.SequenceEqual(draft.CoveredWorks))
                throw new InvalidDataException("Сохранённое уточнение относится к другому материалу.");
            Validate(new(saved.Summary, saved.Conclusions, [])); return saved;
        }
        progress?.Report("Общая картина: включение проверок и сверка выводов с оригиналом, началом и финалом.");
        var index = TextIndex.For(book); var events = graph.Events.ToDictionary(e => e.Id);
        object[] Paragraphs(IEnumerable<int> sentences)
        {
            var numbers = sentences.Where(n => n > 0 && n <= index.Sentences.Length).Select(n => index.Sentences[n - 1].ParagraphNumber)
                .SelectMany(n => new[] { n - 1, n, n + 1 }).Where(n => n > 0 && n <= index.Paragraphs.Length).Distinct().Order();
            return numbers.Select(n => { var p = index.Paragraphs[n - 1]; return (object)new { paragraph = n, sentences = p.SentenceNumbers, original = book.Text[p.Start..p.End] }; }).ToArray();
        }
        var nodes = draft.Conclusions.Select(c => new ContextHierarchy.Node("claim-" + c.Id, Serialize(new {
            conclusion = c, original = Paragraphs(c.EventIds.SelectMany(id => EventEvidence.All(events[id]).Select(e => e.SentenceNumber))) }), [c.Id])).ToList();
        // Complete edge paragraphs preserve the narrative frame; do not truncate sentences.
        var edges = index.Paragraphs.Where(p => !p.Heading).Take(12).Concat(index.Paragraphs.TakeLast(28)).SelectMany(p => p.SentenceNumbers);
        nodes.Add(new("frame", Serialize(new { preliminarySummary = draft.Summary, checks = draft.Checks,
            original = Paragraphs(edges.Concat(draft.Checks.SelectMany(c => c.Evidence))) }), ["frame"]));
        ResultStore.Write(Path.Combine(root, "source.json"), nodes);
        var budget = model is StageModelRouter router ? await router.GetBudgetAsync(EventUnderstandingProtocol.Finalize, token)
            : model is KinshipModel real ? await real.GetReceivingBudgetAsync(token) : await model.GetBudgetAsync(token);
        string Render(ContextHierarchy.Node[] values, bool final) => Serialize(new { book = new { book.Title, book.Author }, partial = !final,
            items = values.Select(n => new { n.Id, fragment = n.Id.StartsWith('f'), material = n.Payload }) });
        var result = await ContextHierarchy.Run(nodes.ToArray(), budget.AvailableInput, Render,
            input => model.CountAsync(EventUnderstandingProtocol.Finalize, input, token), async (children, input, final) => {
                string prefix = Path.Combine(root, "requests", ResultStore.Hash(input));
                string raw = await RequestExecutor.Execute(new("STORY_EVENT_UNDERSTANDING_FINALIZE_V1", EventUnderstandingProtocol.Finalize, input, prefix), model, token);
                var reply = JsonSerializer.Deserialize<EventUnderstandingSynthesis>(raw, Json) ?? throw new InvalidDataException("Пустое уточнение.");
                Validate(reply);
                var node = new ContextHierarchy.Node("m" + ResultStore.Hash(input)[..24], Serialize(reply), children.SelectMany(n => n.Sources).Distinct().ToArray());
                ResultStore.Write(prefix + ".node.json", new { Node = node, Children = children.Select(n => n.Id), Final = final }); return node;
            }, token);
        var finalReply = JsonSerializer.Deserialize<EventUnderstandingSynthesis>(result.Payload, Json)!;
        var grounded = draft with { Summary = finalReply.Summary, Conclusions = finalReply.Conclusions, GroundingPolicy = Policy };
        ResultStore.Write(path, grounded); return grounded;

        void Validate(EventUnderstandingSynthesis reply)
        {
            if (string.IsNullOrWhiteSpace(reply.Summary) || reply.Conclusions == null || reply.Questions == null || reply.Questions.Length != 0 ||
                reply.Conclusions.Any(c => c == null || string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.Claim) ||
                    c.Kind is not ("plot" or "character" or "motivation" or "atmosphere" or "narration" or "identity" or "chronology") || c.EventIds == null || c.EventIds.Any(id => !graph.Events.Any(e => e.Id == id))) ||
                reply.Conclusions.Select(c => c.Id).Distinct().Count() != reply.Conclusions.Length)
                throw new InvalidDataException("Некорректное уточнение по оригиналу. Ответ сохранён; автоматического повтора нет.");
        }
    }
}
