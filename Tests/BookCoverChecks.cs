// Разделяет воспроизводимые проверки на подготовленных картинках и явные команды поиска в интернете.
// Проверяет выбор и помещение изображения в библиотеку.

using System.Net;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using BookForm;

internal static class BookCoverChecks
{
    internal static async Task Run(string root)
    {
        var book = new BookDocument("sample.txt","Ночная дорога","Анна Павловна Соколова","Первый абзац.\n\nВторой абзац.","");
        string folder = ResultStore.SaveBook(root,book);
        var entry = ResultStore.Read<LibraryBook>(Path.Combine(folder,"library-book.json"));
        var jpeg = Picture();
        using var handler = new Catalogue(jpeg);
        using var http = new HttpClient(handler);
        var search = new BookCoverSearch(http);
        Test(await search.FillMissing(root,entry,default),"Поиск не сохранил совпавшее издание.");
        var stored = BookCover.Read(folder);
        Test(stored?.Source == "https://openlibrary.org/works/OL4W" && handler.Images.SequenceEqual(["/b/id/44-L.jpg"]),
            "Поиск загрузил обложку одноимённой книги другого автора.");
        Test(ShelfBook.Load(root,entry).Cover is { PixelWidth:160 } && !File.Exists(Path.Combine(folder,"source.fb2")),
            "Полка не показала загруженную обложку книги в TXT.");
        Test(!await search.FillMissing(root,entry,default) && handler.Images.Count == 1,"Обложка повторно запросилась из сети.");

        var empty = new XDocument(new XElement("FictionBook",new XElement("description",new XElement("title-info",new XElement("lang","ru")))));
        Test(stored!.AddTo(empty) && !stored.AddTo(empty),"Нарушено добавление обложки в FB2.");
        string original = Path.Combine(root,"novel.fb2");
        var fb2 = new XDocument(new XElement("FictionBook",new XElement("description",new XElement("title-info",new XElement("book-title","Книга с обложкой"))),
            new XElement("body",new XElement("section",new XElement("p","Существующая книга.")))));
        stored.AddTo(fb2);
        ResultStore.Text(original,fb2.ToString());
        var withCover = BookReader.Read(original);
        string embeddedFolder = ResultStore.SaveBook(root,withCover);
        var embedded = ResultStore.Read<LibraryBook>(Path.Combine(embeddedFolder,"library-book.json"));
        Test(!await search.FillMissing(root,embedded,default) && handler.Images.Count == 1 &&
            ShelfBook.Load(root,embedded).Cover != null && BookCover.Read(embeddedFolder) == null,
            "Встроенная обложка вызвала поиск или была заменена.");
        Test(BookCover.Create("", "", "not an image"u8.ToArray()) == null,"Некорректный ответ принят как изображение.");
        Console.WriteLine("Поиск источника, совпадение книги, обложка полки, приоритет встроенной обложки и повторное открытие проверены.");
    }

    internal static async Task Live(string root)
    {
        var book = new BookDocument("sample.txt","Путеводитель “Автостопом по Галактике”","Дуглас Ноэль Адамс","Проверочный отрывок.","");
        string folder = ResultStore.SaveBook(root,book);
        var entry = ResultStore.Read<LibraryBook>(Path.Combine(folder,"library-book.json"));
        using var http = new HttpClient();
        Test(await new BookCoverSearch(http).FillMissing(root,entry,default),"Каталог не вернул обложку.");
        var cover = BookCover.Read(folder);
        Test(cover != null && ShelfBook.Load(root,entry).Cover != null,"Реальная обложка не открылась.");
        Console.WriteLine(cover!.Source + " · " + cover.Image.Length + " bytes");
    }

    internal static async Task Apply(string library, string id, string path,string source,string imageUrl, string scratch)
    {
        var folder = LibraryCatalog.Resolve(library,Path.Combine("books",id));
        var entry = ResultStore.Read<LibraryBook>(Path.Combine(folder,"library-book.json"));
        var cover = BookCover.Create(source,imageUrl,File.ReadAllBytes(path)) ?? throw new InvalidDataException("Недопустимая обложка.");
        string sourceFile = Path.Combine(folder,"source.fb2");
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceFile)));
        if (ShelfBook.Load(library,entry).Cover == null) ResultStore.Write(BookCover.FileIn(folder),cover);
        Test(ShelfBook.Load(library,entry).Cover != null,"Обложка не отображается на полке.");
        Test(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceFile))) == hash,
            "Исходный FB2 изменился.");
        var variants = Directory.EnumerateFiles(Path.Combine(library,"library","variants"),"*.json")
            .Select(ResultStore.Read<LibraryVariant>).Where(v=>v.BookId == id && v.Status == "Готов" && v.ResultFile.Length>0).ToArray();
        foreach (var variant in variants)
        {
            var package = Fb2Export.Ensure(library,variant);
            var doc = XDocument.Load(package.RetellingPath);
            Test(doc.Descendants().Any(node=>node.Name.LocalName=="coverpage"),"Обложка отсутствует в готовом пересказе.");
            await Fb2ReaderChecks.CheckRoundTrip(package);
            ThesisPackage.Export(library,entry,variant,Path.Combine(scratch,variant.Id+".bookabout"),default);
        }
        Console.WriteLine($"Обложка полки проверена. Вариантов с обложкой и переходами: {variants.Length}.");
    }

    private static void Test(bool ok,string error)
    { if (!ok) throw new InvalidDataException(error); }

    private static byte[] Picture()
    {
        var pixels = Enumerable.Repeat((byte)130,128*190*3).ToArray();
        var source = BitmapSource.Create(128,190,96,96,PixelFormats.Bgr24,null,pixels,128*3);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    private sealed class Catalogue(byte[] jpeg) : HttpMessageHandler
    {
        internal List<string> Images { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "ast.ru") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (uri.Host == "openlibrary.org") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                {"docs":[{"key":"/works/OL2W","title":"Ночная дорога","author_name":["Иван Соколов"],"cover_i":42},
                {"key":"/works/OL3W","title":"Другая дорога","author_name":["Анна Соколова"],"cover_i":43},
                {"key":"/works/OL4W","title":"Ночная дорога","author_name":["Соколова Анна"],"cover_i":44}]}
                """) });
            if (uri.Host == "covers.openlibrary.org")
            {
                Images.Add(uri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) });
            }
            throw new InvalidOperationException("Неожиданный адрес запроса.");
        }
    }
}
