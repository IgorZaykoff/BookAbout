// Удаляет выбранную книгу или версию с проверкой принадлежности путей библиотеке. Изменения файлов
// согласуются с обновлением каталога.

namespace BookForm;

public static partial class LibraryCatalog
{
    // Проверяет идентификатор перед построением библиотечного пути. Это важно при удалении записи,
    // прочитанной с диска.
    static string CheckedId(string? id)=>id is {Length:64}&&id.All(c=>char.IsAsciiHexDigit(c))?id:throw new InvalidDataException("Неверный идентификатор библиотеки.");
    static string RemovedPath(string root,string id)=>Path.Combine(root,"library","removed",CheckedId(id)+".json");
    static bool IsRemoved(string root,string id)=>File.Exists(RemovedPath(root,id));
    static string EntryPath(string root,string id)=>Path.Combine(root,"library","variants",CheckedId(id)+".json");
    static string EntryBackupPath(string root, string id) => Resolve(root, Path.Combine("library", "variant-recovery", CheckedId(id) + ".json"));
    static string BookFolder(string root,string bookId)=>Resolve(root,Path.Combine("books",CheckedId(bookId)));
    static FileStream DeleteGuard(string root)=>new(Path.Combine(root,"processing.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    static LibraryVariant[] SavedEntries(string root)
    {
        string folder=Path.Combine(root,"library","variants");
        return Directory.Exists(folder)?Directory.EnumerateFiles(folder,"*.json").Select(ReadVariant).ToArray():[];
    }
    // Metadata must never redirect a delete to an original file or another book.
    static string OwnedResult(string root,LibraryVariant entry)
    {
        string path=Resolve(root,entry.ResultFile),book=BookFolder(root,entry.BookId);
        if(!path.StartsWith(book+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Результат находится вне папки выбранной книги.");
        CheckNoLinks(root,path);return path;
    }
    static void CheckNoLinks(string root,string path)
    {
        string boundary=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        for(string? current=path;current!=null;current=Path.GetDirectoryName(current)){
            if((Directory.Exists(current)||File.Exists(current))&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Удаление через ссылку на другую папку запрещено.");
            if(current.Equals(boundary,StringComparison.OrdinalIgnoreCase))return;
        }
        throw new InvalidDataException("Путь удаления выходит за папку данных.");
    }
    static string SnapshotPath(string root,string relative)
    {
        string path=Resolve(root,relative),folder=Resolve(root,Path.Combine("library","results"));
        if(!string.Equals(Path.GetDirectoryName(path),folder,StringComparison.OrdinalIgnoreCase)||Path.GetExtension(path)!=".json")throw new InvalidDataException("Неверный путь сохранённого текста.");
        CheckedId(Path.GetFileNameWithoutExtension(path));CheckNoLinks(root,path);return path;
    }
    static void RemoveUnusedSnapshots(string root,IEnumerable<LibraryVariant> removed)
    {
        var used=SavedEntries(root).Select(v=>v.SnapshotFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(string relative in removed.Select(v=>v.SnapshotFile).Where(p=>p.Length>0).Distinct(StringComparer.OrdinalIgnoreCase))
            if(!used.Contains(relative)){string path=SnapshotPath(root,relative);if(File.Exists(path))File.Delete(path);}
    }
    public static void DeleteVariant(string root,string id)
    {
        lock(Gate){using var guard=DeleteGuard(root);
            string manifest=EntryPath(root,id);var entry=ReadVariant(manifest);
            if(entry.Id!=id)throw new InvalidDataException("Запись варианта изменилась. Обновите библиотеку.");
            string? result=entry.ResultFile.Length>0?OwnedResult(root,entry):null;
            string? snapshot=entry.SnapshotFile.Length>0?SnapshotPath(root,entry.SnapshotFile):null;
            CheckNoLinks(root, EntryBackupPath(root, id));
            // A saved revision can share its working path with newer revisions. Only remove an exact match.
            bool removeResult=result!=null&&File.Exists(result)&&(snapshot==null||File.Exists(snapshot)&&ResultStore.ReadText(result)==ResultStore.ReadText(snapshot));
            // Exclude imported history and shared analysis from automatic rediscovery. A new explicit run can publish it again.
            ResultStore.Write(RemovedPath(root,id),new{entry.BookId,entry.Id,RemovedUtc=DateTime.UtcNow});
            if(removeResult){
                if(Path.GetFileName(result)=="result.json"){
                    string textFile=Path.Combine(Path.GetDirectoryName(result!)!,"retelling.txt");
                    if(File.Exists(textFile)){var saved=ResultStore.Read<RetellingResult>(result!);if(ResultStore.ReadText(textFile)==saved.Text){CheckNoLinks(root,textFile);File.Delete(textFile);}}
                }
                File.Delete(result!);
            }
            DeleteEntry(root, id);
            RemoveUnusedSnapshots(root,[entry]);
            string reader=Resolve(root,Path.Combine("books",CheckedId(entry.BookId),"reader",CheckedId(entry.Id)));CheckNoLinks(root,reader);if(Directory.Exists(reader))Directory.Delete(reader,true);
        }
    }
    static void DeleteEntry(string root, string id)
    {
        string backup = EntryBackupPath(root, id);
        if (File.Exists(backup)) File.Delete(backup);
        File.Delete(EntryPath(root, id));
    }

    internal static string BookExperimentsFolder(string root, string bookId) =>
        Resolve(root, Path.Combine("experiments", "entities", CheckedId(bookId)));

    public static void DeleteBook(string root,LibraryBook book)
    {
        lock(Gate){using var guard=DeleteGuard(root);
            string folder=BookFolder(root,book.Id);
            if(!string.Equals(folder,Resolve(root,book.Folder),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Папка не принадлежит выбранной книге.");
            string experiments = BookExperimentsFolder(root, book.Id);
            CheckNoLinks(root, folder);
            CheckNoLinks(root, experiments);
            var entries=SavedEntries(root).Where(v=>v.BookId==book.Id).ToArray();
            foreach (var entry in entries)
            {
                CheckNoLinks(root, EntryBackupPath(root, entry.Id));
                if (entry.SnapshotFile.Length > 0) SnapshotPath(root, entry.SnapshotFile);
            }
            // The resolved target is exactly data/books/<book id>; the external source path is never deleted.
            // Remove private experiment data while the book remains visible for a retry if cleanup fails.
            if (Directory.Exists(experiments)) Directory.Delete(experiments, true);
            foreach (var entry in entries) DeleteEntry(root, entry.Id);
            RemoveUnusedSnapshots(root,entries);
            string removed=Path.Combine(root,"library","removed");
            if(Directory.Exists(removed))foreach(string path in Directory.EnumerateFiles(removed,"*.json")){
                using var doc=System.Text.Json.JsonDocument.Parse(ResultStore.ReadText(path));
                if(doc.RootElement.GetProperty("BookId").GetString()==book.Id)File.Delete(path);
            }
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
