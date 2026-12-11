// Загружает материал из сохранённых контрольных точек. Отдельно обрабатывает случай, когда файл
// существует, но прочитать его как ожидаемый формат нельзя.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

// Only accepted extraction leaves from an identical indexed edition may cross the version boundary.
internal static class NonfictionCheckpointImport
{
    internal sealed record Leaf(NonfictionExtraction Extraction, NonfictionExtractionAudit Audit);
    internal sealed record Segment(int Start, int Length, Leaf Saved);

    internal static List<Segment> Read(string bookFolder, string fingerprint, NonfictionSource[] sources, CancellationToken token)
    {
        string runs = Path.Combine(bookFolder, "chunks", ResultStore.Hash(Nonfiction.LegacyVersion + fingerprint), "retelling-nonfiction");
        if (!Directory.Exists(runs)) return [];
        var order = sources.Select((s, i) => (s.Id, i)).ToDictionary(p => p.Id, p => p.i);
        var best = new List<Segment>();
        int bestCount = 0;
        foreach (string run in Directory.EnumerateDirectories(runs).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string folder = Path.Combine(run, Nonfiction.Mode);
            string extraction = Path.Combine(folder, "extraction");
            string index = Path.Combine(folder, "source-index.json");
            if (!Directory.Exists(extraction) || !File.Exists(index)) continue;
            var segments = new List<Segment>();
            var occupied = new bool[sources.Length];
            try
            {
                if (!sources.SequenceEqual(ResultStore.Read<NonfictionSource[]>(index))) continue;
                foreach (string path in Directory.EnumerateFiles(extraction, "w*.json").Order(StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    string key = Path.GetFileNameWithoutExtension(path);
                    if (!Regex.IsMatch(key, @"^w[0-9]{5,}[ab]*$")) continue;
                    try
                    {
                        var leaf = ResultStore.Read<Leaf>(path);
                        var ledger = leaf.Extraction.Coverage;
                        if (ledger.Length == 0 || !order.TryGetValue(ledger[0].Source, out int start) || start + ledger.Length > sources.Length) continue;
                        var targets = sources[start..(start + ledger.Length)];
                        if (occupied.AsSpan(start, ledger.Length).Contains(true)) continue;
                        int first = Math.Max(0, start - 2), end = Math.Min(sources.Length, start + ledger.Length + 2);
                        var context = sources[first..end].Where(s => s.Component == targets[0].Component).ToArray();
                        NonfictionValidation.Extraction(leaf.Extraction, targets, context);
                        NonfictionValidation.ExtractionAudit(leaf.Audit, leaf.Extraction, targets);
                        if (!NonfictionValidation.Passed(leaf.Audit)) continue;
                        string Id(string id) => key + ":" + id;
                        var normalized = new NonfictionExtraction(
                            leaf.Extraction.Claims.Select(c => c with { Id = Id(c.Id) }).ToArray(),
                            ledger.Select(c => c with { Claims = c.Claims.Select(Id).ToArray() }).ToArray());
                        var audit = leaf.Audit with { Claims = leaf.Audit.Claims.Select(c => c with { Id = Id(c.Id) }).ToArray() };
                        segments.Add(new(start, ledger.Length, new(normalized, audit)));
                        Array.Fill(occupied, true, start, ledger.Length);
                    }
                    catch (Exception e) when (Unreadable(e)) { AppLog.Write("nonfiction.legacy.leaf-skipped", new { path }, e); }
                }
            }
            catch (Exception e) when (Unreadable(e)) { AppLog.Write("nonfiction.legacy.index-skipped", new { index }, e); continue; }
            int count = segments.Sum(s => s.Length);
            if (count > bestCount) { best = segments.OrderBy(s => s.Start).ToList(); bestCount = count; }
        }
        return best;
    }

    static bool Unreadable(Exception e) => e is IOException or InvalidDataException or JsonException or ArgumentException or NullReferenceException or InvalidOperationException;
}
