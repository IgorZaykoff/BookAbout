// Связывает книги, подготовку и версии пересказов. Ключи этапов и метаданные запуска позволяют
// отличать результаты разных моделей и маршрутов.

using System.Text.Json;
namespace BookForm;

// A variant describes every stage, rather than assigning one model to the entire book.
public sealed record LibraryStage(string Key,string Title,string Provider,string Model,string Artifact="");
public sealed record LibraryBook(string Id,string Title,string Author,string SourcePath,string Folder,int Characters);
public sealed record LibraryVariant(string Id,string BookId,string Method,string Mode,LibraryStage[] Stages,
    string RunFolder,string ResultFile,string SnapshotFile,string Version,int Characters,string Status,DateTime UpdatedUtc)
{ public string VolumeNote {get;init;}=""; public string ReadinessPolicy {get;init;}=""; public CreationCost? Cost {get;init;}
  public string AttemptParameters {get;init;}=""; public string AttemptStep {get;init;}="";
  public bool? UncheckedResult { get; init; }
  public string? ParentVariantId { get; init; } }
public sealed record LibraryIndex(LibraryBook[] Books,LibraryVariant[] Variants,string[] Warnings);

public static partial class LibraryCatalog
{
    static readonly object Gate=new();
    static readonly JsonSerializerOptions Loose=new(){PropertyNameCaseInsensitive=true};
    public static string StageKey(IEnumerable<LibraryStage> stages)=>ResultStore.Hash(JsonSerializer.Serialize(stages.OrderBy(s=>s.Key).Select(s=>new{s.Key,s.Provider,s.Model,s.Artifact})));
    public static string SelectRunFolder(string original,LibraryStage[]? stages)
    {
        if(stages==null)return original;
        string metadata=Path.Combine(original,"run-info.json");
        if(!File.Exists(metadata))return original;
        using var doc=JsonDocument.Parse(ResultStore.ReadText(metadata));var saved=ReadStages(doc.RootElement);
        return saved.Length==0||StageKey(saved)==StageKey(stages)?original:
            Path.Combine(Path.GetDirectoryName(original)!,ResultStore.Hash(Path.GetFileName(original)+"|"+StageKey(stages)));
    }
    public static LibraryStage[] DescribeStages(string chunks,KinshipGraph people,string? eventFolder,string provider,string model)
    {
        var stages=PreparationStages(chunks).ToList();
        stages.Add(new("characters","Герои и связи",people.Provider,people.Model,EventAnalysis.Fingerprint(people)));
        string ep="",em="";
        if(eventFolder!=null&&File.Exists(Path.Combine(eventFolder,"run-info.json"))){using var d=JsonDocument.Parse(ResultStore.ReadText(Path.Combine(eventFolder,"run-info.json")));ep=String(d.RootElement,"provider");em=String(d.RootElement,"model");}
        stages.Add(new("events","События",ep,em,eventFolder==null?"":Path.GetFileName(eventFolder)));
        stages.AddRange(OutputStages(provider,model));return stages.ToArray();
    }
    static LibraryStage[] PreparationStages(string chunks)
    {
        var stages=new List<LibraryStage>();string manifest=Path.Combine(chunks,"manifest.json"),blocks=Path.Combine(chunks,"logical-blocks.json");
        if(File.Exists(blocks)){using var d=JsonDocument.Parse(ResultStore.ReadText(blocks));stages.Add(new("dialogue","Смысловые границы",String(d.RootElement,"Provider"),String(d.RootElement,"Model"),Path.GetFileName(chunks)));}
        if(File.Exists(manifest)){using var d=JsonDocument.Parse(ResultStore.ReadText(manifest));stages.Add(new("embeddings","Разбиение / эмбеддинги","LM Studio",String(d.RootElement,"EmbeddingModel"),Path.GetFileName(chunks)));}
        return stages.ToArray();
    }
    static LibraryStage[] OutputStages(string provider,string model)=>[
        new("preparation","Смысловые заметки",provider,model),new("selection","Отбор содержания",provider,model),
        new("writing","Написание",provider,model),new("verification","Проверка",provider,model)];
    public static bool MatchesStages(JsonElement metadata,LibraryStage[]? stages){var saved=ReadStages(metadata);return stages==null||saved.Length==0||StageKey(saved)==StageKey(stages);}
    static LibraryStage[] ReadStages(JsonElement metadata)
    {
        RequireObject(metadata);
        if(!metadata.TryGetProperty("Stages",out var a)||a.ValueKind==JsonValueKind.Null)return [];
        if(a.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Неверный список этапов библиотеки.");
        var stages=JsonSerializer.Deserialize<LibraryStage[]>(a.GetRawText(),Loose)??[];ValidateStages(stages);return stages;
    }
    static void RequireObject(JsonElement value){if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Ожидался объект метаданных библиотеки.");}
    static string String(JsonElement d,string name){RequireObject(d);foreach(var p in d.EnumerateObject())if(p.Name.Equals(name,StringComparison.OrdinalIgnoreCase))return p.Value.ValueKind==JsonValueKind.String?p.Value.GetString()??"":"";return "";}
    static void ValidateStages(LibraryStage[]? stages)
    {
        if(stages==null||stages.Any(s=>s==null||s.Key==null||s.Title==null||s.Provider==null||s.Model==null||s.Artifact==null))
            throw new InvalidDataException("Неполные сведения об этапах библиотеки.");
    }
    static LibraryVariant ReadVariant(string path)
    {
        var value=ResultStore.Read<LibraryVariant>(path);CheckedId(value.Id);CheckedId(value.BookId);ValidateStages(value.Stages);
        if(value.Method==null||value.Mode==null||value.RunFolder==null||value.ResultFile==null||value.SnapshotFile==null||value.Version==null||value.Status==null||value.Characters<0)
            throw new InvalidDataException("Неполная запись варианта библиотеки: "+path);
        if(value.Id!=Path.GetFileNameWithoutExtension(path))throw new InvalidDataException("Идентификатор варианта не совпадает с именем файла: "+path);
        return value;
    }
    static LibraryBook ReadBookSummary(string root,string folder,List<string> warnings)
    {
        string path=Path.Combine(folder,"library-book.json"),id=CheckedId(Path.GetFileName(folder));
        if(File.Exists(path))try{
            var saved=ResultStore.Read<LibraryBook>(path);
            if(saved.Id!=id||saved.Title==null||saved.Author==null||saved.SourcePath==null||saved.Folder!=Relative(root,folder)||saved.Characters<0)
                throw new InvalidDataException("Неполная или несогласованная сводка книги.");
            return saved;
        }catch(Exception e)when(CanRead(e)){warnings.Add(Path.GetFileName(folder)+" / library-book.json: "+e.Message);}
        var book=ResultStore.Read<BookDocument>(Path.Combine(folder,"book.json"));
        if(book.Title==null||book.Author==null||book.Path==null||book.Text==null)throw new InvalidDataException("Неполные сведения о сохранённой книге.");
        var summary=new LibraryBook(id,book.Title,book.Author,book.Path,Relative(root,folder),book.Text.Length);
        ResultStore.Write(path,summary);return summary;
    }
    internal static RetellingResult ReadResult(string path)
    {
        var result=ResultStore.Read<RetellingResult>(path);ValidateResult(result);
        if (result.Version == SceneRetelling.Version && result.Integrity is {} integrity &&
            integrity.Checks.Any(check => check.Kind == "actor-attribution" && check.Summary.StartsWith("Luna сверила", StringComparison.Ordinal)))
            result = result with { Integrity = integrity with { Checks = integrity.Checks.Select(check =>
                check.Kind == "actor-attribution" && check.Summary.StartsWith("Luna сверила", StringComparison.Ordinal)
                    ? check with { Summary = check.Summary.Replace("Luna сверила", "Модель не записана. Проверены", StringComparison.Ordinal) } : check).ToArray() } };
        // Presentation is rebuilt from the intact, stamped document, without regenerating content.
        if(result.Nonfiction is {} document && document.VerificationHash == Nonfiction.Stamp(document))
            result=Nonfiction.Project(ReaderThesisLayout.Arrange(document),result.SourceLength);
        return result;
    }
    static void ValidateResult(RetellingResult result)
    {
        if(result.Version==null||result.BookId==null||result.Fingerprint==null||result.Mode==null||result.IntegrityPolicy==null||
            result.Parts==null||result.References==null||result.Citations==null||result.Warnings==null||
            result.Parts.Any(p=>p==null||p.Key==null||p.Title==null||p.Paragraphs==null||p.Issues==null||
                p.Paragraphs.Any(x=>x==null||x.Text==null||x.Sources==null)))
            throw new InvalidDataException("Неполный сохранённый пересказ.");
    }
    internal static KinshipGraph ReadPeople(string path)
    {
        var people=ResultStore.Read<KinshipGraph>(path);
        if(people.Version==null||people.BookId==null||people.Provider==null||people.Model==null||people.ChunkHash==null||
            people.Characters==null||people.Relations==null||people.Warnings==null||people.Redirects==null||people.Importance==null)
            throw new InvalidDataException("Неполный сохранённый реестр героев: "+path);
        return people;
    }
    internal static EventGraph ReadEvents(string path)
    {
        var events=ResultStore.Read<EventGraph>(path);
        if(events.Version==null||events.BookId==null||events.CharacterFingerprint==null||events.ChunkHash==null||
            events.Events==null||events.Links==null||events.Sources==null||events.SourceLinks==null||events.Identities==null||events.Redirects==null||events.Bindings==null||events.Warnings==null||
            events.Events.Concat(events.Sources).Any(e=>e==null||e.Mentions==null||e.Mentions.Any(m=>m==null||m.Evidence==null||m.Evidence.Any(c=>c==null))))
            throw new InvalidDataException("Неполный сохранённый граф событий: "+path);
        return events;
    }
    static string Relative(string root,string file)=>Path.GetRelativePath(Path.GetFullPath(root),Path.GetFullPath(file));
    public static string Resolve(string root,string relative)
    {
        string parent=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        string path=Path.GetFullPath(Path.Combine(parent,relative));
        if(!path.StartsWith(parent,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Путь библиотеки выходит за папку данных.");
        return path;
    }
    static IEnumerable<string> Folders(string path)=>Directory.Exists(path)?Directory.EnumerateDirectories(path):[];
    static bool CanRead(Exception e)=>e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    public static LibraryIndex Scan(string root,CancellationToken token=default)
    {
        lock(Gate){
            var books=new List<LibraryBook>();var warnings=new List<string>();
            var entries=new Dictionary<string,LibraryVariant>();string indexFolder=Path.Combine(root,"library","variants");
            if(Directory.Exists(indexFolder))foreach(string path in Directory.EnumerateFiles(indexFolder,"*.json"))try{token.ThrowIfCancellationRequested();var v=ReadVariant(path);entries[v.Id]=v;}catch(Exception e)when(CanRead(e)){warnings.Add(Path.GetFileName(path)+": "+e.Message);}
            string recovery = Path.Combine(root, "library", "variant-recovery");
            if (Directory.Exists(recovery)) foreach (string path in Directory.EnumerateFiles(recovery, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                if (entries.ContainsKey(Path.GetFileNameWithoutExtension(path))) continue;
                try
                {
                    var attempt = ReadVariant(path);
                    if (!IsThesisAttempt(attempt) || IsRemoved(root, attempt.Id) ||
                        !File.Exists(Path.Combine(BookFolder(root, attempt.BookId), "book.json"))) continue;
                    entries[attempt.Id] = attempt;
                    SaveEntry(root, attempt);
                }
                catch (Exception e) when (CanRead(e)) { warnings.Add(Path.GetFileName(path) + ": " + e.Message); }
            }
            foreach(string folder in Folders(Path.Combine(root,"books"))){
                token.ThrowIfCancellationRequested();string bookPath=Path.Combine(folder,"book.json");if(!File.Exists(bookPath))continue;
                try{
                    var b=ReadBookSummary(root,folder,warnings);
                    books.Add(b);
                    foreach(string chunks in Folders(Path.Combine(folder,"chunks"))){
                        foreach(var stage in ScanStages(root,b,chunks,warnings)){if(IsRemoved(root,stage.Id))continue;entries[stage.Id]=stage;SaveEntry(root,stage);}
                        foreach(string method in new[]{"retelling","retelling-significance","retelling-nonfiction",SceneRetelling.CompactMethod})foreach(string run in Folders(Path.Combine(chunks,method))){
                        token.ThrowIfCancellationRequested();string meta=Path.Combine(run,"run-info.json");if(!File.Exists(meta))continue;
                        try{
                            using var d=JsonDocument.Parse(ResultStore.ReadText(meta));var stages=ReadStages(d.RootElement);
                            if(stages.Length==0)stages=LegacyStages(chunks,d.RootElement);
                            foreach(string mode in RetellingProtocol.OutputModes){string result=Path.Combine(run,mode,"result.json");if(!File.Exists(result))continue;
                                ReadResult(result,false);
                                string history=Path.Combine(run,mode,"history");
                                if(Directory.Exists(history))foreach(string old in Directory.EnumerateFiles(history,"*.json"))ReadResult(old,true);
                            }
                            void ReadResult(string path,bool history){try{
                                token.ThrowIfCancellationRequested();var r=LibraryCatalog.ReadResult(path);if(r.BookId!=b.Id)return;
                                var v=Capture(root,run,method,path,r,stages,history);if(v!=null)entries[v.Id]=v;
                            }catch(Exception e)when(CanRead(e)){warnings.Add(b.Title+": "+e.Message);}}
                        }catch(Exception e)when(CanRead(e)){warnings.Add(b.Title+": "+e.Message);}
                    }}
                }catch(Exception e)when(CanRead(e)){warnings.Add(Path.GetFileName(folder)+": "+e.Message);}
            }
            ResultStore.Write(Path.Combine(root,"library","index-ready.json"),new{Version=1});
            return new(books.OrderBy(b=>b.Author).ThenBy(b=>b.Title).ToArray(),entries.Values.Where(v=>!IsRemoved(root,v.Id)&&File.Exists(Path.Combine(root,"library","variants",v.Id+".json"))).OrderByDescending(v=>v.UpdatedUtc).ToArray(),warnings.Distinct().ToArray());
        }
    }
    static void SaveEntry(string root,LibraryVariant entry){string file=Path.Combine(root,"library","variants",entry.Id+".json");string json=JsonSerializer.Serialize(entry,ResultStore.Json);if(!File.Exists(file)||ResultStore.ReadText(file)!=json)ResultStore.Text(file,json);string backup=EntryBackupPath(root,entry.Id);if(!File.Exists(backup)||ResultStore.ReadText(backup)!=json)ResultStore.Text(backup,json);}
    static IEnumerable<LibraryVariant> ScanStages(string root,LibraryBook book,string chunks,List<string> warnings)
    {
        var rows=new List<LibraryVariant>();
        string manifest=Path.Combine(chunks,"manifest.json");
        try{
            if(File.Exists(manifest)){
                using var d=JsonDocument.Parse(ResultStore.ReadText(manifest));int end=0;
                string? last=Directory.EnumerateFiles(chunks,"chunk-*.json").OrderDescending(StringComparer.Ordinal).FirstOrDefault();
                if(last!=null){using var c=JsonDocument.Parse(ResultStore.ReadText(last));RequireObject(c.RootElement);
                    if(!c.RootElement.TryGetProperty("End",out var value)||value.ValueKind!=JsonValueKind.Number||!value.TryGetInt32(out end))throw new InvalidDataException("Нет границы сохранённого чанка: "+last);}
                rows.Add(Entry(chunks,"chunks",PreparationStages(chunks),String(d.RootElement,"Version"),end>=book.Characters,manifest));
            }
        }catch(Exception e)when(CanRead(e)){Warn(manifest,e);}
        foreach(string run in Folders(Path.Combine(chunks,"kinship"))){string path=Path.Combine(run,"relations.json");if(!File.Exists(path))continue;
            try{
                var g=ReadPeople(path);if(g.BookId!=book.Id)continue;
                rows.Add(Entry(run,"characters",[..PreparationStages(chunks),new("characters","Герои и связи",g.Provider,g.Model,Path.GetFileName(run))],g.Version,g.Complete&&g.ImportanceFinal,path));
            }catch(Exception e)when(CanRead(e)){Warn(path,e);}
        }
        foreach(string run in Folders(Path.Combine(chunks,"events"))){string path=Path.Combine(run,"events.json"),meta=Path.Combine(run,"run-info.json"),people=Path.Combine(run,"characters.json");if(!File.Exists(path)||!File.Exists(meta)||!File.Exists(people))continue;
            try{
                var g=ReadEvents(path);if(g.BookId!=book.Id)continue;
                var p=ReadPeople(people);var stages=DescribeStages(chunks,p,run,"","").Where(s=>s.Key is "dialogue" or "embeddings" or "characters" or "events").ToArray();
                rows.Add(Entry(run,"events",stages,g.Version,g.Complete,path));
            }catch(Exception e)when(CanRead(e)){Warn(path,e);}
        }
        return rows;
        void Warn(string path,Exception e)=>warnings.Add(book.Title+" / "+Relative(root,path)+": "+e.Message);
        LibraryVariant Entry(string run,string kind,LibraryStage[] stages,string version,bool complete,string file)=>new(
            ResultStore.Hash(book.Id+"|"+Relative(root,run)+"|"+kind),book.Id,kind,"stage",stages,Relative(root,run),"","",version,0,complete?"Этап завершён":"Частично",File.GetLastWriteTimeUtc(file));
    }
    static LibraryStage[] LegacyStages(string chunks,JsonElement metadata)
    {
        string fingerprint=String(metadata,"Fingerprint"),version=String(metadata,"Version");
        var matches=new List<(KinshipGraph People,string Folder)>();
        foreach(string eventFolder in Folders(Path.Combine(chunks,"events"))){
            string peoplePath=Path.Combine(eventFolder,"characters.json"),eventsPath=Path.Combine(eventFolder,"events.json");
            if(!File.Exists(peoplePath))continue;
            KinshipGraph p;
            try{p=ReadPeople(peoplePath);}
            catch(Exception e)when(CanRead(e)){AppLog.Write("library.legacy-stage.unavailable",error:e);continue;}
            string history=Path.Combine(eventFolder,"history");
            // Enriching a completed graph changes its fingerprint, but old texts retain
            // the original graph's provenance. A corrupt snapshot must not hide others.
            var candidates=new[]{eventsPath}.Concat(Directory.Exists(history)?Directory.EnumerateFiles(history,"events-*.json"):[]);
            foreach(string candidate in candidates){
                if(!File.Exists(candidate))continue;
                try{var e=ReadEvents(candidate);
                    if(e.BookId==p.BookId&&RetellingAnalysis.Fingerprint(p,e,version)==fingerprint){matches.Add((p,eventFolder));break;}
                }catch(Exception e)when(CanRead(e)){AppLog.Write("library.legacy-stage.unavailable",error:e);}
            }
        }
        string provider=String(metadata,"provider"),model=String(metadata,"model");
        if(matches.Count==1)return DescribeStages(chunks,matches[0].People,matches[0].Folder,provider,model);
        // Old metadata may not identify upstream models uniquely. Never substitute the UI's current model.
        return [..PreparationStages(chunks),new("characters","Герои и связи","",""),new("events","События","",""),..OutputStages(provider,model)];
    }
    static CreationCost? SavedCost(string path){
        if(!File.Exists(path))return null;
        try{return ReadVariant(path).Cost;}
        catch(Exception e)when(CanRead(e)){AppLog.Write("library.cost-index.recover",new{path},e);return null;}
    }
    static LibraryVariant? Capture(string root,string run,string method,string resultPath,RetellingResult result,LibraryStage[] stages,bool history=false,bool published=false)
    {
        ValidateResult(result);ValidateStages(stages);
        string recipe=ResultStore.Hash(JsonSerializer.Serialize(new{result.BookId,Run=Relative(root,run),method,result.Mode,Stages=StageKey(stages)}));
        string revision=ResultStore.Hash(result.Version+"|"+result.IntegrityPolicy+"|"+result.Text);
        bool terminal=result.Complete||result.Integrity?.Complete==true;
        string id=ResultStore.Hash(recipe+"|"+(terminal||history?revision:"in-progress"));
        if(IsRemoved(root,id)){if(!published)return null;File.Delete(RemovedPath(root,id));}
        string existing=Path.Combine(root,"library","variants",id+".json");
        // An older history copy must not replace the current verdict for the same text.
        if(history&&File.Exists(existing))try{return ReadVariant(existing);}
        catch(Exception e)when(CanRead(e)){
            // Scan already reports this damaged derived entry. An intact historical
            // result can rebuild it without changing the source or its saved verdict.
            AppLog.Write("library.history-index.recover",new{existing,resultPath},e);
        }
        string snapshot="";
        if(terminal||history){string json=JsonSerializer.Serialize(result,ResultStore.Json);string file=Path.Combine(root,"library","results",ResultStore.Hash(json)+".json");if(!File.Exists(file))ResultStore.Write(file,result);snapshot=Relative(root,file);}
        string status=ResultReadiness.Status(result);
        var entry=new LibraryVariant(id,result.BookId,method,result.Mode,stages,Relative(root,run),Relative(root,resultPath),snapshot,result.Version,result.Actual,status,File.GetLastWriteTimeUtc(resultPath)){VolumeNote=VolumeApproval.Note(result),ReadinessPolicy=result.Version==SceneRetelling.Version||result.Mode==Nonfiction.Mode||result.Version==SignificanceProtocol.Version&&result.Mode!="about"?result.IntegrityPolicy:LiteraryAbout.IntegrityPolicy,Cost=RetellingAccounting.ForResult(resultPath,result,published)??SavedCost(existing),UncheckedResult=result.Mode==Nonfiction.Mode?NonfictionUnchecked.IsResult(result):null};
        SaveEntry(root,entry);
        if((terminal||history)&&result.Actual>0)Fb2Export.Ensure(root,entry,result);
        if(terminal){string pending=Path.Combine(root,"library","variants",ResultStore.Hash(recipe+"|in-progress")+".json");if(File.Exists(pending))File.Delete(pending);}
        return entry;
    }
    // Called for published result.json only, never request/cache/checkpoint files.
    public static void RememberPublished(string path,RetellingResult result)
    {
        // Draft publication updates compact metadata too; only terminal results create snapshots.
        var mode=Directory.GetParent(Path.GetFullPath(path));var run=mode?.Parent;var method=run?.Parent;var chunks=method?.Parent;var chunkContainer=chunks?.Parent;var book=chunkContainer?.Parent;var books=book?.Parent;var root=books?.Parent;
        if(Path.GetFileName(path)!="result.json"||mode?.Name!=result.Mode||method?.Name is not ("retelling" or "retelling-significance" or "retelling-nonfiction" or SceneRetelling.CompactMethod)||chunkContainer?.Name!="chunks"||books?.Name!="books"||root==null)return;
        lock(Gate){using var d=JsonDocument.Parse(ResultStore.ReadText(Path.Combine(run!.FullName,"run-info.json")));var stages=ReadStages(d.RootElement);if(stages.Length==0)stages=LegacyStages(chunks!.FullName,d.RootElement);Capture(root.FullName,run.FullName,method.Name,path,result,stages,published:true);}
    }
    public static RetellingResult OpenResult(string root,LibraryVariant variant)=>ReadResult(Resolve(root,variant.SnapshotFile.Length>0?variant.SnapshotFile:variant.ResultFile));
    public static string StageLabel(LibraryStage stage)=>stage.Model.Length==0?"Не записана":(stage.Provider.Length>0?stage.Provider+" / ":"")+stage.Model;
    public static string MethodLabel(string method)=>method switch{GraphTheses=>"Тезисы по графу",FragmentTheses=>"Тезисы по фрагментам",ThesisEdition.Method=>"Тезисы с опорами","retelling-nonfiction"=>"Научпоп: тезисы и аргументы","retelling"=>"По смысловому плану",ReaderEditions.Method=>"Ручная редакция",SceneRetelling.CompactMethod=>SceneRetelling.CompactLabel,"retelling-significance"=>"Отбор по значимости","chunks"=>"Подготовка книги",_=>"Анализ книги"};
    public static string ModeLabel(LibraryVariant variant)=>variant.Method switch{GraphTheses or FragmentTheses=>"Тезисы","chunks"=>"Разбиение текста","characters"=>"Герои и связи","events"=>"События",_=>RetellingProtocol.Label(variant.Mode)};
}
