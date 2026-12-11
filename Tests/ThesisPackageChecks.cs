// Проверяет переносимый пакет .thesis после записи и повторного открытия. Согласованность оригинала,
// ссылок и текста важна именно на стороне читателя.

using System.IO.Compression;
using System.Reflection;
using System.Xml.Linq;
using BookForm;

internal static class ThesisPackageChecks
{
    // Открывает результат через переносимый формат и проверяет его состав. Для связанной редакции важен
    // переход в обе стороны после распаковки.
    internal static async Task Run(string output, string library, string variantId, string summaryAssembly)
    {
        var variant = ResultStore.Read<LibraryVariant>(Path.Combine(library, "library", "variants", variantId + ".json"));
        string bookFolder = Path.Combine(library, "books", variant.BookId);
        var book = ResultStore.Read<LibraryBook>(Path.Combine(bookFolder, "library-book.json"));
        string export = Path.Combine(output, "BookAbout.thesis");
        ThesisPackage.Export(library, book, variant, export, default);
        using (var zip = ZipFile.OpenRead(export))
            Require(zip.Entries.Select(entry => entry.FullName).ToHashSet().SetEquals(["transcript.fb2", "theses.fb2", "links.json"]),
                "Экспорт отличается от структуры пакета Summary.");
        using (var package = ThesisPackage.Open(output, export, default))
        {
            var files = package.Files;
            var map = RetellingProtocol.Parse<ReaderTraceManifest>(ResultStore.ReadText(files.ManifestPath));
            Require(map is { OriginalPath: "transcript.fb2", RetellingPath: "theses.fb2" }, "Файл связей указывает старые имена.");
            string source = Path.Combine(bookFolder, "source.fb2");
            var sourceCover = File.Exists(source) ? BookCover.Embedded(XDocument.Load(source)) : null;
            if (sourceCover != null)
                Require(BookCover.Embedded(XDocument.Load(files.OriginalPath))?.Image.SequenceEqual(sourceCover.Image) == true,
                    "При экспорте потеряна встроенная обложка оригинала.");
            await Fb2ReaderChecks.CheckRoundTrip(files);
        }

        string legacy = Path.Combine(output, "BookAbout.bookabout");
        ThesisPackage.Export(library, book, variant, legacy, default);
        using (var package = ThesisPackage.Open(output, legacy, default))
            await Fb2ReaderChecks.CheckRoundTrip(package.Files);

        var summary = Assembly.LoadFrom(Path.GetFullPath(summaryAssembly));
        var summaryPackage = summary.GetType("Summary.ThesisPackage", throwOnError: true)!;
        using ((IDisposable)summaryPackage.GetMethod("Open")!.Invoke(null, [export])!)
        {
            Console.WriteLine("Сборка Summary открыла тезис-файл BookAbout.");
        }

        var fragmentType = summary.GetType("Summary.SpeechFragment", throwOnError: true)!;
        var fragments = Array.CreateInstance(fragmentType, 1);
        fragments.SetValue(Activator.CreateInstance(fragmentType, TimeSpan.Zero, TimeSpan.FromSeconds(15),
            "Сначала измеряют давление. Затем проверяют температуру.", null, "Измерения",
            new[] { "Давление измеряют первым.", "Температуру проверяют после давления." }), 0);
        var episode = Activator.CreateInstance(summary.GetType("Summary.Episode", throwOnError: true)!,
            Guid.Parse("e5cc0cb0-71e9-46c7-a891-4c85dc19d8c9"), "fixture.wav", "Проверка формата Summary",
            DateTimeOffset.UnixEpoch, fragments, null, null);
        string fromSummary = Path.Combine(output, "Summary.thesis");
        summary.GetType("Summary.ReaderExport", throwOnError: true)!.GetMethod("Save")!
            .Invoke(null, [episode, fromSummary, null, false, true]);
        using (var package = ThesisPackage.Open(output, fromSummary, default))
            await Fb2ReaderChecks.CheckRoundTrip(package.Files);
        Console.WriteLine("Ридер Windows проверил переходы в обе стороны для .thesis из BookAbout и Summary и для старого .bookabout.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
