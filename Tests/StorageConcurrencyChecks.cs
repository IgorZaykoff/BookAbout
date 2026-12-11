// Заменяет контрольные точки во время чтения и проверяет целостность обеих версий. Конкурентный
// читатель должен получить завершённый снимок.

using BookForm;
using System.Text;
using System.Text.Json;

static class StorageConcurrencyChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("checkpoint_replacement_during_deserialization_preserves_both_snapshots",async()=>{
            string path=Path.Combine(root,"concurrent-checkpoint.json");
            ResultStore.Write(path,new {Value="old Русский 😀"});
            var reading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume=new ManualResetEventSlim();
            PausedSnapshot.OnRead=()=>{reading.TrySetResult();if(!resume.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Reader was not released");};
            var reader=Task.Run(()=>ResultStore.Read<PausedSnapshot>(path));
            try{
                await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
                ResultStore.Write(path,new {Value="new Русский 😀"});
                assert(ResultStore.Read<Dictionary<string,string>>(path)["Value"]=="new Русский 😀","New readers did not see the published checkpoint");
                resume.Set();
                var old=await reader.WaitAsync(TimeSpan.FromSeconds(5));
                assert(old.Value=="old Русский 😀","Active reader lost its original checkpoint");
                assert(!Directory.GetFiles(root,"concurrent-checkpoint.json.*.tmp").Any(),"Temporary checkpoint leaked");
            }
            finally{resume.Set();PausedSnapshot.OnRead=null;await reader.WaitAsync(TimeSpan.FromSeconds(5));}
        });
        await test("text_snapshot_can_be_replaced_without_allowing_in_place_writers",()=>{
            string path=Path.Combine(root,"concurrent-text.txt");
            string old="Первый текст 😀\r\n"+new string('я',8192),next="Второй текст\n";
            ResultStore.Text(path,old);
            using(var stream=ResultStore.OpenRead(path)){
                bool rejected=false;
                try{using var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);}
                catch(IOException){rejected=true;}
                catch(UnauthorizedAccessException){rejected=true;}
                assert(rejected,"Snapshot reader allowed an in-place writer");
                ResultStore.Text(path,next);
                using var reader=new StreamReader(stream);
                assert(reader.ReadToEnd()==old&&ResultStore.ReadText(path)==next,"Text snapshot changed during replacement");
            }
            File.WriteAllText(path,old,Encoding.Unicode);
            assert(ResultStore.ReadText(path)==File.ReadAllText(path),"BOM-aware text decoding changed");
            return Task.CompletedTask;
        });
    }

    public sealed class PausedSnapshot
    {
        public static Action? OnRead;
        string value="";
        public string Value {get=>value;set{OnRead?.Invoke();this.value=value;}}
    }
}
