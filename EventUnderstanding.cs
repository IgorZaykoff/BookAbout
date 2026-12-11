// Организует общий смысловой разбор уже извлечённых событий. Сохранённые результаты отдельных запросов
// позволяют повторно открыть разбор.

using System.Text.Encodings.Web;
using System.Text.Json;
namespace BookForm;

/// <summary>Whole-book interpretation followed by one source-check round, never a similarity-driven review queue.</summary>
public static class EventUnderstanding
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private sealed record Unit(string Id, string[] Works, string Material);
    private sealed record Passage(int Sentence, int Paragraph, string Text, bool Excerpt);
    private static readonly HashSet<string> Kinds = ["plot", "character", "motivation", "atmosphere", "narration", "identity", "chronology"];

    public static async Task<EventUnderstandingReport> Run(BookDocument book, IReadOnlyList<TextChunk> chunks, KinshipGraph people,
        EventGraph graph, IReadOnlyList<StoryWork> plan, string folder, IKinshipModel llm, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var index = TextIndex.For(book);
        ValidateCoverage();
        var events = graph.Events.ToDictionary(e => e.Id);
        var ordered = plan.OrderBy(w => w.Lines[0].Start).ToArray();
        string[] covered = ordered.Select(w => w.Key).ToArray();
        var knownAddresses = graph.Events.SelectMany(EventEvidence.All).Select(c => c.SentenceNumber)
            .Concat(graph.Links.SelectMany(l => l.Evidence).Select(c => c.SentenceNumber))
            .Concat(ordered.SelectMany(w => new[] { w.Lines[0].Sentence, w.Lines[w.Lines.Length / 2].Sentence, w.Lines[^1].Sentence })).ToHashSet();
        object Card(BookEvent e) => new { e.Id, e.Title, e.Summary, e.Status, e.Time,
            participants = e.Participants.Select(p => new { p.PersonId, p.Designation, p.Role }),
            sentences = EventEvidence.All(e).Select(c => c.SentenceNumber).Distinct().Order().ToArray() };
        string hash = ResultStore.Hash(Serialize(new { EventUnderstandingProtocol.Policy, graph.BookId, graph.ChunkHash,
            events = graph.Events.Select(Card), graph.Links, people = people.Characters.Select(p => new { p.Id, p.Name }), works = covered }));
        string root = Path.Combine(folder, "understanding"), resultPath = Path.Combine(root, "result-" + hash[..24] + ".json");
        if (File.Exists(resultPath))
        {
            var saved = ResultStore.Read<EventUnderstandingReport>(resultPath);
            if (saved.Policy != EventUnderstandingProtocol.Policy || saved.InputHash != hash || !saved.Complete || !saved.CoveredWorks.SequenceEqual(covered))
                throw new InvalidDataException("Сохранённая общая картина относится к другому материалу.");
            ValidateSynthesis(new(saved.Summary, saved.Conclusions, saved.Questions));
            ValidateChecks(saved.Checks, saved.Questions, Passages(saved.Questions));
            return saved;
        }
        async Task<int> InputLimit(string system) => (await (llm is StageModelRouter router ? router.GetBudgetAsync(system, token)
            : llm is KinshipModel real ? real.GetReceivingBudgetAsync(token) : llm.GetBudgetAsync(token))).AvailableInput;
        int limit = await InputLimit(EventUnderstandingProtocol.Synthesize);
        var units = ordered.Select((w, i) =>
        {
            int start = w.Lines[0].Start, end = w.Lines[^1].End;
            var relevant = graph.Events.Where(e => EventEvidence.All(e).Any(c => c.Start < end && c.End > start)).ToArray();
            var ids = relevant.Select(e => e.Id).ToHashSet();
            var persons = relevant.SelectMany(e => e.Participants).Select(p => p.PersonId).ToHashSet();
            var samples = new[] { w.Lines[0], w.Lines[w.Lines.Length / 2], w.Lines[^1] }.DistinctBy(l => (l.Start, l.End))
                .Select(l => new { sentence = l.Sentence, paragraph = l.Paragraph, text = Cut(book.Text[l.Start..l.End], 450), excerpt = l.End - l.Start > 450 });
            return new Unit("u" + (i + 1), [w.Key], Serialize(new { work = w.Key, events = relevant.Select(Card),
                links = graph.Links.Where(l => ids.Contains(l.From) || ids.Contains(l.To)).Select(l => new { l.From, l.To, l.Type, l.Certainty, l.Reason,
                    sentences = l.Evidence.Select(c => c.SentenceNumber).Distinct().ToArray() }),
                characters = people.Characters.Where(p => persons.Contains(p.Id)).Select(p => new { p.Id, p.Name }), samples }));
        }).ToArray();
        object Input(Unit[] values) => new { book = new { title = book.Title, author = book.Author },
            coverage = new { complete = values.SelectMany(u => u.Works).Count() == covered.Length, readingComplete = true, completed = graph.Completed, total = graph.Total },
            units = values.Select(u => new { id = u.Id, fromWork = u.Works[0], toWork = u.Works[^1], material = JsonSerializer.Deserialize<JsonElement>(u.Material) }) };
        // Summaries are fallible prose, not a transport for source addresses. Keep a
        // deterministic catalogue beside compressed spans. Digest inputs remain
        // unchanged so already completed summaries can be reused after recovery.
        var workEvents = ordered.ToDictionary(w => w.Key, w => graph.Events.Where(e => EventEvidence.All(e)
            .Any(c => c.Start < w.Lines[^1].End && c.End > w.Lines[0].Start)).Select(e => e.Id).ToArray());
        object SynthesisInput(Unit[] values)
        {
            if (!values.Any(u => u.Id.StartsWith("d", StringComparison.Ordinal))) return Input(values);
            var input = JsonSerializer.SerializeToElement(Input(values), Json).EnumerateObject()
                .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
            input["referenceRules"] = PromptSupplement.EventIds.Text;
            input["referenceCatalog"] = values.Select(u => new { unitId = u.Id,
                events = u.Works.SelectMany(w => workEvents[w]).Distinct().Select(id => new {
                    id, title = events[id].Title,
                    sentences = EventEvidence.All(events[id]).Select(c => c.SentenceNumber).Distinct().Order().ToArray()
                }).ToArray() }).ToArray();
            return input;
        }
        int synthesisTokens = await llm.CountAsync(EventUnderstandingProtocol.Synthesize, Serialize(SynthesisInput(units)), token);
        while (synthesisTokens > limit)
        {
            int previousTokens = synthesisTokens;
            // Allocate the existing total allowance across the spans before generation.
            int digestLimit = Math.Min(StoryProtocol.InputLimit, await InputLimit(EventUnderstandingProtocol.Digest));
            progress?.Report("События: общий обзор всех частей книги; сжатие сохранённых наблюдений.");
            var groups = new List<Unit[]>();
            string DigestInput(Unit[] units,int target)
            {
                var fields=JsonSerializer.SerializeToElement(Input(units),Json).EnumerateObject()
                    .ToDictionary(f=>f.Name,f=>(object)f.Value.Clone());
                fields["targetCharacters"]=target;
                return Serialize(fields);
            }
            try { await Partition(units); }
            catch (StoryBudgetException) { break; } // The receiver can split inside a single oversized unit.
            var density=groups.Select(g=>g.SelectMany(u=>u.Works).SelectMany(w=>workEvents[w]).Distinct().Count()/
                (double)Math.Max(1,g.Sum(u=>u.Works.Length))).ToArray();
            var budgets=ReadingEvidence.DigestBudgets(density);
            var assignments=groups.Select((group,i)=>(group,budget:budgets[i])).ToArray();
            units = await ParallelWork.Map(assignments, llm.Parallelism, async assignment =>
            {
                var (group,budget)=assignment;
                string input = DigestInput(group,budget);
                string raw = await Request(EventUnderstandingProtocol.Digest, input);
                var digest = Parse<EventUnderstandingDigest>(raw);
                using var response = JsonDocument.Parse(raw);
                var sourceFields = response.RootElement.EnumerateObject().Where(p => p.Name.Equals("sourceUnits", StringComparison.OrdinalIgnoreCase)).ToArray();
                var allowedSources = group.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
                // Provenance comes from the exact request/cache key and is carried below, not from
                // a model-echoed list. If supplied, that list must still contain valid unique references.
                if (sourceFields.Length > 1 || sourceFields.Length == 1 && (digest.SourceUnits == null ||
                    digest.SourceUnits.Any(id => id == null || !allowedSources.Contains(id)) || digest.SourceUnits.Distinct(StringComparer.Ordinal).Count() != digest.SourceUnits.Length))
                    throw new InvalidDataException("Обзор содержит некорректные ссылки на исходные порции. Ответ сохранён; автоматического повтора нет.");
                // Individual spans need not shrink. Only the complete synthesis request's
                // token count determines whether another compression pass is necessary.
                if (string.IsNullOrWhiteSpace(digest.Summary))
                    throw new InvalidDataException("Модель вернула пустой обзор. Исходный ответ сохранён; автоматического повтора нет.");
                return new Unit("d" + ResultStore.Hash(input)[..20], group.SelectMany(u => u.Works).ToArray(), Serialize(new { summary = digest.Summary }));
            }, token);
            synthesisTokens = await llm.CountAsync(EventUnderstandingProtocol.Synthesize, Serialize(SynthesisInput(units)), token);
            if (synthesisTokens > limit && synthesisTokens >= previousTokens)
                break; // A full reference catalogue may dominate: reconcile spans instead of compressing it forever.

            async Task Partition(Unit[] part)
            {
                int inputTokens=await llm.CountAsync(EventUnderstandingProtocol.Digest,DigestInput(part,4800),token);
                if (inputTokens <= digestLimit) { groups.Add(part); return; }
                if (part.Length <= 1) throw new StoryBudgetException(inputTokens,digestLimit);
                int middle = part.Length / 2; await Partition(part[..middle]); await Partition(part[middle..]);
            }
        }
        progress?.Report("События: понимание книги целиком и выбор только существенных вопросов.");
        var synthesis = synthesisTokens <= limit
            ? Parse<EventUnderstandingSynthesis>(await Request(EventUnderstandingProtocol.Synthesize, Serialize(SynthesisInput(units))))
            : await Reconcile(units);
        ValidateSynthesis(synthesis);
        ResultStore.Write(Path.Combine(root, "synthesis-" + hash[..24] + ".json"), synthesis);
        var checks = new List<EventUnderstandingCheck>();
        if (synthesis.Questions.Length > 0)
        {
            progress?.Report($"События: проверка {synthesis.Questions.Length} существенных вопросов по оригиналу.");
            await Verify(synthesis.Questions);
        }
        token.ThrowIfCancellationRequested();
        var result = new EventUnderstandingReport(EventUnderstandingProtocol.Policy, hash, true, synthesis.Summary,
            synthesis.Conclusions, synthesis.Questions, checks.ToArray(), covered);
        ResultStore.Write(resultPath, result); ResultStore.Write(Path.Combine(root, "result.json"), result);
        return result;

        async Task<EventUnderstandingSynthesis> Reconcile(Unit[] spans)
        {
            progress?.Report("События: согласование частей по уровням контекста; исходные наблюдения сохранены.");
            string directory = Path.Combine(root, "hierarchy", hash);
            var leaves = spans.Select(u => new ContextHierarchy.Node(u.Id, Serialize(SynthesisInput([u])), u.Works)).ToArray();
            foreach (var leaf in leaves) ResultStore.Write(Path.Combine(directory, leaf.Id + ".json"), leaf);
            string Render(ContextHierarchy.Node[] nodes, bool final) => Serialize(new {
                book = new { title = book.Title, author = book.Author }, partial = !final,
                items = nodes.Select(n => new { id = n.Id, fragment = n.Id.StartsWith('f'), material = n.Payload }) });
            var final = await ContextHierarchy.Run(leaves, await InputLimit(EventUnderstandingProtocol.Merge), Render,
                input => llm.CountAsync(EventUnderstandingProtocol.Merge, input, token), async (children, input, complete) => {
                    var reply = Parse<EventUnderstandingSynthesis>(await Request(EventUnderstandingProtocol.Merge, input));
                    ValidateSynthesis(reply);
                    var node = new ContextHierarchy.Node("m" + ResultStore.Hash(input)[..24], Serialize(reply),
                        children.SelectMany(n => n.Sources).Distinct().ToArray());
                    // Full provenance stays on disk, never grows the next model request.
                    ResultStore.Write(Path.Combine(directory, node.Id + ".json"), new { Node = node, Children = children, Complete = complete });
                    return node;
                }, token);
            if (!final.Sources.ToHashSet().SetEquals(covered)) throw new InvalidDataException("Иерархическое согласование потеряло покрытие книги.");
            return Parse<EventUnderstandingSynthesis>(final.Payload);
        }

        async Task Verify(EventUnderstandingQuestion[] questions)
        {
            token.ThrowIfCancellationRequested();
            int verifyLimit = await InputLimit(EventUnderstandingProtocol.Verify);
            var passages = Passages(questions);
            var ids = questions.SelectMany(q => q.EventIds).ToHashSet();
            string input = Serialize(new { interpretation = new { summary = synthesis.Summary, conclusions = synthesis.Conclusions }, questions,
                events = graph.Events.Where(e => ids.Contains(e.Id)).Select(Card),
                passages = passages.Select(p => new { sentence = p.Sentence, paragraph = p.Paragraph, text = p.Text, excerpt = p.Excerpt }) });
            if (await llm.CountAsync(EventUnderstandingProtocol.Verify, input, token) > verifyLimit)
            {
                if (questions.Length > 1) { int half = questions.Length / 2; await Verify(questions[..half]); await Verify(questions[half..]); return; }
                checks.Add(new(questions[0].Id, "uncertain", "Не удалось проверить вопрос в доступном контексте; исходные материалы сохранены.",
                    "Не использовать ни одну альтернативу как установленный факт: " + questions[0].Consequence, []));
                return;
            }
            var answer = Parse<EventUnderstandingVerification>(await Request(EventUnderstandingProtocol.Verify, input));
            ValidateChecks(answer.Checks, questions, passages); checks.AddRange(answer.Checks);
        }
        Passage[] Passages(EventUnderstandingQuestion[] questions)
        {
            // Prefer the model's explicit addresses; add both early and late evidence for each referenced occurrence.
            var wanted = questions.SelectMany(q => q.Sentences.Concat(q.EventIds.SelectMany(id =>
            {
                var all = EventEvidence.All(events[id]).Select(c => c.SentenceNumber).Distinct().ToArray();
                return all.Length <= 4 ? all : all.Take(2).Concat(all.TakeLast(2));
            }))).Distinct().ToArray();
            var expanded = wanted.SelectMany(n =>
            {
                var s = index.Sentences[n - 1];
                return index.Sentences.Where(x => Math.Abs(x.Number - n) <= 1 && x.ParagraphNumber == s.ParagraphNumber).Select(x => x.Number);
            }).Distinct().Order();
            return expanded.Select(n => { var s = index.Sentences[n - 1]; string text = book.Text[s.Start..s.End];
                return new Passage(n, s.ParagraphNumber, Cut(text, 2400), text.Length > 2400); }).ToArray();
        }
        void ValidateSynthesis(EventUnderstandingSynthesis value)
        {
            if (string.IsNullOrWhiteSpace(value.Summary) || value.Conclusions == null || value.Questions == null)
                throw new InvalidDataException("Некорректная общая картина книги. Ответ сохранён.");
            var conclusionIds = new HashSet<string>(); var questionIds = new HashSet<string>();
            foreach (var c in value.Conclusions)
                if (c == null || string.IsNullOrWhiteSpace(c.Id) || !conclusionIds.Add(c.Id) || !Kinds.Contains(c.Kind) || string.IsNullOrWhiteSpace(c.Claim) ||
                    c.EventIds == null || c.EventIds.Any(id => !events.ContainsKey(id)))
                    throw new InvalidDataException("Вывод общей картины содержит неизвестные ссылки или пустое утверждение.");
            foreach (var q in value.Questions)
                if (q == null || string.IsNullOrWhiteSpace(q.Id) || !questionIds.Add(q.Id) || !Kinds.Contains(q.Kind) || string.IsNullOrWhiteSpace(q.Question) ||
                    string.IsNullOrWhiteSpace(q.AlternativeA) || string.IsNullOrWhiteSpace(q.AlternativeB) || Equivalent(q.AlternativeA, q.AlternativeB) ||
                    string.IsNullOrWhiteSpace(q.Consequence) || q.EventIds == null || q.EventIds.Any(id => !events.ContainsKey(id)) ||
                    q.Sentences == null || q.Sentences.Any(n => n < 1 || n > index.Sentences.Length || !knownAddresses.Contains(n)) || q.EventIds.Length + q.Sentences.Length == 0)
                    throw new InvalidDataException("Проверка не обоснована существенной развилкой и адресами оригинала. Автоматического запроса не будет.");
        }
        void ValidateChecks(EventUnderstandingCheck[] values, EventUnderstandingQuestion[] questions, Passage[] passages)
        {
            var allowed = passages.Select(p => p.Sentence).ToHashSet();
            if (values == null || values.Any(c => c == null) || !values.Select(c => c.QuestionId).Order().SequenceEqual(questions.Select(q => q.Id).Order()) ||
                values.Any(c => c.Status is not ("resolved" or "uncertain") || string.IsNullOrWhiteSpace(c.Answer) || string.IsNullOrWhiteSpace(c.EffectOnInterpretation) ||
                    c.Evidence == null || c.Evidence.Any(n => !allowed.Contains(n)) || c.Status == "resolved" && c.Evidence.Length == 0))
                throw new InvalidDataException("Ответ на существенный вопрос не подтверждён предъявленным оригиналом. Ответ сохранён, автоматического повтора нет.");
        }
        void ValidateCoverage()
        {
            if (graph.Completed != plan.Count || graph.Total != plan.Count || graph.BookId != index.BookId || graph.ChunkHash != KinshipAnalysis.ChunkHash(chunks) ||
                plan.Count == 0 || plan.Any(w => w.Lines == null || w.Lines.Length == 0) || plan.Select(w => w.Key).Distinct().Count() != plan.Count)
                throw new InvalidDataException("Общая картина требует завершённого чтения всех частей этой книги.");
            var lines = plan.SelectMany(w => w.Lines).ToArray();
            if (lines.Any(l => l.Sentence < 1 || l.Sentence > index.Sentences.Length || l.Start < 0 || l.End > book.Text.Length || l.End <= l.Start || l.Text != book.Text[l.Start..l.End]))
                throw new InvalidDataException("Адреса плана не соответствуют оригиналу книги.");
            var bySentence = lines.ToLookup(l => l.Sentence);
            foreach (var s in index.Sentences)
            {
                int end = s.Start;
                foreach (var line in bySentence[s.Number].OrderBy(l => l.Start))
                {
                    if (line.Start != end || line.End > s.End) throw new InvalidDataException("План общей картины пропустил или повторил часть предложения.");
                    end = line.End;
                }
                if (end != s.End) throw new InvalidDataException("Общая картина не охватывает книгу до конца.");
            }
        }
        async Task<string> Request(string system, string input)
        {
            token.ThrowIfCancellationRequested();
            // A checkout's LF/CRLF conversion does not change the request's meaning.
            // Keep partially completed reviews reusable across rebuilds as well.
            string key = ResultStore.Hash(system.Replace("\r\n", "\n") + "\n" + input), prefix = Path.Combine(root, "requests", key);
            return await RequestExecutor.Execute(new(system.Split('\n')[0],system,input,prefix),llm,token);
        }
    }
    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
    private static T Parse<T>(string raw) => JsonSerializer.Deserialize<T>(raw, Json) ?? throw new JsonException("Пустой ответ общей картины.");
    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    private static bool Equivalent(string a, string b) => new string(a.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()) ==
        new string(b.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
