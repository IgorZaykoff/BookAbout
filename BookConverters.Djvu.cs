// Собирает страницы DjVu и привязывает текст к их координатам. Экранирование строк нужно для передачи
// текста утилитам DjVu.

using System.Globalization;
using System.Text;

namespace BookForm;

internal static partial class BookConverters
{
    private static void ConvertToDjvu(string pdf, string destination, ConversionFolder temp, CancellationToken token)
    {
        string text = temp.File("pdf-text.txt");
        ExtractText(pdf, ".pdf", text, temp.Path, token);
        var pages = Pages(text);
        Run("pdftoppm", ["-r", "144", pdf, "page"], temp.Path, token);
        var images = Directory.EnumerateFiles(temp.Path, "page-*.ppm").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (images.Length == 0) throw new InvalidDataException("PDF не содержит страниц для экспорта DjVu.");
        for (int i = 0; i < images.Length; i++)
        {
            string name = $"d{i:D6}.djvu";
            string page = temp.File(name);
            Run("c44", ["-dpi", "144", images[i], page], temp.Path, token);
            if (i < pages.Length && !string.IsNullOrWhiteSpace(pages[i]))
                AttachPageText(images[i], name, pages[i], temp, token);
            if (i == 0) Run("djvm", ["-c", destination, name], temp.Path, token);
            else Run("djvm", ["-i", destination, name], temp.Path, token);
            File.Delete(images[i]);
            File.Delete(page);
        }
    }

    // Сохраняет текстовый слой отдельно от растра страницы. Привязка к размеру исходного изображения нужна
    // для повторного чтения DjVu.
    private static void AttachPageText(string image, string name, string text, ConversionFolder temp, CancellationToken token)
    {
        using var reader = new StreamReader(image, Encoding.ASCII);
        string? kind = reader.ReadLine();
        string? size = reader.ReadLine();
        while (size?.StartsWith('#') == true) size = reader.ReadLine();
        var dimensions = (size ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (kind != "P6" || dimensions.Length != 2 ||
            !int.TryParse(dimensions[0], CultureInfo.InvariantCulture, out int width) ||
            !int.TryParse(dimensions[1], CultureInfo.InvariantCulture, out int height))
            throw new InvalidDataException("Poppler вернул неподдерживаемую растровую страницу.");
        File.WriteAllText(temp.File("page-text.txt"), $"(page 0 0 {width} {height} \"{DjvuString(text.Trim())}\")", Encoding.ASCII);
        File.WriteAllText(temp.File("djvu-script.txt"), "select 1\nset-txt page-text.txt\n", Encoding.ASCII);
        Run("djvused", ["-s", "-f", "djvu-script.txt", name], temp.Path, token);
    }

    private static string DjvuString(string text)
    {
        var quoted = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            if (b is >= 32 and < 127 && b != '"' && b != '\\') quoted.Append((char)b);
            else quoted.Append('\\').Append((char)('0' + (b >> 6))).Append((char)('0' + ((b >> 3) & 7))).Append((char)('0' + (b & 7)));
        }
        return quoted.ToString();
    }
}
