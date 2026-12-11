// Записывает и открывает пакет .thesis с оригиналом, тезисами и адресами переходов. При открытии
// проверяет допустимость содержимого архива и размещения записей.

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BookForm;

internal sealed class ThesisPackage(string folder, ReaderPackage files) : IDisposable
{
    internal const string Extension = ".thesis";
    private const string LegacyExtension = ".bookabout";
    private static readonly string[] StandardNames = ["transcript.fb2", "theses.fb2", "links.json"];
    private static readonly string[] LegacyNames = ["original.fb2", "retelling.fb2", "links.json"];
    private const long EntryLimit = 64L * 1024 * 1024;
    private const long TotalLimit = 112L * 1024 * 1024;
    internal ReaderPackage Files { get; } = files;

    internal static bool Matches(string path) => Path.GetExtension(path).ToLowerInvariant() is Extension or LegacyExtension;

    internal static bool FitsEntries(IEnumerable<long> sizes)
    {
        long remaining = TotalLimit;
        foreach (long size in sizes)
        {
            if (size <= 0 || size > EntryLimit || size > remaining) return false;
            remaining -= size;
        }
        return true;
    }

    // Перед записью рассчитывается согласованная пара документов. Публикация архива завершает переносимую
    // редакцию только после записи вложений.
    internal static void Export(string root, LibraryBook book, LibraryVariant variant, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (variant.BookId != book.Id || variant.Status != "Готов" || variant.ResultFile.Length == 0)
            throw new InvalidDataException("Выберите готовый вариант этой книги.");
        var result = LibraryCatalog.IsThesisAttempt(variant) || variant.Method == ReaderEditions.Method ? null : LibraryCatalog.OpenResult(root, variant);
        if (result != null && !ResultReadiness.Ready(result))
            throw new InvalidDataException("Сохранённый вариант ещё не готов.");
        var package = Fb2Export.Ensure(root, variant, result);
        bool legacy = Path.GetExtension(destination).Equals(LegacyExtension, StringComparison.OrdinalIgnoreCase);
        string[] names = legacy ? LegacyNames : StandardNames;
        var manifest = JsonNode.Parse(ResultStore.ReadText(package.ManifestPath),
            new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
            ?? throw new InvalidDataException("Повреждён файл связей.");
        manifest["originalPath"] = names[0];
        manifest["retellingPath"] = names[1];
        byte[] links = JsonSerializer.SerializeToUtf8Bytes(manifest);
        long originalSize = new FileInfo(package.OriginalPath).Length;
        long thesisSize = new FileInfo(package.RetellingPath).Length;
        if (!FitsEntries([originalSize, thesisSize, links.Length]))
            throw new InvalidDataException("Книга превышает допустимый для тезис-файла объём.");
        byte[]? withCover = legacy ? null : Fb2Export.PortableOriginalWithCover(package.OriginalPath, LibraryCatalog.Resolve(root, book.Folder));
        if (withCover != null && !FitsEntries([withCover.Length, thesisSize, links.Length])) withCover = null;
        string target = Path.GetFullPath(destination);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                if (withCover == null) zip.CreateEntryFromFile(package.OriginalPath, names[0]);
                else
                {
                    using var original = zip.CreateEntry(names[0]).Open();
                    original.Write(withCover);
                }
                token.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(package.RetellingPath, names[1]);
                token.ThrowIfCancellationRequested();
                using var map = zip.CreateEntry(names[2]).Open();
                map.Write(links);
            }
            token.ThrowIfCancellationRequested();
            if (new FileInfo(temporary).Length > EntryLimit)
                throw new InvalidDataException("Тезис-файл превышает предел 64 МиБ.");
            // Публикуем законченную копию. Если упаковка или проверка отмены прервалась раньше, прежний файл по
            // адресу назначения сохраняется.
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    // Содержимое архива трактуется как внешний ввод. Для каждого нужного файла проверяются имя и размер,
    // затем документы открываются из локальной папки пакета.
    internal static ThesisPackage Open(string root, string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > EntryLimit) throw new InvalidDataException("Тезис-файл превышает предел 64 МиБ.");
        using var zip = ZipFile.OpenRead(path);
        // Ранние пакеты использовали другую пару имён FB2. Выбор схемы имён выполняется один раз для всего
        // архива.
        string[] names = zip.GetEntry(StandardNames[0]) != null ? StandardNames : LegacyNames;
        var entries = names.Select(zip.GetEntry).ToArray();
        if (zip.Entries.Count != names.Length || entries.Any(entry => entry is null) ||
            !FitsEntries(entries.Select(entry => entry!.Length)))
            throw new InvalidDataException("Ожидается тезис-файл с оригиналом, тезисами и файлом связей.");

        string directory = Path.Combine(root, "reader-imports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var package = new ThesisPackage(directory, new ReaderPackage(Path.Combine(directory, names[0]),
            Path.Combine(directory, names[1]), Path.Combine(directory, names[2]), []));
        try
        {
            Extract(entries[0]!, package.Files.OriginalPath, token);
            Extract(entries[1]!, package.Files.RetellingPath, token);
            Extract(entries[2]!, package.Files.ManifestPath, token);
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    // Ограничение на объём должно действовать при копировании распакованного содержимого. Это важно также
    // при отмене чтения большого файла.
    private static void Extract(ZipArchiveEntry entry, string destination, CancellationToken token)
    {
        using var source = entry.Open();
        using var output = new FileStream(destination, FileMode.CreateNew);
        long remaining = entry.Length;
        var buffer = new byte[81920];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (count == 0) throw new InvalidDataException("Файл внутри пакета оборван.");
            output.Write(buffer, 0, count);
            remaining -= count;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("Некорректный размер файла в пакете.");
    }

    public void Dispose()
    {
        try
        {
            File.Delete(Files.OriginalPath);
            File.Delete(Files.RetellingPath);
            File.Delete(Files.ManifestPath);
            if (Directory.Exists(folder)) Directory.Delete(folder);
        }
        catch (IOException error) { AppLog.Write("thesis.package.cleanup.failed", error: error); }
        catch (UnauthorizedAccessException error) { AppLog.Write("thesis.package.cleanup.failed", error: error); }
    }
}
