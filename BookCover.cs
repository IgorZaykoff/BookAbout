// Извлекает обложку из книги, готовит миниатюру полки и переносит изображение при экспорте. Встроенный
// ресурс и картинка для интерфейса используются в разных размерах.

using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace BookForm;

internal sealed record BookCover(string Source, string ImageUrl, string MediaType, byte[] Image)
{
    internal const int MaximumBytes = 3 * 1024 * 1024;
    internal static string FileIn(string folder) => Path.Combine(folder, "cover.json");

    internal static BookCover? Read(string folder)
    {
        string path = FileIn(folder);
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length > MaximumBytes * 2L) return null;
            var cover = ResultStore.Read<BookCover>(path);
            return cover.Image is { Length: > 0 and <= MaximumBytes } && cover.MediaType is "image/jpeg" or "image/png" ? cover : null;
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            AppLog.Write("book.cover.read.failed", error: error);
            return null;
        }
    }

    internal static BookCover? Create(string source, string url, byte[] data)
    {
        if (data.Length < 8 || data.Length > MaximumBytes) return null;
        string? type = data.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff }) ? "image/jpeg" :
            data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png" : null;
        if (type == null) return null;
        // Read dimensions before creating a decoded bitmap from internet data.
        using var stream = new MemoryStream(data, writable: false);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if (frame.PixelWidth < 100 || frame.PixelHeight <= frame.PixelWidth ||
            frame.PixelWidth > 4000 || frame.PixelHeight > 6000) return null;
        return new(source, url, type, data);
    }

    internal BitmapSource ShelfImage()
    {
        using var stream = new MemoryStream(Image, writable:false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 160;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal static BookCover? Embedded(XDocument document)
    {
        if (document.Root is not { } root) return null;
        XNamespace ns = root.Name.Namespace;
        var cover = root.Element(ns + "description")?.Element(ns + "title-info")?.Element(ns + "coverpage");
        if (cover == null) return null;
        var ids = cover.Elements(ns + "image").SelectMany(image => image.Attributes())
            .Where(attribute => attribute.Name.LocalName == "href").Select(attribute => attribute.Value.TrimStart('#'))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var binary in root.Elements(ns + "binary"))
        {
            string? id = (string?)binary.Attribute("id"), media = (string?)binary.Attribute("content-type");
            if (id == null || !ids.Contains(id) || media is not ("image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp")) continue;
            string encoded = binary.Value;
            if (encoded.Length is 0 or > 24 * 1024 * 1024) continue;
            try
            {
                byte[] bytes = Convert.FromBase64String(encoded);
                if (bytes.Length is > 0 and <= 16 * 1024 * 1024) return new("", "", media, bytes);
            }
            catch (FormatException) { }
        }
        return null;
    }

    internal bool AddTo(XDocument document)
    {
        if (document.Root is not {} root) return false;
        XNamespace ns = root.Name.Namespace;
        XNamespace link = "http://www.w3.org/1999/xlink";
        var title = root.Element(ns+"description")?.Element(ns+"title-info");
        if (title == null) return false;
        var old = title.Element(ns+"coverpage");
        var embedded = old?.Elements(ns+"image").SelectMany(image => image.Attributes()
            .Where(attr => attr.Name.LocalName == "href")).Select(attr=>attr.Value.TrimStart('#')).ToArray() ?? [];
        if (root.Elements(ns+"binary").Any(binary => embedded.Contains((string?)binary.Attribute("id"),StringComparer.Ordinal) &&
            !string.IsNullOrWhiteSpace(binary.Value))) return false;

        string id = "bookabout-cover-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Image))[..12].ToLowerInvariant();
        var existing = root.Elements(ns+"binary").FirstOrDefault(binary => (string?)binary.Attribute("id") == id);
        var cover = new XElement(ns+"coverpage", new XElement(ns+"image", new XAttribute(link+"href","#"+id)));
        if (old != null) old.ReplaceWith(cover);
        else if (title.Elements().FirstOrDefault(element => element.Name.LocalName is "lang" or "src-lang" or "translator" or "sequence") is {} next)
            next.AddBeforeSelf(cover);
        else title.Add(cover);
        if (existing == null)
            root.Add(new XElement(ns+"binary",new XAttribute("id",id),new XAttribute("content-type",MediaType),Convert.ToBase64String(Image)));
        return true;
    }
}
