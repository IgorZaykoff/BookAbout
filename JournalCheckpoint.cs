// Записывает и читает контрольную позицию журнала. При возобновлении эта позиция отделяет уже учтённые
// записи от оставшейся работы.

using System.Text.Json;

namespace BookForm;

internal sealed record GraphCheckpoint<T>(int Version,int Sequence,string JournalHash,string SeedHash,T Graph);
internal static class JournalCheckpoint
{
    internal const int Interval=16;
    internal static string Next(string hash,object record)=>ResultStore.Hash(hash+"\n"+JsonSerializer.Serialize(record));
    // Валидность сохранённой позиции проверяется при чтении. При несовместимости вызывающий код должен
    // иметь возможность восстановить работу другим способом.
    internal static bool TryRead<T>(string folder,object seed,IReadOnlyList<string> hashes,out T graph,out int sequence)
    {
        graph=default!;sequence=0;string path=Path.Combine(folder,"graph-checkpoint.json");if(!File.Exists(path))return false;
        try{
            var saved=ResultStore.Read<GraphCheckpoint<T>>(path);
            if(saved.Version!=1||saved.Sequence<1||saved.Sequence>hashes.Count||saved.JournalHash!=hashes[saved.Sequence-1]||saved.SeedHash!=SignificanceSession.Hash(seed))return false;
            graph=saved.Graph;sequence=saved.Sequence;return true;
        }catch(Exception ex)when(ex is IOException or JsonException or InvalidDataException){AppLog.Write("checkpoint.unusable",new{path},ex);return false;}
    }
    internal static void Save<T>(string folder,object seed,T graph,int sequence,string hash)
        =>ResultStore.Write(Path.Combine(folder,"graph-checkpoint.json"),new GraphCheckpoint<T>(1,sequence,hash,SignificanceSession.Hash(seed),graph));
}
