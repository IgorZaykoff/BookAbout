// Формирует идентичность исходных данных для кэша научпопа. При смене источника или редакторской
// конфигурации это позволяет различить результаты.

using System.Security.Cryptography;

namespace BookForm;

internal static class NonfictionCacheInputs
{
    internal static string Editor(string model, NonfictionDocument source) =>
        SignificanceSession.Hash(new { Version = "edition-input-v1", Nonfiction.Policy, model, source.VerificationHash });

    internal static string Source(string bookFolder, string fingerprint, string originalPath, string? external, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var inputs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string savedBook = Path.Combine(bookFolder, "source.fb2");
        string fb2 = File.Exists(savedBook) ? savedBook : originalPath;
        if (Path.GetExtension(fb2).Equals(".fb2", StringComparison.OrdinalIgnoreCase)) Add(fb2);
        string runs = Path.Combine(bookFolder, "chunks", ResultStore.Hash(Nonfiction.LegacyVersion + fingerprint), "retelling-nonfiction");
        if (Directory.Exists(runs))
        {
            foreach (var run in Directory.EnumerateDirectories(runs))
            {
                string variant = Path.Combine(run, Nonfiction.Mode);
                string extraction = Path.Combine(variant, "extraction");
                if (!Directory.Exists(extraction)) continue;
                Add(Path.Combine(variant, "source-index.json"));
                foreach (var leaf in Directory.EnumerateFiles(extraction, "w*.json"))
                    if (!leaf.EndsWith(".split.json", StringComparison.OrdinalIgnoreCase)) Add(leaf);
            }
        }
        foreach (var graph in NonfictionSavedLinks.GraphPaths(bookFolder)) Add(graph);
        foreach (var store in NonfictionSavedLinks.ReceiptStores(bookFolder)) Receipts(store.Receipts, store.StageCache);
        if (!string.IsNullOrWhiteSpace(external))
        {
            if (Directory.Exists(external))
            {
                Add(Path.Combine(external, "sample-input.json"));
                Receipts(Path.Combine(external, "requests-cache", "requests"), Path.Combine(external, "stage-cache"));
            }
            else Add(external);
        }
        return SignificanceSession.Hash(new { Version = "original-input-v1", Nonfiction.Policy, fingerprint, inputs });

        void Receipts(string folder, string stageCache)
        {
            // Inspect only the book's own receipt names. The global provider cache can contain
            // many unrelated books. A receipt selects its model request by an immutable SHA-256 name.
            if (!Directory.Exists(folder)) return;
            foreach (var route in Directory.EnumerateFiles(folder, "nonfiction-audit-links-*.routing.json"))
            {
                string prefix = route[..^".routing.json".Length];
                Add(route);
                Add(prefix + ".validation.json");
                Add(prefix + ".response.json");
                if (NonfictionSavedLinks.OriginalRequestPath(stageCache, route) is { } request) Add(request, metadataOnly: true);
            }
        }

        void Add(string path, bool metadataOnly = false)
        {
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path);
            if (inputs.ContainsKey(path)) return;
            try
            {
                if (metadataOnly)
                {
                    var file = new FileInfo(path);
                    inputs[path] = file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "missing";
                }
                else
                {
                    using var stream = ResultStore.OpenRead(path);
                    inputs[path] = Convert.ToHexString(SHA256.HashData(stream));
                }
            }
            catch (FileNotFoundException) { inputs[path] = "missing"; }
            catch (DirectoryNotFoundException) { inputs[path] = "missing"; }
        }
    }
}
