// Находит редакции для читателя и собирает их ссылки на оригинал. При открытии выбранного варианта
// использует соответствующий ему набор адресов.

using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BookForm;

internal static class ReaderEditions
{
    internal const string Method = "manual-reading-edition";
    internal const string Version = "manual-reading-v1";
    internal sealed record Row(string Id, string Text, ReaderTraceLink Link);
    internal sealed record Edition(ReaderPackage Package, ReaderTraceManifest Manifest, XDocument Text, XDocument Source, Row[] Rows);

    private static XDocument Load(string path)
    {
        using var stream = ResultStore.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 128 * 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static Dictionary<string, XElement> Anchors(XDocument document) =>
        document.Descendants().Where(e => e.Attribute("id") != null)
            .ToDictionary(e => (string)e.Attribute("id")!, StringComparer.Ordinal);

    internal static Edition Read(ReaderPackage package)
    {
        var text = Load(package.RetellingPath);
        var source = Load(package.OriginalPath);
        var manifest = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
        var paragraphs = Anchors(text);
        var rows = manifest.Links.Where(l => paragraphs.ContainsKey(l.ThesisId))
            .Select(l => new Row(l.ThesisId, paragraphs[l.ThesisId].Value, l)).ToArray();
        return new(package, manifest, text, source, rows);
    }

    internal static ReaderPackage Open(string root, LibraryVariant variant)
    {
        string folder = LibraryCatalog.Resolve(root,Path.Combine("books",variant.BookId,"reader",variant.Id));
        string path = Path.Combine(folder,"links.json");
        if (!File.Exists(path) || !File.Exists(Path.Combine(folder,"original.fb2")) ||
            !File.Exists(Path.Combine(folder,"retelling.fb2"))) throw new InvalidDataException("Файлы ручной редакции недоступны.");
        return new(Path.Combine(folder,"original.fb2"), Path.Combine(folder,"retelling.fb2"), path, []);
    }

    internal static LibraryVariant Save(string root, LibraryVariant parent, IReadOnlyDictionary<string, string> changes)
    {
        var edition = Read(Fb2Export.Ensure(root, parent));
        if (edition.Manifest.BookId != parent.BookId) throw new InvalidDataException("Оригинал относится к другой книге.");
        var paragraphs = Anchors(edition.Text);
        var editable = edition.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var modified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, value) in changes)
        {
            if (!editable.TryGetValue(id, out var row) || string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException("Выберите абзац и введите текст редакции.");
            string text = value.Trim();
            if (text == row.Text) continue;
            var paragraph = paragraphs[id];
            // Preserve the emphasis of thesis rows. Changed prose is entered as plain text.
            if (paragraph.Nodes().SingleOrDefaultSafe() is XElement bold && bold.Name.LocalName == "strong")
                bold.ReplaceNodes(new XText(text));
            else paragraph.ReplaceNodes(new XText(text));
            modified.Add(id);
        }
        if (modified.Count == 0) throw new InvalidDataException("В тексте пока нет изменений.");

        string idNew = ResultStore.Hash(Guid.NewGuid().ToString("N"));
        string relative = Path.Combine("books", parent.BookId, "reader", idNew);
        string dest = LibraryCatalog.Resolve(root, relative);
        string pending = dest + ".pending";
        Directory.CreateDirectory(pending);
        try
        {
            string manifest = Path.Combine(pending,"links.json");
            string textPath = Path.Combine(pending,"retelling.fb2");
            var rootElement = edition.Text.Root!;
            XNamespace ns = rootElement.Name.Namespace;
            rootElement.Element(ns+"description")?.Element(ns+"document-info")?.SetElementValue(ns+"id", idNew);
            ResultStore.Text(textPath, edition.Text.ToString(SaveOptions.DisableFormatting));
            File.Copy(edition.Package.OriginalPath, Path.Combine(pending,"original.fb2"));
            var links = edition.Manifest.Links.Select(l => modified.Contains(l.ThesisId) ?
                l with { SourceEdited = true } : l).ToArray();
            ResultStore.Write(manifest, edition.Manifest with { Version = Math.Max(3, edition.Manifest.Version),
                OriginalPath = "original.fb2", RetellingPath = "retelling.fb2", Links = links });
            var variant = parent with { Id = idNew, ParentVariantId = parent.Id, Method = Method, Mode = parent.Mode,
                RunFolder = relative, ResultFile = Path.Combine(relative,"links.json"), SnapshotFile = "",
                Version = Version, ReadinessPolicy = Version, Cost = null, AttemptParameters = "", AttemptStep = "",
                Characters = edition.Rows.Sum(row => modified.Contains(row.Id) ? changes[row.Id].Trim().Length : row.Text.Length),
                Status = "Готов", UpdatedUtc = DateTime.UtcNow };
            ResultStore.Write(Path.Combine(pending,"edition.json"), variant);
            Directory.Move(pending, dest);
            LibraryCatalog.RegisterManualEdition(root, variant);
            return variant;
        }
        finally
        {
            // Files in this unique staging folder belong to this attempt.
            if (Directory.Exists(pending))
            {
                foreach (string file in Directory.EnumerateFiles(pending)) File.Delete(file);
                Directory.Delete(pending);
            }
        }
    }

    internal sealed class Comparison(Edition left, Edition right)
    {
        private readonly Dictionary<string, XElement> source = Anchors(left.Source);
        private readonly Dictionary<string, XElement> otherSource = Anchors(right.Source);
        private readonly ILookup<string, string> alternative = Anchors(right.Source).ToLookup(p => Key(p.Value.Value), p => p.Key);
        private readonly ILookup<string, Row> byAnchor = right.Rows.SelectMany(r => r.Link.SourceIds.Select(id => (id,r)))
            .ToLookup(p => p.id, p => p.r);

        internal (string Original, Row[] Other) At(Row row)
        {
            var excerpts = new List<string>();
            if (row.Link.SourceIds.Length == 0) return ("", []);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (string anchor in row.Link.SourceIds)
            {
                if (!source.TryGetValue(anchor, out var passage)) continue;
                excerpts.Add(passage.Value);
                string key = Key(passage.Value);
                if (otherSource.TryGetValue(anchor, out var same) && Key(same.Value) == key) ids.Add(anchor);
                else if (key.Length > 0 && alternative[key].Take(2).ToArray() is [string match]) ids.Add(match);
            }
            return (string.Join("\n\n", excerpts), ids.SelectMany(id => byAnchor[id]).DistinctBy(r => r.Id).ToArray());
        }
        private static string Key(string value) => Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static XNode? SingleOrDefaultSafe(this IEnumerable<XNode> nodes) => nodes.Take(2).ToArray() is [var node] ? node : null;
}
