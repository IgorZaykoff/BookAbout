using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BookForm;

public sealed record StoryCard(string Id, string Name, string Gender, string Description,
    string[] Aliases, string[] Connections);

public sealed record StoryRegistryAlias(string Text, string Kind, string Scope);
public sealed record StoryRegistryEntry(string Id, string Name, string Gender, string Description,
    StoryRegistryAlias[] Aliases, int LastSeenChunk, int SceneCount, string[] NarrativeRoles);

/// <summary>
/// Read-only retrieval from the complete character registry. A match is a candidate, never an
/// identity decision. Historical quotes, raw answers and decision journals are not prompt memory.
/// </summary>
public static class StoryMemory
{
    private const int CardAliases = 12;
    private const int CardConnections = 4;
    private static readonly Regex WordPattern = new(@"[\p{L}\p{M}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Bounded prompt view. Named matches, including a returning character last seen long ago,
    /// rank before unmatched recent characters. Call RankedCandidates to inspect overflow.
    /// </summary>
    public static StoryCard[] Candidates(KinshipGraph graph, string text, int chunkNumber, int maxCards = 48) =>
        RankedCandidates(graph, text, chunkNumber).Take(Math.Max(0, maxCards)).ToArray();

    /// <summary>
    /// Complete ordered retrieval result, allowing the caller to batch an unusually large cast
    /// instead of silently losing candidates at the prompt limit. Unmatched incidental people
    /// remain in Registry and are searchable by Find; they are not copied into each request.
    /// </summary>
    public static StoryCard[] RankedCandidates(KinshipGraph graph, string text, int chunkNumber)
    {
        var index = new RegistryIndex(graph);
        var query = new Query(text);
        var scored = index.People.Values.Select(p => new Ranked(p, Match(p, query),
            Recent(p, chunkNumber), p.Roles.Count(r => r is "central" or "narrator"))).ToArray();
        var named = scored.Where(r => r.Match.Named && r.Match.Score >= 750)
            .Select(r => r.Person.Character.Id).ToHashSet(StringComparer.Ordinal);
        var ranked = scored
            .Where(r => r.Match.Score > 0 || r.Recent > 0 || r.Central > 0 || index.RelatedTo(r.Person.Character.Id, named))
            .OrderByDescending(r => r.Match.Named ? 1 : 0)
            .ThenByDescending(r => r.Match.Score + r.Recent + Math.Min(r.Central, 3) * 15 +
                (index.RelatedTo(r.Person.Character.Id, named) ? 200 : 0))
            .ThenByDescending(r => r.Person.LastSeen)
            .ThenBy(r => r.Person.Character.Id, StringComparer.Ordinal)
            .ToArray();
        return ranked.Select(r => index.Card(r.Person, r.Match.Aliases)).ToArray();
    }

    /// <summary>
    /// Search the entire registry after a new local designation is extracted. Same-name people
    /// remain separate results. Inflection-like prefix matches improve recall only: they never
    /// authorize merging, and contextual aliases remain explicitly labelled in the card.
    /// </summary>
    public static StoryCard[] Find(KinshipGraph graph, IEnumerable<string> designations, int limit = 8) =>
        FindAll(graph, designations).Take(Math.Max(0, limit)).ToArray();

    internal static StoryCard[] ReviewCards(KinshipGraph graph, IEnumerable<string> ids)
    {
        var index = new RegistryIndex(graph);
        var sources = graph.SourceCharacters.ToDictionary(character => character.Id, StringComparer.Ordinal);
        return ids.Distinct(StringComparer.Ordinal).Select(id =>
        {
            if (index.People.TryGetValue(id, out var person)) return index.Card(person, []);
            if (!sources.TryGetValue(id, out var source))
                throw new InvalidDataException($"Для проверки псевдонимов отсутствует запись персонажа {id}.");

            // Queued reviews retain the original IDs even after the display graph merges them.
            var aliases = graph.AliasFacts.Where(fact => fact.CharacterId == id && fact.Certainty == "explicit")
                .Select(fact => MakeAlias(fact.Text, fact.Kind, fact.Scope)).ToList();
            foreach (var text in source.Aliases)
                if (!aliases.Any(alias => Normalize(alias.Text) == Normalize(text)))
                    aliases.Add(MakeAlias(text, StartsWithUppercase(text) ? "name" : "designation", ""));
            return index.Card(source, aliases, []);
        }).ToArray();
    }

    public static StoryCard[] FindAll(KinshipGraph graph, IEnumerable<string> designations)
    {
        var queries = designations.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => new Query(s)).ToArray();
        if (queries.Length == 0) return [];
        var index = new RegistryIndex(graph);
        return index.People.Values.Select(p => new
        {
            Person = p,
            Match = queries.Select(q => Match(p, q)).OrderByDescending(m => m.Named).ThenByDescending(m => m.Score).First()
        })
            .Where(r => r.Match.Score > 0)
            .OrderByDescending(r => r.Match.Named)
            .ThenByDescending(r => r.Match.Score)
            .ThenByDescending(r => r.Person.LastSeen)
            .ThenBy(r => r.Person.Character.Id, StringComparer.Ordinal)
            .Select(r => index.Card(r.Person, r.Match.Aliases)).ToArray();
    }

    /// <summary>Complete compact persistence view, without evidence or an alias count cutoff.</summary>
    public static object Registry(KinshipGraph graph)
    {
        var index = new RegistryIndex(graph);
        return index.People.Values.OrderBy(p => p.Character.Id, StringComparer.Ordinal).Select(p =>
            new StoryRegistryEntry(p.Character.Id, p.Character.Name, p.Character.Gender, p.Character.Description,
                p.Aliases.Select(a => new StoryRegistryAlias(a.Text, a.Kind, a.Scope)).ToArray(),
                p.LastSeen, p.SceneCount, p.Roles)).ToArray();
    }

    private sealed record Alias(string Text, string Kind, string Scope, string[] Words, bool Named);
    private sealed record Person(KinshipCharacter Character, Alias[] Aliases, int LastSeen, int SceneCount, string[] Roles);
    private sealed record MatchResult(int Score, bool Named, Alias[] Aliases);
    private sealed record Ranked(Person Person, MatchResult Match, int Recent, int Central);

    private sealed class RegistryIndex
    {
        public Dictionary<string, Person> People { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<KinshipRelation>> connections = new(StringComparer.Ordinal);

        public RegistryIndex(KinshipGraph graph)
        {
            var redirects = graph.Redirects.GroupBy(r => r.SourceId).ToDictionary(g => g.Key, g => g.Last().CanonicalId, StringComparer.Ordinal);
            string Canonical(string id)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (redirects.TryGetValue(id, out string? next) && seen.Add(id)) id = next;
                return id;
            }
            var facts = graph.AliasFacts.Where(a => string.Equals(a.Certainty, "explicit", StringComparison.OrdinalIgnoreCase))
                .GroupBy(a => Canonical(a.CharacterId)).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var names = graph.SourceCharacters.GroupBy(c => Canonical(c.Id))
                .ToDictionary(g => g.Key, g => g.Select(c => c.Name).ToArray(), StringComparer.Ordinal);
            foreach (var character in graph.Characters)
            {
                var observed = facts.GetValueOrDefault(character.Id, []);
                var aliases = new List<Alias>();
                foreach (var fact in observed)
                    aliases.Add(MakeAlias(fact.Text, fact.Kind, fact.Scope));
                foreach (string text in character.Aliases.Append(character.Name).Concat(names.GetValueOrDefault(character.Id, [])))
                {
                    string normalized = Normalize(text);
                    // Do not promote a known contextual label to an unscoped name via the flat display list.
                    if (aliases.Any(a => Normalize(a.Text) == normalized)) continue;
                    aliases.Add(MakeAlias(text, StartsWithUppercase(text) ? "name" : "designation", ""));
                }
                var distinct = aliases.Where(a => a.Words.Length > 0)
                    .DistinctBy(a => (Normalize(a.Text), a.Kind, a.Scope)).ToArray();
                var scenes = character.Mentions.Select(m => m.ChunkNumber).Concat(character.Roles.Select(r => r.Chunk))
                    .Where(n => n > 0).Distinct().ToArray();
                People[character.Id] = new(character, distinct, scenes.DefaultIfEmpty(0).Max(), scenes.Length,
                    character.Roles.Select(r => r.Role.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray());
            }
            foreach (var relation in graph.Relations.Where(r => r.Status == "explicit"))
            {
                string left = Canonical(relation.SubjectId), right = Canonical(relation.ObjectId);
                if (!People.ContainsKey(left) || !People.ContainsKey(right)) continue;
                var normalized = relation with { SubjectId = left, ObjectId = right };
                foreach (string id in new[] { left, right }.Distinct())
                {
                    if (!connections.TryGetValue(id, out var list)) connections[id] = list = [];
                    list.Add(normalized);
                }
            }
        }

        public bool RelatedTo(string id, HashSet<string> active) =>
            connections.GetValueOrDefault(id, []).Any(r => active.Contains(r.SubjectId == id ? r.ObjectId : r.SubjectId));

        public StoryCard Card(Person person, Alias[] matched) => Card(person.Character, person.Aliases, matched);

        public StoryCard Card(KinshipCharacter character, IEnumerable<Alias> aliases, Alias[] matched)
        {
            var selected = matched.Concat(aliases.Where(a => a.Named)).Concat(aliases)
                .Where(a => !a.Named || Normalize(a.Text) != Normalize(character.Name))
                .DistinctBy(a => (Normalize(a.Text), a.Kind, a.Scope)).Take(CardAliases);
            string Label(Alias a) => a.Named && (string.IsNullOrWhiteSpace(a.Scope) || string.Equals(a.Scope, "global", StringComparison.OrdinalIgnoreCase))
                ? Short(a.Text, 160) : $"{Short(a.Text, 160)} [{a.Kind}{(string.IsNullOrWhiteSpace(a.Scope) ? "" : "; " + Short(a.Scope, 100))}]";
            var links = connections.GetValueOrDefault(character.Id, [])
                .OrderByDescending(r => r.Evidence.Select(e => e.ChunkNumber).DefaultIfEmpty(0).Max())
                .DistinctBy(r => (r.SubjectId, r.ObjectId, r.TermId, r.NarrativeTime)).Take(CardConnections)
                .Select(r => $"{r.SubjectId} {Short(People[r.SubjectId].Character.Name, 100)} {r.TermId} {(r.Symmetric ? "↔" : "→")} " +
                    $"{r.ObjectId} {Short(People[r.ObjectId].Character.Name, 100)}" + (string.IsNullOrWhiteSpace(r.NarrativeTime) ? "" : " [" + Short(r.NarrativeTime, 60) + "]"))
                .ToArray();
            return new(character.Id, character.Name, character.Gender,
                Short(character.Description, 300), selected.Select(Label).ToArray(), links);
        }
    }

    private static Alias MakeAlias(string text, string kind, string scope)
    {
        kind = (kind ?? "designation").ToLowerInvariant();
        bool named = kind is "name" or "nickname" or "surname" or "patronymic" or "given_name" or "full_name";
        return new(text ?? "", kind, scope ?? "", Words(text ?? ""), named);
    }

    private static int Recent(Person person, int chunk)
    {
        int distance = chunk - person.LastSeen;
        return distance is >= 0 and <= 1 ? 120 : distance is >= 0 and <= 3 ? 75 : 0;
    }

    private static MatchResult Match(Person person, Query query)
    {
        var matches = person.Aliases.Select(a => new { Alias = a, Score = AliasScore(a, query) })
            .Where(m => m.Score > 0).OrderByDescending(m => m.Alias.Named).ThenByDescending(m => m.Score).ToArray();
        if (matches.Length == 0) return new(0, false, []);
        return new(matches[0].Score, matches[0].Alias.Named, matches.Select(m => m.Alias).ToArray());
    }

    private static int AliasScore(Alias alias, Query query)
    {
        if (alias.Words.Length == 0 || query.Words.Length == 0) return 0;
        string phrase = string.Join(' ', alias.Words);
        if (query.Normalized.Contains(" " + phrase + " ", StringComparison.Ordinal))
            return alias.Named ? 1000 + Math.Min(alias.Words.Length, 5) * 20 : 60;
        int exact = alias.Words.Count(query.Tokens.Contains);
        int similar = alias.Words.Count(w => query.Tokens.Any(q => Similar(w, q)));
        if (similar == alias.Words.Length) return alias.Named ? 750 + exact * 10 : 40;
        // A full name can be encountered as only its surname/patronymic. This is retrieval, not proof.
        int substantial = alias.Words.Count(w => w.Length >= 3 && query.Tokens.Any(q => Similar(w, q)));
        if (alias.Named && substantial > 0) return 500 + exact * 10;
        return 0;
    }

    private static bool Similar(string left, string right)
    {
        if (left == right) return true;
        int min = Math.Min(left.Length, right.Length), max = Math.Max(left.Length, right.Length);
        if (min < 4 || max - min > 3) return false;
        int shared = 0; while (shared < min && left[shared] == right[shared]) shared++;
        return shared >= Math.Max(3, min - 2) && shared * 4 >= max * 3;
    }

    private sealed class Query(string text)
    {
        public string[] Words { get; } = StoryMemory.Words(text);
        public HashSet<string> Tokens { get; } = StoryMemory.Words(text).ToHashSet(StringComparer.Ordinal);
        public string Normalized { get; } = " " + Normalize(text) + " ";
    }
    private static string[] Words(string text) => WordPattern.Matches(text.Normalize(NormalizationForm.FormC))
        .Select(m => m.Value.ToLowerInvariant().Replace('ё', 'е')).ToArray();
    private static string Normalize(string text) => string.Join(' ', Words(text));
    private static bool StartsWithUppercase(string text) => text.EnumerateRunes().FirstOrDefault(Rune.IsLetter) is var first &&
        Rune.GetUnicodeCategory(first) is UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter;
    private static string Short(string text, int length) => text.Length <= length ? text : string.Concat(text.EnumerateRunes().Take(length).Select(r => r.ToString())) + "…";
}

