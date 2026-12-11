// Проверяет структуру сохранённой книги до передачи в библиотеку. Обработку эпиграфа выполняет при
// подготовке текста, чтобы последующие этапы работали с общими координатами.

namespace BookForm;

internal static class BookImport
{
    internal static (BookDocument Book, string Folder) Load(string root, string path, bool savedLibraryBook, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var book = savedLibraryBook ? ResultStore.Read<BookDocument>(path) : BookReader.Read(path, token);
        ValidateLoadedBook(book);
        string id = TextIndex.For(book).BookId;
        token.ThrowIfCancellationRequested();
        if (!savedLibraryBook) return (book, ResultStore.SaveBook(root, book));
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Path.GetFileName(path).Equals("book.json", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(folder).Equals(id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Сохранённая книга не соответствует своей папке.");
        return (book, folder);
    }

    internal static string WithOpeningEpigraph(string root, string source, string originalPath)
    {
        var book = BookReader.ReadCanonical(source,originalPath,includeOpeningEpigraph:true) with
            { ConvertedFb2 = File.ReadAllBytes(source) };
        ValidateLoadedBook(book);
        return ResultStore.SaveBook(root,book);
    }

    // Проверяет согласованность сохранённой структуры до показа формы. Это защищает диапазоны абзацев и
    // переходы к исходнику при открытии старых записей.
    private static void ValidateLoadedBook(BookDocument book)
    {
        if(book.Path==null||book.Title==null||book.Author==null||book.Text==null||book.Notes==null)
            throw new InvalidDataException("В сохранённой книге отсутствуют обязательные поля.");
        int end=0;
        if(book.Paragraphs!=null&&book.Boundaries!=null){
            foreach(var p in book.Paragraphs){
                if(p==null||p.Chapter==null||p.Start<end||p.End<=p.Start||p.End>book.Text.Length)
                    throw new InvalidDataException("В сохранённой книге нарушены адреса абзацев.");
                end=p.End;
            }
            if(book.Boundaries.Any(b=>b==null||b.Kind==null||b.Name==null||b.Position<0||b.Position>book.Text.Length))
                throw new InvalidDataException("В сохранённой книге нарушены адреса границ.");
        }
        var starts=new HashSet<int>();
        foreach(var p in book.Formatting??[])
            if(p==null||p.Kind==null||p.Start<0||p.End<p.Start||p.End>book.Text.Length||!starts.Add(p.Start)||p.Runs==null||
                p.Runs.Any(r=>r==null||r.Start<0||r.Length<0||(long)r.Start+r.Length>p.End-p.Start))
                throw new InvalidDataException("В сохранённой книге нарушены адреса форматирования.");
        if(book.ImportCleanup is {} cleanup&&(cleanup.Parts==null||cleanup.Parts.Any(p=>p==null)))
            throw new InvalidDataException("В сохранённой книге повреждены сведения об очистке импорта.");
    }

}
