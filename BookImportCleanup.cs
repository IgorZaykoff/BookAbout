// Отделяет служебные блоки при импорте. Снятый с основного текста материал сохраняется отдельно, чтобы
// исключение издательской информации можно было проследить.

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BookForm;

public sealed record ExcludedBookPart(string Kind, string SourcePath, string Text, string Xml, int Paragraphs);
public sealed record BookImportCleanup(string Version, ExcludedBookPart[] Parts)
{
    public int ParagraphCount => Parts.Sum(p => p.Paragraphs);
}

public static class Fb2FrontMatter
{
    internal const string OpeningEpigraph = "Вступительный эпиграф / посвящение";
    public const string Version = "fb2-front-matter-v1";
    private sealed record Location(string Path);
    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();
    private static bool IsBlock(XElement e) => e.Name.LocalName is "p" or "v" or "subtitle" or "text-author" or "td" or "th";
    private static XElement[] Blocks(XElement e) => e.DescendantsAndSelf().Where(x => IsBlock(x) && !x.Descendants().Any(IsBlock)).ToArray();
    private static bool IsRightsLine(string text) => Regex.IsMatch(Normalize(text),
        @"^(?:(?:©|\(c\)|copyright\b)\s*.*\b\d{4}\b.*|все права защищены\.?|all rights reserved\.?|ISBN[\s:]+[0-9Xx\-– ,]+|(?:УДК|ББК)[\s:]+[0-9].*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static bool IsRightsTitle(string text) => Regex.IsMatch(Normalize(text),
        @"^(?:авторские права|выходные данные|сведения об издании|copyright|publication details|imprint)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (XElement[] Bodies, BookImportCleanup Cleanup) Separate(XElement[] source, XElement? titleInfo, bool includeOpeningEpigraph = false)
    {
        var metadata = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value) { if (!string.IsNullOrWhiteSpace(value)) metadata.Add(Normalize(value)); }
        Add(titleInfo?.Elements().FirstOrDefault(e => e.Name.LocalName == "book-title")?.Value);
        foreach (var author in titleInfo?.Elements().Where(e => e.Name.LocalName == "author") ?? [])
        {
            string Part(string name) => author.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";
            Add(string.Join(" ", new[] { Part("first-name"), Part("middle-name"), Part("last-name") }.Where(s => s.Length > 0)));
            Add(string.Join(" ", new[] { Part("last-name"), Part("first-name"), Part("middle-name") }.Where(s => s.Length > 0)));
            Add(Part("nickname"));
        }
        var excluded = new List<ExcludedBookPart>();
        var bodies = source.Select(b => new XElement(b)).ToArray();
        for (int i = 0; i < bodies.Length; i++)
        {
            int originalIndex = source[i].ElementsBeforeSelf().Count(e => e.Name.LocalName == "body") + 1;
            Annotate(bodies[i], $"/FictionBook/body[{originalIndex}]");
        }
        bool narrativeStarted = false;
        foreach (var body in bodies)
        {
            // Explicit rights-only sections may also occur after the story. Never strip isolated
            // copyright words from narrative paragraphs or arbitrary quotations within chapters.
            foreach (var section in body.Elements().Where(e => e.Name.LocalName == "section").ToArray())
            {
                var title = section.Elements().FirstOrDefault(e => e.Name.LocalName == "title");
                if (title != null && IsRightsTitle(title.Value) && RightsOnly(section, title))
                    Exclude(section, "Выходные данные / авторские права");
            }
            if (!narrativeStarted) narrativeStarted = CleanPrefix(body, true);
        }
        return (bodies, new(Version, excluded.ToArray()));

        void Annotate(XElement element, string path)
        {
            element.AddAnnotation(new Location(path));
            if (!element.HasElements) return;
            var ordinals = new Dictionary<XName, int>();
            foreach (var child in element.Elements())
            {
                int ordinal = ordinals.GetValueOrDefault(child.Name) + 1;
                ordinals[child.Name] = ordinal;
                Annotate(child, $"{path}/{child.Name.LocalName}[{ordinal}]");
            }
        }
        bool CoverTitle(XElement title)
        {
            var lines = Blocks(title).Select(p => Normalize(p.Value)).Where(s => s.Length > 0).ToArray();
            return lines.Length > 0 && lines.All(metadata.Contains);
        }
        bool RightsOnly(XElement element, XElement? heading = null)
        {
            var lines = Blocks(element).Where(p => heading == null || !p.Ancestors().Contains(heading))
                .Select(p => Normalize(p.Value)).Where(s => s.Length > 0).ToArray();
            return lines.Length > 0 && lines.All(IsRightsLine);
        }
        void Exclude(XElement element, string kind)
        {
            var blocks = Blocks(element);
            excluded.Add(new(kind, element.Annotation<Location>()!.Path,
                string.Join("\n", blocks.Select(p => Normalize(p.Value))),
                element.ToString(SaveOptions.DisableFormatting), blocks.Count(p => Normalize(p.Value).Length > 0)));
            element.Remove();
        }
        bool CleanPrefix(XElement container, bool bookLevel)
        {
            foreach (var child in container.Elements().ToArray())
            {
                switch (child.Name.LocalName)
                {
                    case "empty-line": case "image":
                        continue;
                    case "title":
                        if (!bookLevel || !CoverTitle(child)) return true; // Chapter/story titles always stay.
                        Exclude(child, "Титульный блок");
                        continue;
                    case "epigraph":
                        if (!bookLevel) return true;
                        // Only a book-level opening epigraph/dedication before the first chapter.
                        // Chapter epigraphs are preserved because a non-cover title stops this walk.
                        if (!includeOpeningEpigraph) Exclude(child, OpeningEpigraph);
                        continue;
                    case "annotation":
                        Exclude(child, "Аннотация");
                        continue;
                    case "section":
                        if (RightsOnly(child)) { Exclude(child, "Выходные данные / авторские права"); continue; }
                        if (CleanPrefix(child, false)) return true;
                        continue;
                    case "cite": case "p":
                        if (RightsOnly(child)) { Exclude(child, "Выходные данные / авторские права"); continue; }
                        return true;
                    default:
                        // Unknown structures, poetry and ambiguous content are retained.
                        return true;
                }
            }
            return false;
        }
    }
}
