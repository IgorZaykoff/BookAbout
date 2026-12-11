// Ищет недостающую обложку по библиографическим данным. ISBN, автор и название помогают отсечь похожее
// издание перед сохранением изображения в папке книги.

using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace BookForm;

internal sealed class BookCoverSearch(HttpClient http)
{
    private sealed record Candidate(string Source, string Image);
    private const string OpenLibrary = "https://openlibrary.org";
    private const string Covers = "https://covers.openlibrary.org/b";

    // Поиск применяется к книге без обложки. Загруженные данные должны быть пригодны как изображение до
    // включения в библиотеку.
    internal async Task<bool> FillMissing(string root, LibraryBook book, CancellationToken token)
    {
        string folder = LibraryCatalog.Resolve(root,book.Folder);
        if (ShelfBook.Load(root,book).Cover != null) return false;
        string title = book.Title.Trim(), author = book.Author.Trim();
        if (title.Length is 0 or > 240 || author.Length > 240) return false;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var cancel = deadline.Token;
        try
        {
            if (ISBN(Path.Combine(folder,"source.fb2")) is {} isbn)
            {
                var edition = new Candidate(OpenLibrary+"/isbn/"+isbn,Covers+"/isbn/"+isbn+"-L.jpg?default=false");
                if (await Download(folder,edition,cancel).ConfigureAwait(false)) return true;
            }

            string query = title.Replace('’', '\''), writer = Words(author).LastOrDefault(word => word.Length >= 2) ?? "";
            bool russian = title.Any(c => c is >= 'А' and <= 'я' or 'ё' or 'Ё');
            string enc(string text) => Uri.EscapeDataString(text);
            if (russian)
            {
                var quoted = Regex.Match(query, @"^Путеводитель\s*[«“""](?<title>[^»”""]+)[»”""]$", RegexOptions.IgnoreCase);
                string publisherTitle = quoted.Success ? quoted.Groups["title"].Value : query;
                string publisher = "https://ast.ru/search/?q=" + enc(publisherTitle);
                var editions = await Try(() => SearchPublisher(publisher,publisherTitle,author,cancel),System.Array.Empty<Candidate>(),cancel).ConfigureAwait(false);
                foreach (var edition in editions.Take(2))
                    if (await Download(folder,edition,cancel).ConfigureAwait(false)) return true;
            }

            string request = OpenLibrary + "/search.json?limit=10&fields=key,title,alternative_title,author_name,cover_i,cover_edition_key" +
                "&lang=" + (russian ? "ru" : "en") + "&title=" + enc(query) + (writer.Length == 0 ? "" : "&author=" + enc(writer));
            var library = await Try(() => SearchOpenLibrary(request,title,author,cancel),System.Array.Empty<Candidate>(),cancel).ConfigureAwait(false);
            foreach (var candidate in library.Take(2))
                if (await Download(folder,candidate,cancel).ConfigureAwait(false)) return true;

            string google = "https://www.googleapis.com/books/v1/volumes?maxResults=10&printType=books&q=" +
                enc("intitle:\"" + query.Replace("\"","") + "\"" + (writer.Length == 0 ? "" : " inauthor:" + writer));
            var books = await Try(() => SearchGoogle(google,title,author,cancel),System.Array.Empty<Candidate>(),cancel).ConfigureAwait(false);
            foreach (var candidate in books.Take(2))
                if (await Download(folder,candidate,cancel).ConfigureAwait(false)) return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            AppLog.Write("book.cover.timeout",new { book.Id });
        }
        return false;
    }

    private static string? ISBN(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var reader = XmlReader.Create(file,new XmlReaderSettings
                { DtdProcessing= DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=128L*1024*1024 });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "body") break;
                if (reader.LocalName == "isbn")
                {
                    string raw = reader.ReadElementContentAsString();
                    var match = Regex.Match(raw,@"(?<!\d)(?:97[89][\d\s-]{9,22}\d|\d[\d\s-]{8,19}[\dXx])(?!\d)");
                    string value = string.Concat(match.Value.Where(c => char.IsAsciiDigit(c) || c is 'X' or 'x')).ToUpperInvariant();
                    if (value.Length is 10 or 13) return value;
                    break;
                }
            }
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
        { AppLog.Write("book.cover.isbn.failed",error:e); }
        return null;
    }

    private async Task<Candidate[]> SearchPublisher(string url, string title, string author,CancellationToken token)
    {
        string html = System.Text.Encoding.UTF8.GetString(await Bytes(url,1024*1024,token).ConfigureAwait(false));
        var candidates = new List<Candidate>();
        foreach (string card in Regex.Split(html, @"<div\s+class=""card card--mini\b"))
        {
            var name = Regex.Match(card, @"<a\s+class=""card__title[^""]*""\s+href=""(?<path>/book/[a-z0-9-]+/)"">(?<name>[^<]+)</a>");
            var writer = Regex.Match(card, @"<p\s+class=""card__text[^""]*"">(?<name>[^<]+)</p>");
            if (!name.Success || !writer.Success || !Matches(title,author,
                [System.Net.WebUtility.HtmlDecode(name.Groups["name"].Value)],
                [System.Net.WebUtility.HtmlDecode(writer.Groups["name"].Value)])) continue;
            var image = Regex.Match(card, @"src=""(?<src>https://cdn\.ast\.ru/[a-zA-Z0-9/_-]+/cover1__w\d+\.jpg)""");
            if (image.Success) candidates.Add(new("https://ast.ru"+name.Groups["path"].Value,image.Groups["src"].Value));
        }
        return candidates.DistinctBy(c=>c.Image).ToArray();
    }

    private async Task<Candidate[]> SearchOpenLibrary(string url, string title, string author,CancellationToken token)
    {
        using var json = JsonDocument.Parse(await Bytes(url,1024*1024,token).ConfigureAwait(false));
        return Array(json.RootElement,"docs").Where(doc =>
            Matches(title,author,[Text(doc,"title"),.. Strings(doc,"alternative_title")],Strings(doc,"author_name")))
            .Where(doc=> doc.TryGetProperty("cover_i",out var cover) && cover.ValueKind == JsonValueKind.Number &&
                cover.TryGetInt64(out long id) && id > 0)
            .Select(doc=> new Candidate(OpenLibrary + "/" + Text(doc,"key").TrimStart('/'),
                Covers + "/id/" + doc.GetProperty("cover_i").GetInt64() + "-L.jpg?default=false"))
            .DistinctBy(candidate=>candidate.Image).ToArray();
    }

    private async Task<Candidate[]> SearchGoogle(string url, string title, string author,CancellationToken token)
    {
        using var json = JsonDocument.Parse(await Bytes(url,1024*1024,token).ConfigureAwait(false));
        var matches = new List<Candidate>();
        foreach (var item in Array(json.RootElement,"items"))
        {
            if (!item.TryGetProperty("volumeInfo",out var info) ||
                !Matches(title,author,[Text(info,"title"),Text(info,"title")+" "+Text(info,"subtitle")],Strings(info,"authors")) ||
                !info.TryGetProperty("imageLinks",out var links)) continue;
            string id = Text(item,"id");
            string image = Text(links,"thumbnail");
            if (Regex.IsMatch(id,@"^[A-Za-z0-9_-]+$") &&
                Uri.TryCreate(image,UriKind.Absolute,out var uri) && uri.Host is "books.google.com" or "books.googleusercontent.com")
                matches.Add(new("https://books.google.com/books?id="+id,new UriBuilder(uri) { Scheme="https", Port=-1 }.Uri.AbsoluteUri));
        }
        return matches.ToArray();
    }

    internal static bool Matches(string title, string author, string[] titles, string[] authors)
    {
        string wanted = Key(title);
        if (!titles.Any(value=> Key(value) == wanted)) return false;
        var names = Words(author).Distinct().ToArray();
        if (names.Length == 0) return false;
        return authors.Any(candidate =>
        {
            var source = Words(candidate).Distinct().ToArray();
            return source.Intersect(names).Count() >= Math.Min(2,names.Length) &&
                (names.Length > 1 || source.Length == 1);
        });
    }

    private async Task<bool> Download(string folder, Candidate candidate, CancellationToken token)
    {
        return await Try(async () =>
        {
            byte[] data = await Bytes(candidate.Image,BookCover.MaximumBytes,token).ConfigureAwait(false);
            var cover = BookCover.Create(candidate.Source,candidate.Image,data);
            if (cover == null) return false;
            token.ThrowIfCancellationRequested();
            ResultStore.Write(BookCover.FileIn(folder),cover);
            return true;
        },false,token).ConfigureAwait(false);
    }

    private async Task<byte[]> Bytes(string url,int maximum,CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd("BookAbout/1.0 (desktop ebook reader)");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("Файл обложки слишком велик.");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer,timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > maximum) throw new InvalidDataException("Файл обложки слишком велик.");
            output.Write(buffer,0,read);
        }
        return output.ToArray();
    }

    private static async Task<T> Try<T>(Func<Task<T>> operation,T fallback,CancellationToken token)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or IOException or System.Text.Json.JsonException or
            InvalidDataException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException or
            System.Runtime.InteropServices.COMException ||
            e is OperationCanceledException && !token.IsCancellationRequested)
        {
            AppLog.Write("book.cover.search.unavailable",error:e);
            return fallback;
        }
    }

    private static string[] Words(string value) => Key(value).Split(' ',StringSplitOptions.RemoveEmptyEntries);
    private static string Key(string value) => Regex.Replace(value.Normalize().ToLowerInvariant().Replace('ё','е'),@"[^\p{L}\p{N}]+"," ").Trim();
    private static string Text(JsonElement element,string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name,out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    private static JsonElement[] Array(JsonElement element,string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name,out var field) && field.ValueKind == JsonValueKind.Array ? field.EnumerateArray().ToArray() : [];
    private static string[] Strings(JsonElement element,string name) => Array(element,name).Where(x=>x.ValueKind == JsonValueKind.String)
        .Select(x=>x.GetString()!).ToArray();
}
