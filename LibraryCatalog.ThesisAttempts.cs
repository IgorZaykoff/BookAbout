// Регистрирует попытки подготовки тезисов как отдельные редакции. Запись связана с книгой, маршрутом и
// папкой конкретной попытки.

using System.Xml.Linq;

namespace BookForm;

public static partial class LibraryCatalog
{
    internal const string GraphTheses = "workspace-graph";
    internal const string FragmentTheses = "workspace-fragments";
    internal static bool IsThesisAttempt(LibraryVariant variant) => variant.Method is GraphTheses or FragmentTheses;

    // Фиксирует происхождение новой попытки до записи её результатов. Это отделяет историю запусков от
    // текущего состояния рабочей вкладки.
    internal static LibraryVariant BeginThesisAttempt(string root, string bookId, bool graph,
        LibraryStage writer, string parameters)
    {
        string id = ResultStore.Hash(Guid.NewGuid().ToString("N"));
        string folder = ThesisAttemptFolder(root, bookId, id);
        var attempt = new LibraryVariant(id, bookId, graph ? GraphTheses : FragmentTheses, "workspace-theses",
            [writer], Relative(root, folder), "", "", "workspace-attempt-1", 0, "Начата", DateTime.UtcNow)
        { AttemptParameters = parameters };
        lock (Gate)
        {
            Directory.CreateDirectory(folder);
            SaveEntry(root, attempt);
        }
        return attempt;
    }

    internal static void SaveThesisAttempt(string root, LibraryVariant attempt, LibraryStage writer,
        string status, string step, ReaderPackage? package = null)
    {
        string folder = ThesisAttemptFolder(root, attempt.BookId, attempt.Id);
        lock (Gate)
        {
            if (IsRemoved(root, attempt.Id)) return;
            string result = "";
            int characters = 0;
            if (package != null)
            {
                var manifest = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
                if (manifest.BookId != attempt.BookId || manifest.Links.Length == 0)
                    throw new InvalidDataException("Связи пересказа не соответствуют попытке.");
                string left = Path.Combine(folder, "original.fb2");
                string right = Path.Combine(folder, "retelling.fb2");
                File.Copy(package.OriginalPath, left, overwrite: true);
                File.Copy(package.RetellingPath, right, overwrite: true);
                characters = XDocument.Load(right).Descendants(Fb2Namespace + "p")
                    .Where(p => p.Ancestors(Fb2Namespace + "body").Any()).Sum(p => p.Value.Length);
                if (characters == 0) throw new InvalidDataException("Сохранённый результат не содержит читаемого текста.");
                if (status == "Не завершена") status = "Частично проверена";
                string links = Path.Combine(folder, "links.json");
                ResultStore.Write(links, manifest with { OriginalPath = "original.fb2", RetellingPath = "retelling.fb2" });
                result = Relative(root, links);
            }
            SaveEntry(root, attempt with
            {
                Stages = [writer], Status = status, AttemptStep = step, ResultFile = result, Characters = characters
            });
        }
    }

    private static readonly XNamespace Fb2Namespace = "http://www.gribuser.ru/xml/fictionbook/2.0";

    private static string ThesisAttemptFolder(string root, string bookId, string id) =>
        Path.Combine(BookFolder(root, bookId), "reader", CheckedId(id));

    internal static ReaderPackage OpenThesisAttempt(string root, LibraryVariant variant)
    {
        string folder = ThesisAttemptFolder(root, variant.BookId, variant.Id);
        string left = Path.Combine(folder, "original.fb2");
        string right = Path.Combine(folder, "retelling.fb2");
        string links = Path.Combine(folder, "links.json");
        if (variant.ResultFile.Length == 0 || !File.Exists(left) || !File.Exists(right) || !File.Exists(links))
            throw new InvalidDataException("Сохранённый пересказ недоступен.");
        return new(left, right, links, []);
    }
}
