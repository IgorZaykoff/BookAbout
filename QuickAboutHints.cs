// Подбирает сведения для быстрого обзора из уже имеющейся карты и текста. Выборка охватывает книгу,
// чтобы обзор мог учитывать поздние события.

namespace BookForm;

internal static class QuickAboutHints
{
    internal sealed record PlotThread(string Label,string[] Excerpts);
    internal sealed record Hints(PlotThread[]? Plot, string[]? Theses);

    internal static Hints? Saved(string root, string bookId)
    {
        string entries = Path.Combine(root,"library","variants");
        if (!Directory.Exists(entries)) return null;
        string bookFolder = Path.GetFullPath(Path.Combine(root,"books",bookId));
        try
        {
            var variants = Directory.EnumerateFiles(entries,"*.json").Select(path =>
            {
                try { return ResultStore.Read<LibraryVariant>(path); }
                catch (Exception error) when (error is IOException or System.Text.Json.JsonException) { return null; }
            }).OfType<LibraryVariant>().Where(v => v.BookId == bookId && v.Status == "Готов")
                .OrderByDescending(v => v.UpdatedUtc).ToArray();
            foreach (var variant in variants)
            {
                if (LibraryCatalog.IsThesisAttempt(variant))
                {
                    var edition = ReaderEditions.Read(Fb2Export.Ensure(root,variant));
                    var rows = edition.Rows.Where(r=>r.Link.Role == "thesis" && r.Link.SourceIds.Length > 0).ToArray();
                    var sample = Sample(rows,6).Select(row=>Short(row.Text,230)).ToArray();
                    if (sample.Length > 0) return new(null,sample);
                }
                if (variant.Method is not (SceneRetelling.CompactMethod or "retelling-significance") ||
                    string.IsNullOrEmpty(variant.RunFolder)) continue;
                string run = LibraryCatalog.Resolve(root,variant.RunFolder);
                if (!run.StartsWith(bookFolder+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) continue;
                string map = SceneRetelling.MapPath(run,variant.Method == SceneRetelling.CompactMethod);
                if (!File.Exists(map)) continue;
                var plot = FromMap(ResultStore.Read<SceneMap>(map));
                if (plot.Length > 0) return new(plot,null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Text.Json.JsonException or System.Xml.XmlException or ArgumentException)
        {
            AppLog.Write("quick-about.saved-hints.unavailable",new {bookId},error);
        }
        return null;
    }

    internal static PlotThread[] FromMap(SceneMap map)
    {
        var scenes = map.Scenes.Where(n=>!string.IsNullOrWhiteSpace(n.Event)).OrderBy(n=>n.Id).ToArray();
        var named = scenes.Where(n=>!string.IsNullOrWhiteSpace(n.Thread))
            .GroupBy(n=>n.Thread.Trim(),StringComparer.CurrentCultureIgnoreCase)
            .Where(group=>group.Count()>1)
            .OrderByDescending(group=>group.Count()).ThenBy(group=>group.First().Id).Take(4)
            .Select(group=>new PlotThread(Short(group.Key,70), Sample(group.ToArray(),3).Select(SceneText).ToArray()))
            .ToArray();
        return named.Length > 0 ? named : scenes.Length > 0 ?
            [new("Эпизоды в порядке чтения",Sample(scenes,6).Select(SceneText).ToArray())] : [];
    }

    private static string SceneText(SceneNote scene) => Short(scene.Event +
        (string.IsNullOrWhiteSpace(scene.Perspective) ? "" : " · " + scene.Perspective),180);

    private static IEnumerable<T> Sample<T>(T[] values,int maximum) => values.Length <= maximum ? values :
        Enumerable.Range(0,maximum).Select(i=>values[i*(values.Length-1)/(maximum-1)]);

    private static string Short(string value,int max) => value[..Math.Min(value.Length,max)].Trim();
}
