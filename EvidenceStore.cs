// Хранит свидетельства и адреса исходного текста. Публикация изменений выделена в отдельную операцию,
// чтобы согласовать запись набора.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BookForm;

// One append-only evidence table per book. The artifact is published only AFTER
// its new citations are durable. Legacy embedded citations remain readable.
internal sealed class EvidenceStore : JsonConverter<KinshipCitation>, IDisposable
{
    private sealed record Row(string Id,KinshipCitation Value);
    private readonly string path;
    private readonly bool writing;
    private FileStream? stream;
    private Dictionary<string,KinshipCitation>? rows;
    private readonly Dictionary<KinshipCitation,string> ids=[];
    private readonly List<Row> pending=[];
    private static readonly JsonSerializerOptions Plain=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal EvidenceStore(string artifact,bool writing)
    {
        this.writing=writing;
        var directory=new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(artifact))!);
        var book=directory;while(book!=null&&!File.Exists(Path.Combine(book.FullName,"book.json")))book=book.Parent;
        // Outside a saved book, each directory is a self-contained export bundle.
        path=Path.Combine((book??directory).FullName,"evidence.jsonl");
    }
    private void Load()
    {
        if(rows!=null)return;rows=new(StringComparer.Ordinal);
        if(writing){
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var timer=System.Diagnostics.Stopwatch.StartNew();
            while(true){try{stream=new(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read);break;}
                catch(IOException)when(timer.Elapsed<TimeSpan.FromSeconds(15)){Thread.Sleep(20);}}
        }
        if(!File.Exists(path))throw new InvalidDataException("Нет таблицы свидетельств: "+path);
        using var read=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        bool terminated=read.Length==0;
        if(read.Length>0){read.Position=read.Length-1;terminated=read.ReadByte()==10;read.Position=0;}
        using var reader=new StreamReader(read,new UTF8Encoding(false));
        long validBytes=0;
        while(reader.ReadLine() is {} line){
            if(reader.EndOfStream&&!terminated){if(writing)stream!.SetLength(validBytes);break;}
            try{
                var row=JsonSerializer.Deserialize<Row>(line,Plain)??throw new JsonException("Empty evidence row");
                if(ResultStore.Hash(JsonSerializer.Serialize(row.Value,Plain))!=row.Id)throw new InvalidDataException("Повреждено свидетельство: "+row.Id);
                rows[row.Id]=row.Value;ids[row.Value]=row.Id;validBytes+=Encoding.UTF8.GetByteCount(line)+1;
            }catch(JsonException)when(reader.EndOfStream){
                // A process may stop in the last append. No published artifact can
                // refer to that uncommitted row. Never hide corruption in the middle.
                if(writing)stream!.SetLength(validBytes);break;
            }
        }
        if(writing)stream!.Position=stream.Length;
    }
    public override KinshipCitation Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var document=JsonDocument.ParseValue(ref reader);var root=document.RootElement;
        if(!root.TryGetProperty("$evidence",out var reference))return root.Deserialize<KinshipCitation>(Plain)!;
        Load();string id=reference.GetString()!;
        return rows!.TryGetValue(id,out var citation)?citation:throw new InvalidDataException("Отсутствует свидетельство: "+id);
    }
    public override void Write(Utf8JsonWriter writer,KinshipCitation value,JsonSerializerOptions options)
    {
        Load();
        if(!ids.TryGetValue(value,out var id)){
            id=ResultStore.Hash(JsonSerializer.Serialize(value,Plain));ids[value]=id;
            if(rows!.TryAdd(id,value))pending.Add(new(id,value));
        }
        writer.WriteStartObject();writer.WriteString("$evidence",id);writer.WriteEndObject();
    }
    internal void Commit()
    {
        if(stream==null||pending.Count==0)return;
        using var writer=new StreamWriter(stream,new UTF8Encoding(false),16384,leaveOpen:true);
        foreach(var row in pending)writer.Write(JsonSerializer.Serialize(row,Plain)+"\n");
        writer.Flush();stream.Flush(true);pending.Clear();
    }
    public void Dispose()=>stream?.Dispose();
}
