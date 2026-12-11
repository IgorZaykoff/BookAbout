using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace BookForm;

public sealed record StoryImportanceDeferred(string[] CharacterIds, string Reason);
public sealed record StoryImportanceProgress(string Fingerprint, CharacterImportance[] Accepted,
    string[] Pending, StoryImportanceDeferred[] Deferred, DateTime UpdatedUtc);

/// <summary>
/// Global narrative importance assessed from bounded cards and participation aggregates.
/// Every character is assessed; no top-N quota or quotation archive enters the request.
/// </summary>
public static class StoryImportance
{
    private const string WarningPrefix = "Итоговая оценка основных героев отложена:";
    private const string AssessmentVersion = "story-importance-v1";
    private static readonly JsonSerializerOptions PromptJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions ModelJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> Statuses = new(["main", "supporting", "incidental", "uncertain"], StringComparer.Ordinal);

    public static async Task<KinshipGraph> Assess(KinshipGraph graph, int totalChunks, string folder,
        Func<string, string, string, Func<string, bool>?, Task<string>> request, CancellationToken token, IProgress<ProcessingProgress>? measured = null,int parallelism=1)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(folder);
        var people = graph.Characters.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var registry = ((StoryRegistryEntry[])StoryMemory.Registry(graph)).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var links = new Dictionary<string, List<KinshipRelation>>(StringComparer.Ordinal);
        foreach (var relation in graph.Relations)
            foreach (string id in new[] { relation.SubjectId, relation.ObjectId }.Distinct(StringComparer.Ordinal))
            {
                if (!links.TryGetValue(id, out var list)) links[id] = list = [];
                list.Add(relation);
            }
        int Scenes(KinshipCharacter p) => p.Mentions.Select(m => m.ChunkNumber).Concat(p.Roles.Select(r => r.Chunk))
            .Where(n => n > 0).Distinct().Count();
        int Sentences(KinshipCharacter p) => p.Mentions.Select(m => m.SentenceNumber).Where(n => n > 0).Distinct().Count();

        // Full register/role facts affect the fingerprint even if a prompt card shows only selected
        // short descriptors. A changed book, identity merge, model or accumulated role invalidates
        // old classifications; the former progress file is archived, never silently reused.
        string fingerprint = ResultStore.Hash(JsonSerializer.Serialize(new
        {
            AssessmentVersion,
            StoryProtocol.ImportanceInstructions,
            graph.BookId,
            graph.Version,
            graph.DictionaryHash,
            graph.Provider,
            graph.Model,
            graph.ChunkHash,
            totalChunks,
            graph.CompletedUnits,
            graph.TotalUnits,
            registry = registry.Values.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new
            {
                p.Id,
                p.Name,
                p.Gender,
                p.Description,
                aliases = p.Aliases.OrderBy(a => a.Text, StringComparer.Ordinal).ThenBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.Scope, StringComparer.Ordinal),
                roles = people[p.Id].Roles.Distinct().OrderBy(r => r.Chunk).ThenBy(r => r.Role, StringComparer.Ordinal).ThenBy(r => r.Reason, StringComparer.Ordinal),
                scenes = people[p.Id].Mentions.Select(m => m.ChunkNumber).Distinct().Order(),
                sentences = people[p.Id].Mentions.Select(m => m.SentenceNumber).Distinct().Order()
            }),
            relationships = graph.Relations.Select(r => new { r.SubjectId, r.ObjectId, r.TermId, r.Status, r.NarrativeTime })
                .Distinct().OrderBy(r => r.SubjectId, StringComparer.Ordinal).ThenBy(r => r.ObjectId, StringComparer.Ordinal)
                .ThenBy(r => r.TermId, StringComparer.Ordinal).ThenBy(r => r.Status, StringComparer.Ordinal).ThenBy(r => r.NarrativeTime, StringComparer.Ordinal)
        }, PromptJson));

        string progressPath = Path.Combine(folder, "importance-progress.json");
        var accepted = new System.Collections.Concurrent.ConcurrentDictionary<string, CharacterImportance>(StringComparer.Ordinal);
        if (File.Exists(progressPath))
        {
            var saved = ResultStore.Read<StoryImportanceProgress>(progressPath);
            if (saved.Fingerprint == fingerprint)
            {
                foreach (var item in saved.Accepted)
                    if (people.ContainsKey(item.CharacterId) && Statuses.Contains(item.Status) && !string.IsNullOrWhiteSpace(item.Reason))
                        accepted[item.CharacterId] = item;
            }
            else
            {
                string archive = Path.Combine(folder, "importance-history", ResultStore.Hash(ResultStore.ReadText(progressPath)) + ".json");
                if (!File.Exists(archive)) ResultStore.Text(archive, ResultStore.ReadText(progressPath));
            }
        }
        var deferred = new System.Collections.Concurrent.ConcurrentBag<StoryImportanceDeferred>();object saveGate=new();
        void Save() {lock(saveGate){
            var snapshot=accepted.ToArray();var ids=snapshot.Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
            measured?.Report(new("Определение основных героев", snapshot.Length, people.Count));
            ResultStore.Write(progressPath, new StoryImportanceProgress(fingerprint,
            snapshot.Select(p=>p.Value).OrderBy(p => p.CharacterId, StringComparer.Ordinal).ToArray(),
            people.Keys.Where(id => !ids.Contains(id)).Order(StringComparer.Ordinal).ToArray(),
            deferred.ToArray(), DateTime.UtcNow));
        }}

        object Summary(KinshipCharacter person)
        {
            var entry = registry[person.Id];
            var relations = links.GetValueOrDefault(person.Id, []);
            string[] connections = relations.OrderBy(r => r.Status == "explicit" ? 0 : 1)
                .DistinctBy(r => (r.SubjectId, r.ObjectId, r.TermId, r.Status, r.NarrativeTime)).Take(6)
                .Select(r => $"{r.SubjectId} {Short(people.GetValueOrDefault(r.SubjectId)?.Name ?? r.SubjectId, 80)} " +
                    $"{Short(r.TermId, 80)} {(r.Symmetric ? "↔" : "→")} {r.ObjectId} {Short(people.GetValueOrDefault(r.ObjectId)?.Name ?? r.ObjectId, 80)} " +
                    $"[{r.Status}{(string.IsNullOrWhiteSpace(r.NarrativeTime) ? "" : "; " + Short(r.NarrativeTime, 50))}]").ToArray();
            var card = new StoryCard(person.Id, Short(person.Name, 160), Short(person.Gender, 20), Short(person.Description, 300),
                entry.Aliases.Where(a => !string.Equals(a.Text, person.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(a => a.Kind is "name" or "nickname" or "surname" or "patronymic" ? 0 : 1).Take(10)
                    .Select(a => Short(a.Text, 120) + (a.Kind is "name" or "nickname" or "surname" or "patronymic" ? "" : " [" + Short(a.Scope, 80) + "]")).ToArray(), connections);
            var observedChunks = person.Mentions.Select(m => m.ChunkNumber).Concat(person.Roles.Select(r => r.Chunk)).Where(n => n > 0).ToArray();
            return new
            {
                card,
                scenes = Scenes(person),
                sentences = Sentences(person),
                firstChunk = observedChunks.DefaultIfEmpty(0).Min(),
                lastChunk = observedChunks.DefaultIfEmpty(0).Max(),
                roles = person.Roles.GroupBy(r => r.Role, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Take(4)
                    .Select(g => new
                    {
                        role = Short(g.Key, 40),
                        scenes = g.Select(r => r.Chunk).Distinct().Count(),
                        reasons = g.OrderBy(r => r.Chunk).Take(1).Concat(g.OrderByDescending(r => r.Chunk).Take(1))
                            .Select(r => Short(r.Reason, 180)).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToArray()
                    }),
                relationshipTypes = relations.Select(r => Short(r.TermId, 80)).Distinct().Order(StringComparer.Ordinal).Take(8),
                relationshipPartners = relations.Select(r => r.SubjectId == person.Id ? r.ObjectId : r.SubjectId).Distinct().Count()
            };
        }

        CharacterImportance[] Choices(string raw, HashSet<string> expected)
        {
            ImportanceReply? reply;
            try { reply = JsonSerializer.Deserialize<ImportanceReply>(raw, ModelJson); }
            catch (JsonException) { return []; }
            var choices = (reply?.Importance ?? []).Where(c => c != null && expected.Contains(c.Id ?? "") &&
                Statuses.Contains((c.Status ?? "").ToLowerInvariant()) && !string.IsNullOrWhiteSpace(c.Reason));
            return choices.GroupBy(c => c.Id, StringComparer.Ordinal)
                // Conflicting duplicate decisions for a person do not overwrite a valid result.
                .Where(g => g.Select(c => c.Status.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() == 1)
                .Select(g =>
                {
                    var choice = g.First(); var person = people[choice.Id];
                    return new CharacterImportance(choice.Id, choice.Status.ToLowerInvariant(), choice.Reason, Scenes(person), Sentences(person));
                }).ToArray();
        }

        void Defer(string[] ids, string reason)
        {
            deferred.Add(new(ids, AppLog.Redact(reason)));
            Save();
        }

        async Task Batch(string[] initial)
        {
            var remaining = initial.Where(id => !accepted.ContainsKey(id)).ToArray();
            while (remaining.Length > 0)
            {
                token.ThrowIfCancellationRequested();
                var expected = remaining.ToHashSet(StringComparer.Ordinal);
                string input = JsonSerializer.Serialize(new
                {
                    workComplete = graph.CompletedUnits == graph.TotalUnits,
                    totalChunks,
                    totalCharacters = people.Count,
                    requestedIds = remaining,
                    selection = "Assess exactly requestedIds, one entry per ID, including incidental and uncertain characters. Related people mentioned inside cards are context only; never return their IDs unless requested. This is a batch, not a ranking cutoff. Do not impose a fixed quota of main characters.",
                    characters = remaining.Select(id => Summary(people[id]))
                }, PromptJson);
                string stage = "importance-" + fingerprint[..12] + "-" + ResultStore.Hash(string.Join('\n', remaining))[..12];
                string raw;
                try
                {
                    raw = await request(stage, StoryProtocol.ImportanceInstructions, input, answer => Choices(answer, expected).Length > 0);
                }
                catch (StoryBudgetException ex)
                {
                    if (remaining.Length == 1) { Defer(remaining, "Одна карточка не помещается в бюджет: " + ex.Message); return; }
                    int half = remaining.Length / 2;
                    await Batch(remaining[..half]); await Batch(remaining[half..]); return;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException || ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    Defer(remaining, ex.Message); return;
                }
                var fresh = Choices(raw, expected);
                if (fresh.Length == 0) { Defer(remaining, "Ответ не содержит новых непротиворечивых оценок запрошенных ID."); return; }
                foreach (var choice in fresh) accepted[choice.CharacterId] = choice;
                // Durably preserve each productive partial reply before asking only for its remainder.
                Save();
                remaining = remaining.Where(id => !accepted.ContainsKey(id)).ToArray();
            }
        }

        Save();
        // Narrative-role observations are useful ordering, not admission criteria: every ID is included.
        var order = people.Values.OrderByDescending(p => p.Roles.Count(r => r.Role is "central" or "narrator"))
            .ThenByDescending(Scenes).ThenBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => p.Id).Where(id => !accepted.ContainsKey(id)).ToArray();
        await ParallelWork.Map(order.Chunk(32).ToArray(),Math.Max(1,parallelism),async batch=>{await Batch(batch);return true;},token);
        token.ThrowIfCancellationRequested();
        Save();
        var prior = graph.Importance.GroupBy(p => p.CharacterId).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var result = people.Values.Select(p => accepted.GetValueOrDefault(p.Id) ?? prior.GetValueOrDefault(p.Id) ??
            new CharacterImportance(p.Id, "uncertain", "Итоговая оценка ещё не получена.", Scenes(p), Sentences(p))).ToArray();
        bool complete = accepted.Count == people.Count && graph.CompletedUnits == graph.TotalUnits;
        var warnings = graph.Warnings.Where(w => !w.StartsWith(WarningPrefix, StringComparison.Ordinal)).ToList();
        if (accepted.Count < people.Count) warnings.Add($"{WarningPrefix} ожидают {people.Count - accepted.Count} из {people.Count} персонажей. " +
            "Принятые оценки сохранены; продолжение запросит только оставшихся.");
        return graph with { Importance = result, ImportanceFinal = complete, Warnings = warnings.ToArray() };
    }

    private static string Short(string? value, int length)
    {
        string text = value ?? "";
        return text.Length <= length ? text : string.Concat(text.EnumerateRunes().Take(length).Select(r => r.ToString())) + "…";
    }
}
