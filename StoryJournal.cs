// Ведёт журнал основных извлечений и проверок персонажей. Воспроизведение восстанавливает порядок
// изменений графа без новой генерации.

using System.Text.Json;

namespace BookForm;

public sealed record StoryJournalEvent(long Sequence, string Key, string Kind, StoryCommit? Main, StoryReviewResult[] Reviews);

/// <summary>
/// The authoritative ordered transaction log. A main extraction and its immediate reviews are
/// one event; reviews completed later are appended at their actual application position.
/// The caller holds run.lock. Every event is written atomically before it is exposed as committed.
/// </summary>
public sealed class StoryJournal
{
    private readonly string directory;
    private readonly List<StoryJournalEvent> events = [];
    private readonly List<string> hashes=[];
    private readonly Dictionary<string, StoryCommit> main = new(StringComparer.Ordinal);
    private readonly HashSet<string> reviewHashes = new(StringComparer.Ordinal);
    public IReadOnlyList<StoryJournalEvent> Events => events;
    public IReadOnlyDictionary<string, StoryCommit> MainCommits => main;
    public IEnumerable<string> ReviewHashes => reviewHashes;

    public StoryJournal(string folder)
    {
        directory = Path.Combine(folder, "journal"); Directory.CreateDirectory(directory);
        foreach (string path in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            var item = ResultStore.Read<StoryJournalEvent>(path);
            if (Path.GetFileName(path) != item.Sequence.ToString("D10") + ".json" || item.Sequence != events.Count + 1L)
                throw new InvalidDataException("Нарушена последовательность журнала анализа.");
            Validate(item);
            Register(item);
        }
    }

    public static string ReviewHash(StoryReviewResult review) => ResultStore.Hash(JsonSerializer.Serialize(review));

    public bool AppendMain(StoryCommit commit)
    {
        ValidateCommit(commit);
        if (main.TryGetValue(commit.Work.Key, out var existing))
        {
            if (JsonSerializer.Serialize(existing) != JsonSerializer.Serialize(commit))
                throw new InvalidDataException("Готовая порция уже имеет другой результат в журнале.");
            return false;
        }
        var fresh = commit.Reviews.DistinctBy(ReviewHash).Where(r => !reviewHashes.Contains(ReviewHash(r))).ToArray();
        var item = new StoryJournalEvent(events.Count + 1L, "main|" + commit.Work.Key, "main", commit with { Reviews = fresh }, []);
        Append(item); return true;
    }

    public bool AppendReviews(IEnumerable<StoryReviewResult> reviews)
    {
        var fresh = reviews.DistinctBy(ReviewHash).Where(r => !reviewHashes.Contains(ReviewHash(r))).ToArray();
        if (fresh.Length == 0) return false;
        foreach (var review in fresh) ValidateReview(review);
        string key = "review|" + ResultStore.Hash(JsonSerializer.Serialize(fresh));
        Append(new(events.Count + 1L, key, "review", null, fresh)); return true;
    }

    // Воспроизводит ранее зафиксированные изменения в порядке журнала. Новое обращение к модели для уже
    // принятого изменения не требуется.
    public KinshipGraph Replay(KinshipGraph seed, BookDocument book, IReadOnlyList<TextChunk> chunks, KinshipDictionary dictionary)
    {
        var reserved=LegacyBindings();
        var graph = seed with{Bindings=seed.Bindings.Concat(reserved).DistinctBy(b=>(b.Work,b.LocalId)).ToArray()}; int offset=0;
        var checkpointSeed=new{Seed=seed,Policy=StoryFactSafety.Version};
        if(JournalCheckpoint.TryRead<KinshipGraph>(Path.GetDirectoryName(directory)!,checkpointSeed,hashes,out var restored,out offset))graph=restored;
        graph=graph with{Bindings=graph.Bindings.Concat(reserved).DistinctBy(b=>(b.Work,b.LocalId)).ToArray()};
        var seen=events.Take(offset).SelectMany(e=>e.Main?.Reviews??e.Reviews).Select(ReviewHash).ToHashSet(StringComparer.Ordinal);
        int completed=events.Take(offset).Count(e=>e.Main!=null);
        foreach (var item in events.Skip(offset))
        {
            StoryReviewResult[] reviews;
            if (item.Main is { } extraction)
            {
                var work=extraction.Work;
                string prepared=Path.Combine(Path.GetDirectoryName(directory)!,"prepared","main-"+work.Key+".json");
                if(work.KnownIds==null&&File.Exists(prepared))work=StoryFactSafety.Scope(work,ResultStore.Read<StoryMainPreparation>(prepared).Input);
                graph = StoryReducer.Apply(graph, extraction.Delta, work, book, chunks, dictionary);
                reviews = extraction.Reviews; completed++;
            }
            else reviews = item.Reviews;
            foreach (var review in reviews)
                if (seen.Add(ReviewHash(review))) graph = StoryReducer.Apply(graph, review.Delta, review.Work, book, chunks, dictionary);
        }
        return graph with { CompletedUnits = completed };
    }

    internal void Checkpoint(KinshipGraph seed,KinshipGraph graph)=>JournalCheckpoint.Save(Path.GetDirectoryName(directory)!,new{Seed=seed,Policy=StoryFactSafety.Version},graph,events.Count,hashes.LastOrDefault()??"");

    // Reproduce only historical ID allocation, never historical aliases, redirects or relations.
    // Rejected old observations still reserve their old number so subsequent p-IDs cannot drift.
    private StoryBinding[] LegacyBindings()
    {
        var ids=new HashSet<string>(StringComparer.Ordinal);var result=new List<StoryBinding>();int next=0;
        foreach(var e in events){
            var records=(e.Main is {} main?new[]{new StoryReviewResult(main.Work,main.Delta)}.Concat(main.Reviews):e.Reviews);
            foreach(var record in records){
                if(record.Work.KnownIds!=null)continue;
                var current=record.Work.Lines.Select(l=>l.Sentence).ToHashSet();
                foreach(var p in record.Delta.Characters??[]){
                    if(p==null||p.Kind!="person"||string.IsNullOrWhiteSpace(p.Id)||ids.Contains(p.Id)||result.Any(b=>b.Work==record.Work.Key&&b.LocalId==p.Id))continue;
                    if(string.IsNullOrWhiteSpace(p.Name)||!(p.Mentions??[]).Any(current.Contains))continue;
                    string id="p"+(++next).ToString("D4");ids.Add(id);result.Add(new(record.Work.Key,p.Id,id));
                }
            }
        }
        return result.ToArray();
    }

    private void Append(StoryJournalEvent item)
    {
        Validate(item);
        string path = Path.Combine(directory, item.Sequence.ToString("D10") + ".json");
        if (File.Exists(path)) throw new IOException("Журнал изменился во время записи. Остановлено для сохранения результатов.");
        ResultStore.Write(path, item);
        Register(item);
    }
    private void Register(StoryJournalEvent item)
    {
        if (item.Main is { } commit)
        {
            if (!main.TryAdd(commit.Work.Key, commit)) throw new InvalidDataException("Порция повторяется в журнале анализа.");
            foreach (var review in commit.Reviews) reviewHashes.Add(ReviewHash(review));
        }
        else foreach (var review in item.Reviews) reviewHashes.Add(ReviewHash(review));
        events.Add(item);hashes.Add(JournalCheckpoint.Next(hashes.LastOrDefault()??"",item));
    }
    private static void Validate(StoryJournalEvent item)
    {
        if (item.Reviews == null || string.IsNullOrWhiteSpace(item.Key)) throw new InvalidDataException("Неполное событие журнала.");
        if (item.Kind == "main" && item.Main is { } commit && item.Reviews.Length == 0)
        {
            ValidateCommit(commit);
            if (item.Key != "main|" + commit.Work.Key) throw new InvalidDataException("Неверный ключ порции журнала.");
        }
        else if (item.Kind == "review" && item.Main == null && item.Reviews.Length > 0)
        {
            foreach (var review in item.Reviews) ValidateReview(review);
            if (item.Key != "review|" + ResultStore.Hash(JsonSerializer.Serialize(item.Reviews))) throw new InvalidDataException("Неверный ключ разбора журнала.");
        }
        else throw new InvalidDataException("Неизвестный или неполный тип события журнала.");
    }
    private static void ValidateCommit(StoryCommit commit)
    {
        if (commit == null || commit.Work == null || commit.Delta == null || commit.Reviews == null || string.IsNullOrWhiteSpace(commit.Work.Key))
            throw new InvalidDataException("Неполная транзакция основного анализа.");
        foreach (var review in commit.Reviews) ValidateReview(review);
    }
    private static void ValidateReview(StoryReviewResult review)
    {
        if (review == null || review.Work == null || review.Delta == null || review.Work.Lines == null || review.Work.Context == null)
            throw new InvalidDataException("Разбор aliases не содержит точного снимка переданного текста.");
    }
}
