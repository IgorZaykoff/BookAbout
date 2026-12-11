// Обновляет индекс библиотеки после подготовки, графа или ручной редакции. По индексу форма
// восстанавливает полку и доступные результаты.

namespace BookForm;
public static partial class LibraryCatalog
{
    public static void RememberPreparation(string path,TextChunk chunk)
    {
        if(!Path.GetFileName(path).StartsWith("chunk-",StringComparison.Ordinal))return;
        var chunks=Directory.GetParent(Path.GetFullPath(path));var book=chunks?.Parent?.Parent;var root=book?.Parent?.Parent;
        if(root==null||chunks?.Parent?.Name!="chunks"||book?.Parent?.Name!="books")return;
        string manifest=Path.Combine(chunks.FullName,"manifest.json");if(!File.Exists(manifest))return;
        lock(Gate){var summary=ReadBookSummary(root.FullName,book.FullName,[]);
            string relative=Relative(root.FullName,chunks.FullName),id=ResultStore.Hash(summary.Id+"|"+relative+"|chunks");
            if(!IsRemoved(root.FullName,id))SaveEntry(root.FullName,new(id,summary.Id,"chunks","stage",PreparationStages(chunks.FullName),relative,"","",Chunking.Version,0,chunk.End>=summary.Characters?"Этап завершён":"Частично",File.GetLastWriteTimeUtc(path)));
        }
    }
    public static void RememberGraph(string path,object graph)
    {
        string? bookId=graph is EventGraph e?e.BookId:graph is KinshipGraph k?k.BookId:null;
        string expected=graph is EventGraph?"events.json":"relations.json";
        if(bookId==null||Path.GetFileName(path)!=expected)return;
        var run=Directory.GetParent(Path.GetFullPath(path));var kind=run?.Parent;var chunks=kind?.Parent;
        var book=chunks?.Parent?.Parent;var root=book?.Parent?.Parent;
        if(root==null||book?.Name!=bookId||chunks?.Parent?.Name!="chunks"||book.Parent?.Name!="books")return;
        if(kind?.Name!=(graph is EventGraph?"events":"kinship"))return;
        string category=graph is EventGraph?"events":"characters";
        bool complete=graph is EventGraph events?events.Complete:graph is KinshipGraph people&&people.Complete&&people.ImportanceFinal;
        string version=graph is EventGraph ev?ev.Version:((KinshipGraph)graph).Version;
        var stages=PreparationStages(chunks!.FullName).ToList();
        if(graph is KinshipGraph person)stages.Add(new("characters","Герои и связи",person.Provider,person.Model,run!.Name));
        else {
            string eventEntryId=ResultStore.Hash(bookId+"|"+Relative(root.FullName,run!.FullName)+"|events");
            string entry=Path.Combine(root.FullName,"library","variants",eventEntryId+".json");
            if(File.Exists(entry))try{stages.AddRange(ReadVariant(entry).Stages.Where(s=>s.Key=="characters"));}catch(Exception ex)when(CanRead(ex)){}
            if(!stages.Any(s=>s.Key=="characters")){
                string peoplePath=Path.Combine(run.FullName,"characters.json");
                if(File.Exists(peoplePath)){var sourcePeople=ReadPeople(peoplePath);stages.Add(new("characters","Герои и связи",sourcePeople.Provider,sourcePeople.Model,EventAnalysis.Fingerprint(sourcePeople)));}
            }
            string metadata=Path.Combine(run!.FullName,"run-info.json");
            if(File.Exists(metadata)){using var doc=System.Text.Json.JsonDocument.Parse(ResultStore.ReadText(metadata));stages.Add(new("events","События",String(doc.RootElement,"provider"),String(doc.RootElement,"model"),run.Name));}
        }
        string relative=Relative(root.FullName,run!.FullName),id=ResultStore.Hash(bookId+"|"+relative+"|"+category);
        lock(Gate){if(!IsRemoved(root.FullName,id))SaveEntry(root.FullName,new(id,bookId,category,"stage",stages.ToArray(),relative,"","",version,0,complete?"Этап завершён":"Частично",File.GetLastWriteTimeUtc(path)));}
    }
    internal static void RegisterManualEdition(string root, LibraryVariant variant)
    {
        lock (Gate) SaveEntry(root, variant);
    }

    // Открывает записи о книгах и версиях, сохраняя работоспособность каталога при отдельных повреждённых
    // данных. Вызывающий код получает доступную часть библиотеки.
    public static LibraryIndex LoadIndex(string root,CancellationToken token=default)
    {
        lock(Gate){
            string marker=Path.Combine(root,"library","index-ready.json");
            if(!File.Exists(marker)){Scan(root,token);ResultStore.Write(marker,new{Version=1});}
            var warnings=new List<string>();var books=new List<LibraryBook>();var variants=new List<LibraryVariant>();
            foreach(var folder in Folders(Path.Combine(root,"books"))){token.ThrowIfCancellationRequested();
                if(!File.Exists(Path.Combine(folder,"book.json")))continue;
                try{books.Add(ReadBookSummary(root,folder,warnings));}catch(Exception e)when(CanRead(e)){warnings.Add(e.Message);}}
            string entries=Path.Combine(root,"library","variants");
            if(Directory.Exists(entries))foreach(var file in Directory.EnumerateFiles(entries,"*.json")){
                token.ThrowIfCancellationRequested();
                try{var v=ReadVariant(file);if(IsRemoved(root,v.Id)||!books.Any(b=>b.Id==v.BookId))continue;
                    variants.Add(RefreshResultStatus(root, v));
                }catch(Exception e)when(CanRead(e)){
                    string backup=Path.Combine(root,"library","variant-recovery",Path.GetFileName(file));
                    try{var restored=ReadVariant(backup);if(!IsRemoved(root,restored.Id)&&books.Any(b=>b.Id==restored.BookId)){
                        SaveEntry(root,restored);
                        variants.Add(RefreshResultStatus(root, restored));
                    }}catch(Exception repair)when(CanRead(repair)){warnings.Add(Path.GetFileName(file)+": "+e.Message+". Восстановите индекс.");}
                }
            }
            var known = variants.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var book in books)
            {
                string directory = Path.Combine(root,book.Folder,"reader");
                if (!Directory.Exists(directory)) continue;
                foreach (string path in Directory.EnumerateDirectories(directory))
                {
                    string id = Path.GetFileName(path);
                    if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) || known.Contains(id) || IsRemoved(root,id)) continue;
                    string publication = Path.Combine(path,"edition.json");
                    if (!File.Exists(publication)) continue;
                    try
                    {
                        var entry = ResultStore.Read<LibraryVariant>(publication);
                        ValidateStages(entry.Stages);
                        if (entry.Id != id || entry.BookId != book.Id || entry.Method != ReaderEditions.Method ||
                            !string.Equals(Path.GetFullPath(Path.Combine(path,"links.json")), Resolve(root,entry.ResultFile), StringComparison.OrdinalIgnoreCase) ||
                            !File.Exists(Path.Combine(path,"links.json")) || !File.Exists(Path.Combine(path,"retelling.fb2")) ||
                            !File.Exists(Path.Combine(path,"original.fb2"))) continue;
                        SaveEntry(root,entry);
                        variants.Add(entry);
                    }
                    catch (Exception error) when (CanRead(error)) { warnings.Add(error.Message); }
                }
            }
            return new(books.OrderBy(b=>b.Author).ThenBy(b=>b.Title).ToArray(),variants.OrderByDescending(v=>v.UpdatedUtc).ToArray(),warnings.ToArray());
        }
    }
    static LibraryVariant RefreshResultStatus(string root, LibraryVariant variant)
    {
        if (variant.Method == ReaderEditions.Method) return variant;
        if (variant is { Mode: Nonfiction.Mode, Status: "Готов", UncheckedResult: null, ResultFile.Length: > 0 })
        {
            var saved = OpenResult(root, variant);
            variant = variant with { UncheckedResult = NonfictionUnchecked.IsResult(saved), Status = ResultReadiness.Status(saved) };
            SaveEntry(root, variant);
        }
        return variant.UncheckedResult != true && StaleVerification(variant) ? variant with { Status = "Перепроверить" } : variant;
    }

    static bool StaleVerification(LibraryVariant v)=>v.Mode==Nonfiction.Mode&&!Nonfiction.KnownPolicy(v.Version,v.ReadinessPolicy)||v.Version==LiteraryAbout.Version&&v.ReadinessPolicy!=LiteraryAbout.IntegrityPolicy
        ||v.Version==SignificanceProtocol.Version&&v.Mode!="about"&&v.ReadinessPolicy!=FragmentProtocol.VerificationPolicy;
}
