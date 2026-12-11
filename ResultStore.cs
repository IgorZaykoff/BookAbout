// Задаёт адреса и операции чтения и записи рабочих артефактов. Идентичность книги и способ публикации
// файлов важны для безопасного продолжения обработки.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BookForm;

public static class ResultStore
{
    internal static string SettingsFolder => Environment.GetEnvironmentVariable("BOOKABOUT_SETTINGS_ROOT") is { Length: > 0 } path
        ? Path.GetFullPath(path) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BookAbout");
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string DefaultRoot => Path.GetFullPath(Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT") is {Length:>0} root?root:Path.Combine(AppContext.BaseDirectory,"..","data"));
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string BookId(BookDocument book) => Hash(JsonSerializer.Serialize(new
        { BookStructure.Version, book.Title, book.Author, book.Text, book.Notes, Structure = BookStructure.For(book) }));
    public static string SaveBook(string root, BookDocument book)
    {
        var folder = Path.Combine(root, "books", BookId(book));
        if (!File.Exists(Path.Combine(folder, "book.json"))) Write(Path.Combine(folder, "book.json"), book);
        if (!File.Exists(Path.Combine(folder, "text.txt"))) Text(Path.Combine(folder, "text.txt"), book.Text);
        if (book.Formatting is { Length: > 0 }) Write(Path.Combine(folder, "reading-format.json"), book.Formatting);
        if (book.ImportCleanup is { } cleanup)
        {
            Write(Path.Combine(folder, "import-cleanup.json"), cleanup);
            Text(Path.Combine(folder, "import-cleanup.txt"),
                $"Отделено при загрузке FB2: {cleanup.ParagraphCount} абзацев, {cleanup.Parts.Length} блоков.\n" +
                "Исходный FB2 не изменён. Ниже сохранён текст, исключённый из анализа. XML и адреса — в import-cleanup.json.\n\n" +
                string.Join("\n\n", cleanup.Parts.Select(p => $"{p.Kind}\n{p.SourcePath}\n{p.Text}")));
        }
        TextIndex.Save(folder, book);
        string blocksPath = Path.Combine(folder, LogicalBlocks.FileName);
        if (!File.Exists(blocksPath)) Write(blocksPath, LogicalBlocks.Build(book));
        Write(Path.Combine(folder,"library-book.json"),new LibraryBook(BookId(book),book.Title,book.Author,book.Path,Path.GetRelativePath(root,folder),book.Text.Length));
        try{Fb2Export.CaptureOriginal(folder,book);}catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException){AppLog.Write("fb2.original.capture.failed",error:e);}
        return folder;
    }
    public static T Read<T>(string path)
    {
        using var stream=OpenRead(path);
        bool normalized=typeof(T)==typeof(KinshipGraph)||typeof(T)==typeof(EventGraph)||typeof(T)==typeof(RetellingResult)||typeof(T).IsGenericType&&typeof(T).GetGenericTypeDefinition()==typeof(GraphCheckpoint<>);
        if(!normalized)return JsonSerializer.Deserialize<T>(stream)??throw new InvalidDataException("Пустой сохранённый результат: "+path);
        using var evidence=new EvidenceStore(path,false);
        var options=new JsonSerializerOptions(Json);options.Converters.Add(evidence);
        return JsonSerializer.Deserialize<T>(stream,options)??throw new InvalidDataException("Пустой сохранённый результат: "+path);
    }
    // Atomic replacement publishes a new file; an active reader keeps its complete old snapshot.
    // Do not allow in-place writers, which could expose a partially written document.
    // Разрешаем замену имени файла, пока дескриптор открыт. Читатель дочитает старый снимок, а следующий
    // читатель сможет открыть новый.
    internal static FileStream OpenRead(string path)
        => new(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
    public static string ReadText(string path)
    {
        using var stream=OpenRead(path);
        using var reader=new StreamReader(stream,Encoding.UTF8,detectEncodingFromByteOrderMarks:true);
        return reader.ReadToEnd();
    }
    public static void Write<T>(string path, T value)
    {
        bool normalized=value is KinshipGraph or EventGraph or RetellingResult || Path.GetFileName(path)=="graph-checkpoint.json";
        if(!normalized)AtomicWrite(path,stream=>JsonSerializer.Serialize(stream,value,Json));
        else{
            using var evidence=new EvidenceStore(path,true);
            var resolver=new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(info=>{if(info.Type==typeof(RetellingResult)){
                foreach(var property in info.Properties.Where(p=>p.Name is "Text" or "Actual").ToArray())info.Properties.Remove(property);
            }else if(info.Type==typeof(BookEvent))foreach(var property in info.Properties.Where(p=>p.Name=="NarrativePosition").ToArray())info.Properties.Remove(property);});
            var options=new JsonSerializerOptions(Json){WriteIndented=false,TypeInfoResolver=resolver};options.Converters.Add(evidence);
            AtomicWrite(path,stream=>{JsonSerializer.Serialize(stream,value,options);evidence.Commit();});
        }
        try{if(value is RetellingResult result)LibraryCatalog.RememberPublished(path,result);
            else if(value is TextChunk chunk)LibraryCatalog.RememberPreparation(path,chunk);
            else if(value is KinshipGraph or EventGraph)LibraryCatalog.RememberGraph(path,value);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException){AppLog.Write("library.capture.failed",new{path},e);}
    }
    public static void Text(string path, string text)
        => AtomicWrite(path,stream=>{
            using var writer=new StreamWriter(stream,new UTF8Encoding(false),16384,leaveOpen:true);
            writer.Write(text);
        });

    // Временный файл создаётся рядом с назначением, чтобы публикация оставалась на том же томе. При гонке
    // двух первых записей второй автор заменяет уже созданный файл.
    private static void AtomicWrite(string path, Action<FileStream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(true);
            }
            // Windows MoveFile(overwrite:true) cannot replace an open destination even
            // when its readers share delete access. ReplaceFile preserves their snapshot.
            if (File.Exists(path)) File.Replace(temporary,path,null);
            else
            {
                try { File.Move(temporary,path); }
                catch (IOException) when (File.Exists(path))
                { File.Replace(temporary,path,null); } // Another publisher created it first.
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
