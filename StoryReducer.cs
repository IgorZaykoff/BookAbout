using System.Text.Json;
using System.Text.RegularExpressions;
namespace BookForm;

public sealed record StoryBinding(string Work, string LocalId, string PersonId);
public static class StoryReducer
{
    public static KinshipGraph Apply(KinshipGraph graph, StoryDelta delta, StoryWork work, BookDocument book, IReadOnlyList<TextChunk> chunks, KinshipDictionary dictionary)
    {
        var admitted=StoryFactSafety.Admit(graph,delta,work,dictionary);
        delta=admitted.Delta;
        var verdicts=(work.FactVerdicts??[]).ToDictionary(v=>v.Id);
        graph=graph with{SafetyVersion=StoryFactSafety.Version,FactIssues=admitted.Issues.Concat(graph.FactIssues).DistinctBy(f=>f.Id)
            .Select(f=>verdicts.TryGetValue(f.Id,out var v)?f with{Verdict=v.Verdict,ReviewReason=v.Reason}:f).ToArray()};
        var sources = (graph.SourceCharacters.Length > 0 ? graph.SourceCharacters : graph.Characters).ToDictionary(c => c.Id);
        var redirects = graph.Redirects.ToDictionary(r => r.SourceId, r => r.CanonicalId);
        string Canon(string id) { var seen = new HashSet<string>(); while (redirects.TryGetValue(id, out var target) && seen.Add(id)) id = target; return id; }
        var bindings = graph.Bindings.ToList(); var aliases = graph.AliasFacts.ToList(); var decisions = graph.IdentityDecisions.ToList(); var warnings = graph.Warnings.ToHashSet();
        var map = new Dictionary<string, string>();
        string? Resolve(string? key) { if (key == null) return null; if (map.TryGetValue(key, out var id)) return id; if (sources.ContainsKey(key)) return key; return bindings.FirstOrDefault(b => b.Work == work.Key && b.LocalId == key)?.PersonId is { } bound&&sources.ContainsKey(bound) ? bound : null; }
        var current = work.Lines.Select(l => l.Sentence).ToHashSet(); var index = TextIndex.For(book);
        void Warn(string text) => warnings.Add($"Чанк {work.Chunk}: {text}");
        KinshipCitation[] Cites(int[]? numbers, string kind)
        {
            var citations = new List<KinshipCitation>();
            foreach (int n in (numbers ?? []).Distinct())
            {
                var lines = work.Lines.Concat(work.Context).Where(l => l.Sentence == n).DistinctBy(l => (l.Start, l.End)).ToArray();
                if (lines.Length == 0 || n < 1 || n > index.Sentences.Length) { Warn($"ссылка на предложение {n} вне переданного текста; запись сохранена в исходном ответе."); continue; }
                foreach (var line in lines)
                {
                    var sentence = index.Sentences[n - 1]; int chunk = chunks.FirstOrDefault(c => line.Start >= c.Start && line.End <= c.End)?.Number ?? work.Chunk;
                    string quote = book.Text[line.Start..line.End];
                    citations.Add(new(index.BookId, chunk, line.Paragraph, n, sentence.NumberInParagraph, line.Start, line.End, quote, kind) { CheckStatus = "source", CheckNote = "Предложение оригинала выбрано моделью; текст получен из книги без перефразирования.", SourceSentence = book.Text[sentence.Start..sentence.End], MatchedText = quote });
                }
            }
            return citations.ToArray();
        }
        foreach (var item in delta.Characters ?? [])
        {
            if (item == null || item.Kind != "person" || string.IsNullOrWhiteSpace(item.Id)) continue;
            var mentions = Cites(item.Mentions, "identity"); string? id = Resolve(item.Id);
            if (id == null)
            {
                if (!mentions.Any(c => current.Contains(c.SentenceNumber)) || string.IsNullOrWhiteSpace(item.Name))
                {
                    Warn($"непринятый новый ID {item.Id}: нужны имя и упоминание текущего текста."); continue;
                }
                // Allocation is independent of response completion order and rejected facts.
                // Legacy replay reserves its original IDs, preventing shifted historical references.
                var binding=bindings.FirstOrDefault(b=>b.Work==work.Key&&b.LocalId==item.Id);
                id=binding?.PersonId??"p"+ResultStore.Hash(work.Key+"|"+item.Id)[..16];
                if(sources.ContainsKey(id))throw new InvalidDataException("Конфликт постоянных ID при применении наблюдения.");
                sources[id] = new(id, item.Name, item.Gender ?? "unknown", []);
                if(binding==null)bindings.Add(new(work.Key, item.Id, id));
            }
            map[item.Id] = id; var old = sources[id];
            var names = old.Aliases.Append(old.Name).Append(item.Name ?? old.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var roles = old.Roles;
            if (mentions.Any(c => current.Contains(c.SentenceNumber)) && item.Role is "central" or "supporting" or "incidental" or "narrator")
                roles = roles.Append(new(work.Chunk, item.Role, item.Reason ?? "")).Distinct().ToArray();
            sources[id] = old with
            {
                // The display name is not an unchecked alias channel.
                Aliases = old.Aliases,
                Gender = item.Gender is "male" or "female" ? item.Gender : old.Gender,
                Description = string.IsNullOrWhiteSpace(item.Description) ? old.Description : item.Description,
                Mentions = old.Mentions.Concat(mentions).DistinctBy(c => (c.Start, c.End, c.Kind)).OrderBy(c => c.Start).ToArray(),
                Roles = roles
            };
            foreach (var alias in item.Aliases ?? [])
            {
                if (alias == null || string.IsNullOrWhiteSpace(alias.Text)) continue;
                var evidence = Cites(alias.Evidence, "alias"); if (evidence.Length == 0) { Warn($"alias «{alias.Text}» не имеет адреса основания."); continue; }
                string kind = alias.Kind ?? "name", scope = alias.Scope ?? "";
                bool exists = aliases.Any(a => a.CharacterId == id && string.Equals(a.Text, alias.Text, StringComparison.OrdinalIgnoreCase) && a.Kind == kind && a.Scope == scope);
                if (!exists) aliases.Add(new("a" + ResultStore.Hash($"{id}|{alias.Text}|{kind}|{scope}")[..12], id, alias.Text, kind, scope, "explicit", item.Reason ?? "", evidence, work.Chunk, work.Chunk));
            }
        }
        foreach (var item in delta.Identities ?? [])
        {
            if (item == null) continue; string? a = Resolve(item.Left), b = Resolve(item.Right); var evidence = Cites(item.Evidence, "alias");
            if (a == null || b == null) { Warn($"отождествление содержит неизвестный ID {item.Left}/{item.Right}; новый герой не создан."); continue; }
            a = Canon(a); b = Canon(b);
            if (a == b)
            {
                if (item.Decision == "different")
                {
                    string conflictId = "i" + ResultStore.Hash($"{item.Left}|{item.Right}|{work.Key}|different")[..12];
                    if (!decisions.Any(d => d.Id == conflictId)) decisions.Add(new(conflictId, item.Left, item.Right, "different", item.Reason ?? "", evidence, work.Chunk, work.Chunk) { Outcome = "conflict", LeftSupplied = item.Left, RightSupplied = item.Right });
                    Warn("Новое свидетельство различает ранее объединённых персонажей: требуется пересмотр; основание сохранено.");
                }
                continue;
            }
            string decision = item.Decision ?? "uncertain"; string outcome = decision == "different" ? "different" : "uncertain";
            if (evidence.Length == 0) outcome = "missing-evidence";
            else if (decision == "same")
            {
                bool conflict = decisions.Any(d => d.Decision == "different" && ((Canon(d.LeftId) == a && Canon(d.RightId) == b) || (Canon(d.LeftId) == b && Canon(d.RightId) == a)));
                if (conflict) outcome = "conflict";
                else { string keep = string.CompareOrdinal(a, b) <= 0 ? a : b, merge = keep == a ? b : a; redirects[merge] = keep; outcome = "merged"; }
            }
            string pair = string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
            string key = "i" + ResultStore.Hash($"{pair}|{decision}|{work.Key}|{item.Reason}")[..12];
            if (!decisions.Any(d => d.Id == key)) decisions.Add(new(key, a, b, decision, item.Reason ?? "", evidence, work.Chunk, work.Chunk) { Outcome = outcome, LeftSupplied = item.Left, RightSupplied = item.Right });
        }
        var relations = (graph.SourceRelations.Length > 0 ? graph.SourceRelations : graph.Relations).ToList();
        foreach (var item in delta.Relations ?? [])
        {
            if (item == null) continue; string? a = Resolve(item.Subject), b = Resolve(item.Object);
            if (a == null || b == null) { Warn($"отношение содержит неизвестный ID {item.Subject}/{item.Object}; новый герой не создан."); continue; }
            if (!dictionary.Terms.TryGetValue(item.TermId ?? "", out var term)) { Warn($"неизвестный термин {item.TermId}; исходное наблюдение сохранено."); continue; }
            var evidence = Cites(item.Evidence, "relation"); if (!evidence.Any(c => current.Contains(c.SentenceNumber))) { Warn("отношение без основания в текущем тексте оставлено в архиве наблюдений."); continue; }
            if (term.Symmetric && string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
            relations.Add(new("", a, b, term.Id, term.Term, item.Certainty ?? "ambiguous", item.Reason ?? "", item.Time ?? "", evidence, term.Category, term.Symmetric));
        }
        var people = sources.Values.GroupBy(c => Canon(c.Id)).Select(g =>
        {
            var first = sources[g.Key]; return first with
            {
                Aliases = g.SelectMany(p => p.Aliases.Append(p.Name)).Concat(aliases.Where(a => Canon(a.CharacterId) == g.Key).Select(a => a.Text)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Description = string.IsNullOrWhiteSpace(first.Description) ? g.Select(p => p.Description).FirstOrDefault(d => d.Length > 0) ?? "" : first.Description,
                Mentions = g.SelectMany(c => c.Mentions).DistinctBy(c => (c.Start, c.End, c.Kind)).OrderBy(c => c.Start).ToArray(),
                Roles = g.SelectMany(c => c.Roles).Distinct().ToArray()
            };
        }).ToArray();
        var canonicalRelations = KinshipAnalysis.MergeRelations(relations.Select(r =>
        {
            string a = Canon(r.SubjectId), b = Canon(r.ObjectId); if (r.Symmetric && string.CompareOrdinal(a, b) > 0) (a, b) = (b, a); return r with { SubjectId = a, ObjectId = b };
        }).Where(r=>r.SubjectId!=r.ObjectId));
        var importance = people.Select(c => new CharacterImportance(c.Id, c.Roles.Any(r => r.Role is "central" or "narrator") ? "main" : c.Roles.Any(r => r.Role == "supporting") ? "supporting" : "incidental",
         c.Roles.LastOrDefault(r => r.Role is "central" or "narrator")?.Reason ?? c.Roles.LastOrDefault()?.Reason ?? "", c.Mentions.Select(m => m.ChunkNumber).Distinct().Count(), c.Mentions.Select(m => m.SentenceNumber).Distinct().Count())).ToArray();
        return graph with
        {
            Characters = people,
            SourceCharacters = sources.Values.ToArray(),
            Relations = canonicalRelations,
            SourceRelations = KinshipAnalysis.MergeRelations(relations),
            AliasFacts = aliases.ToArray(),
            IdentityDecisions = decisions.ToArray(),
            Redirects = redirects.Keys.Select(id => new CharacterRedirect(id, Canon(id), decisions.Where(d => d.Outcome == "merged" && (d.LeftId == id || d.RightId == id)).Select(d => d.Id).ToArray())).ToArray(),
            Bindings = bindings.ToArray(),
            Warnings = warnings.ToArray(),
            Importance = importance,
            ImportanceFinal = false
        };
    }
}
