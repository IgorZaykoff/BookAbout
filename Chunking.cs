// Строит части текста с учётом структурных и смысловых границ. При поиске границы использует
// представление исходника, чтобы сохранялись адреса текста.

namespace BookForm;

public sealed record ChunkSettings(int Target = 5000, int LeftWindow = 500, int RightWindow = 500, double Threshold = 0.5)
{
    public const double SearchFraction = 0.2;
    public void Validate()
    {
        if (Target < 100 || Target > 1000000 || LeftWindow < 1 || RightWindow < 1 ||
            LeftWindow > 1000000 || RightWindow > 1000000)
            throw new InvalidDataException("Размер чанка: 100–1 000 000; размеры окон: 1–1 000 000 символов.");
        if (!double.IsFinite(Threshold) || Threshold < -1 || Threshold > 1)
            throw new InvalidDataException("Порог cos должен быть числом от −1 до 1.");
    }
}
public sealed record WindowPair(int Position, int LeftStart, int RightEnd, string Left, string Right);
public sealed record BoundaryEvaluation(int Position, int LeftStart, int RightEnd, double Cosine);
public sealed record TextChunk(int Number, int Start, int End, int OriginalEnd, string BoundaryKind,
    double? Cosine, string Text, BoundaryEvaluation[] Candidates)
{
    public int Characters => End - Start;
    public bool Moved => End != OriginalEnd;
}
public sealed record ChunkManifest(string BookId, ChunkSettings Settings, string EmbeddingModel, string Version);
public sealed record ChunkResult(string Folder, TextChunk[] Chunks, bool Complete);
public interface IWindowEmbeddings
{
    Task<float[][]> GetAsync(string[] texts, CancellationToken token);
}

public static class Chunking
{
    public const string Version = "semantic-chunks-v2-dialogue";
    public static string Folder(string root, BookDocument book, ChunkSettings settings, string model) =>
        Path.Combine(root, "books", ResultStore.BookId(book), "chunks", ResultStore.Hash(
            System.Text.Json.JsonSerializer.Serialize(new { Version, settings, model, ChunkSettings.SearchFraction,
                Blocks = LogicalBlocks.Signature(LogicalBlocks.Load(LogicalBlocks.BookFolder(root, book), book)) })));

    public static async Task<ChunkResult> Run(BookDocument book, ChunkSettings settings, string model, string root,
        IWindowEmbeddings embeddings, IProgress<string>? progress, Action<TextChunk>? chunkReady, CancellationToken token, IProgress<ProcessingProgress>? measured = null)
    {
        settings.Validate();
        var structure = BookStructure.For(book);
        ValidateStructure(structure);
        var bookFolder = ResultStore.SaveBook(root, book);
        var logical = LogicalBlocks.Load(bookFolder, book);
        var folder = Folder(root, book, settings, model);
        Directory.CreateDirectory(folder);
        using var runLock = new FileStream(Path.Combine(folder, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var manifest = new ChunkManifest(ResultStore.BookId(book), settings, model, Version);
        var manifestPath = Path.Combine(folder, "manifest.json");
        if (File.Exists(manifestPath) && ResultStore.Read<ChunkManifest>(manifestPath) != manifest)
            throw new InvalidDataException("Настройки сохранённого разбиения не совпадают.");
        ResultStore.Write(manifestPath, manifest);
        ResultStore.Write(Path.Combine(folder, "logical-blocks.json"), logical);
        var chunks = LoadChunks(folder, book);
        var index=TextIndex.For(book);
        var links=chunks.Select(c=>TextIndex.Link(index,c)).ToList();
        TextIndex.SaveLinks(folder,index,links);
        var blockStarts=logical.Blocks.Select(b=>b.Start).ToHashSet();
        var longBlocks=logical.Blocks.Where(b=>b.End-b.Start>settings.Target*1.5).ToArray();
        var allowedStarts=structure.Paragraphs.Select((p,i)=>(p,i))
            .Where(x=>x.i>0&&!x.p.Heading&&!structure.Paragraphs[x.i-1].Heading&&
                (blockStarts.Contains(x.p.Start)||longBlocks.Any(b=>b.Start<x.p.Start&&x.p.Start<b.End)))
            .Select(x=>x.p.Start).ToArray();
        AppLog.Write("chunking.resume", new { folder, SavedChunks = chunks.Count, Characters = chunks.LastOrDefault()?.End ?? 0 });
        foreach (var chunk in chunks) chunkReady?.Invoke(chunk);
        int start = chunks.LastOrDefault()?.End ?? 0;
        measured?.Report(new("Разбиение на чанки, символов", start, book.Text.Length));
        ResultStore.Write(Path.Combine(bookFolder, "latest-chunks.json"), new { Folder = folder });
        if (start > 0) progress?.Report($"Восстановлено чанков: {chunks.Count}. Продолжаю с символа {start:N0}.");
        int sectionStart = 0;
        bool failed=false;
        try{
        foreach (var boundary in structure.Boundaries)
        {
            int sectionEnd = boundary.Position;
            while (start < sectionEnd)
            {
                token.ThrowIfCancellationRequested();
                int original = sectionEnd, chosen = sectionEnd;
                string kind = boundary.Kind;
                double? cosine = null;
                BoundaryEvaluation[] scores = [];
                var (target, nearest, candidates) = BoundaryCandidates(start, sectionEnd, allowedStarts, settings);
                if (candidates.Length > 0)
                {
                    original = nearest;
                    var windows = candidates.Select(p => Windows(structure, p, sectionStart, sectionEnd, settings, logical)).ToArray();
                    progress?.Report($"Чанк {chunks.Count + 1}: проверяю {windows.Length} границ. Готово {start:N0} из {book.Text.Length:N0} символов.");
                    var vectors = await embeddings.GetAsync(windows.SelectMany(w => new[] { w.Left, w.Right }).ToArray(), token);
                    if (vectors.Length != windows.Length * 2) throw new InvalidDataException("Неполный результат эмбеддингов окон.");
                    scores = windows.Select((w, i) => new BoundaryEvaluation(w.Position, w.LeftStart, w.RightEnd,
                        Cosine(vectors[2 * i], vectors[2 * i + 1]))).ToArray();
                    var best = SemanticBoundary(scores.Select(s => (s.Position, s.Cosine)), target, settings.Threshold);
                    chosen = best ?? original;
                    cosine = scores.Single(s => s.Position == chosen).Cosine;
                    kind = best == null ? $"размер; cos ≥ {settings.Threshold:G}" : $"смысл; cos < {settings.Threshold:G}";
                    kind += blockStarts.Contains(chosen) ? "; между блоками" : "; внутри длинного диалога";
                }
                var chunk = new TextChunk(chunks.Count + 1, start, chosen, original, kind, cosine,
                    book.Text[start..chosen], scores);
                // The individual JSON is the checkpoint: it contains both the result and all evaluated boundaries.
                ResultStore.Write(Path.Combine(folder, $"chunk-{chunk.Number:D6}.json"), chunk);
                AppLog.Write("chunking.checkpoint", new { chunk.Number, chunk.Start, chunk.End, chunk.OriginalEnd, chunk.BoundaryKind, chunk.Cosine, Candidates = scores.Length });
                chunks.Add(chunk);
                links.Add(TextIndex.Link(index,chunk));
                start = chosen;
                measured?.Report(new("Разбиение на чанки, символов", start, book.Text.Length));
                chunkReady?.Invoke(chunk);
                progress?.Report($"Сохранён чанк {chunk.Number}: {chunk.Characters:N0} символов. Обработано {start:N0} / {book.Text.Length:N0}.");
            }
            sectionStart = sectionEnd;
        }
        }catch{failed=true;throw;}
        finally{
            // This is a derived index; chunk JSON files remain the durable checkpoints.
            // Rebuild once on completion/stop, and always reconstruct on resume.
            try{TextIndex.SaveLinks(folder,index,links);}
            catch(Exception ex)when(failed&&ex is IOException or UnauthorizedAccessException){AppLog.Write("chunking.links.save.failed",error:ex);}
        }
        if (start != book.Text.Length) throw new InvalidDataException("Чанки покрывают не весь текст.");
        var result = new ChunkResult(folder, chunks.ToArray(), true);
        ResultStore.Write(Path.Combine(folder, "chunks.json"), result);
        progress?.Report($"Готово: {chunks.Count} чанков, {book.Text.Length:N0} символов. Все результаты сохранены.");
        return result;
    }

    internal static (int Target, int Nearest, int[] Candidates) BoundaryCandidates(int start, int end,
        int[] allowedStarts, ChunkSettings settings)
    {
        if (end - start <= settings.Target * (1 + ChunkSettings.SearchFraction)) return (end, end, []);
        int target = start + settings.Target;
        var allowed = allowedStarts.Where(p => p > start && p < end).ToArray();
        int nearest = allowed.Append(end).MinBy(p => Math.Abs((long)p - target));
        if (nearest == end) return (target, end, []);
        double radius = settings.Target * ChunkSettings.SearchFraction;
        return (target, nearest, allowed.Where(p => Math.Abs((long)p - target) <= radius)
            .Append(nearest).Distinct().Order().ToArray());
    }

    internal static int? SemanticBoundary(IEnumerable<(int Position, double Cosine)> scores, int target, double threshold) =>
        scores.Where(s => s.Cosine < threshold).OrderBy(s => s.Cosine)
            .ThenBy(s => Math.Abs((long)s.Position - target)).ThenBy(s => s.Position)
            .Select(s => (int?)s.Position).FirstOrDefault();

    public static List<TextChunk> LoadChunks(string folder, BookDocument book)
    {
        var result = new List<TextChunk>();
        if (!Directory.Exists(folder)) return result;
        var structure = BookStructure.For(book);
        var starts = structure.Paragraphs.Select(p => p.Start).Append(book.Text.Length).ToHashSet();
        int end = 0;
        foreach (var path in Directory.GetFiles(folder, "chunk-*.json").Order(StringComparer.Ordinal))
        {
            var chunk = ResultStore.Read<TextChunk>(path);
            if (chunk.Number != result.Count + 1 || chunk.Start != end || chunk.End <= end || chunk.End > book.Text.Length ||
                !starts.Contains(chunk.End) || chunk.Text != book.Text[end..chunk.End] ||
                structure.Boundaries.Any(b => b.Position > end && b.Position < chunk.End))
                throw new InvalidDataException("Повреждён сохранённый чанк: " + path);
            result.Add(chunk); end = chunk.End;
        }
        return result;
    }

    public static WindowPair Windows(BookStructure structure, int position, int regionStart, int regionEnd, ChunkSettings settings, LogicalBlockIndex? logical = null)
    {
        var paragraphs = structure.Paragraphs;
        int lo=0,hi=paragraphs.Length;
        while(lo<hi){int mid=lo+(hi-lo)/2;if(paragraphs[mid].Start<position)lo=mid+1;else hi=mid;}
        int right=lo<paragraphs.Length&&paragraphs[lo].Start==position?lo:-1;
        if (right <= 0) throw new InvalidDataException("Окно не привязано к границе абзаца.");
        int leftStart = position, rightEnd = position;
        for (int i = right - 1; i >= 0 && paragraphs[i].Start >= regionStart; i--)
        {
            leftStart = paragraphs[i].Start;
            if (position - leftStart >= settings.LeftWindow) break;
        }
        for (int i = right; i < paragraphs.Length && paragraphs[i].End <= regionEnd; i++)
        {
            rightEnd = paragraphs[i].End;
            if (rightEnd - position >= settings.RightWindow) break;
        }
        if (leftStart == position || rightEnd == position) throw new InvalidDataException("Пустое окно у границы главы.");
        // Expand to complete exchanges when they fit a bounded window. Very long exchanges
        // retain paragraph-aligned windows, rather than inflating embedding context indefinitely.
        if (logical != null)
        {
            var left = LogicalBlocks.At(logical, leftStart); var next = LogicalBlocks.At(logical, rightEnd - 1);
            if (left != null && left.Start >= regionStart && left.End <= position && position - left.Start <= Math.Max(2000L, 4L * settings.LeftWindow)) leftStart = left.Start;
            if (next != null && next.End <= regionEnd && next.Start >= position && next.End - position <= Math.Max(2000L, 4L * settings.RightWindow)) rightEnd = next.End;
        }
        return new(position, leftStart, rightEnd, structure.Text[leftStart..position], structure.Text[position..rightEnd]);
    }

    public static double Cosine(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length) throw new InvalidDataException("Несовместимые размеры эмбеддингов.");
        double dot = 0, a = 0, b = 0;
        for (int i = 0; i < left.Length; i++) { dot += (double)left[i] * right[i]; a += (double)left[i] * left[i]; b += (double)right[i] * right[i]; }
        if (a <= 0 || b <= 0 || !double.IsFinite(dot + a + b)) throw new InvalidDataException("Некорректный эмбеддинг (нулевой или нечисловой вектор).");
        return Math.Clamp(dot / Math.Sqrt(a * b), -1, 1);
    }

    private static void ValidateStructure(BookStructure structure)
    {
        int end = 0;
        foreach (var p in structure.Paragraphs)
        {
            if (p.Start != end || p.End <= p.Start || p.End > structure.Text.Length) throw new InvalidDataException("Нарушена структура абзацев.");
            end = p.End;
        }
        var starts = structure.Paragraphs.Select(p => p.Start).Append(end).ToHashSet();
        if (end != structure.Text.Length || structure.Boundaries.Length == 0 || structure.Boundaries[^1].Position != end ||
            structure.Boundaries.Any(b => !starts.Contains(b.Position)) ||
            !structure.Boundaries.Select(b => b.Position).SequenceEqual(structure.Boundaries.Select(b => b.Position).Distinct().Order()))
            throw new InvalidDataException("Нарушены естественные границы текста.");
    }
}
