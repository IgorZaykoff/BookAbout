// Историческая команда диагностики провайдера Ollama. Наличие сценария в тестовом проекте не даёт ему
// разрешения на облачную генерацию.

using BookForm;
using System.Net.Http;
using System.Text.Json;

static class OllamaSmoke
{
    public static async Task StartRetelling(string root,string chunkFolder,bool replay=false)
    {
        string bookFolder=Directory.GetParent(chunkFolder)!.Parent!.FullName;
        string Pointer(string name){using var json=JsonDocument.Parse(File.ReadAllText(Path.Combine(chunkFolder,name)));return json.RootElement.GetProperty("Folder").GetString()!;}
        string characterPath=Path.Combine(Pointer("latest-kinship.json"),"relations.json"),eventPath=Path.Combine(Pointer("latest-events.json"),"events.json");
        string characterHash=ResultStore.Hash(File.ReadAllText(characterPath)),eventHash=ResultStore.Hash(File.ReadAllText(eventPath));
        var book=ResultStore.Read<BookDocument>(Path.Combine(bookFolder,"book.json"));var people=ResultStore.Read<KinshipGraph>(characterPath);var events=ResultStore.Read<EventGraph>(eventPath);
        string folder=SignificanceRetelling.Folder(chunkFolder,people,events,"Ollama","gemma4:31b");
        string prepared=Path.Combine(folder,"preparation");
        var previous=Directory.Exists(prepared)?Directory.GetFiles(prepared,"*.json").Where(p=>Path.GetFileName(p)!="work.json"&&Path.GetFileName(p)!="reused-from.json").ToDictionary(p=>p,p=>ResultStore.Hash(File.ReadAllText(p))):[];
        using var guard=new FileStream(Path.Combine(Directory.GetParent(bookFolder)!.Parent!.FullName,"processing.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        using var http=new HttpClient{Timeout=TimeSpan.FromMinutes(3)};using var model=new KinshipModel(http,"Ollama","gemma4:31b",""){TracePrefix=Path.Combine(folder,"requests","startup-check")};
        var once=new SingleRequest(model,replay?0:1);string? error=null;
        try{await SignificanceRetelling.Run(book,Chunking.LoadChunks(chunkFolder,book),chunkFolder,people,events,"Ollama","gemma4:31b","25",once,null,null,default);}
        catch(OperationCanceledException)when(once.StoppedAtLimit){}
        catch(Exception e){error=AppLog.Redact(e.ToString());}
        var cards=Directory.Exists(Path.Combine(folder,"preparation"))?Directory.GetFiles(Path.Combine(folder,"preparation"),"*.json").Where(p=>Path.GetFileName(p)!="work.json"&&Path.GetFileName(p)!="reused-from.json").Select(ResultStore.Read<RetellingCard>).ToArray():[];
        bool unchanged=ResultStore.Hash(File.ReadAllText(characterPath))==characterHash&&ResultStore.Hash(File.ReadAllText(eventPath))==eventHash;
        bool previousPreserved=previous.All(p=>File.Exists(p.Key)&&ResultStore.Hash(File.ReadAllText(p.Key))==p.Value);
        bool passed=error==null&&once.Requests==(replay?0:1)&&cards.Length>previous.Count&&unchanged&&previousPreserved;
        ResultStore.Write(Path.Combine(root,"retelling-start.json"),new{Passed=passed,once.Requests,SavedCardsBefore=previous.Count,SavedCards=cards.Length,SavedFacts=cards.Sum(c=>c.Facts.Length),InputGraphsUnchanged=unchanged,PreviousCardsUnchanged=previousPreserved,StructuralCards=cards.Count(c=>c.Facts.Length==0),Folder=folder,Error=error});
        Console.WriteLine($"Real retelling start: passed={passed}; requests={once.Requests}; saved cards={cards.Length}; input graphs unchanged={unchanged}");
        if(error!=null)Console.WriteLine(error);if(!passed)Environment.ExitCode=1;
    }
    sealed class SingleRequest(KinshipModel model,int limit):IKinshipModel
    {
        public int Requests;public bool StoppedAtLimit;
        public Task<ContextBudget> GetBudgetAsync(CancellationToken token)=>model.GetBudgetAsync(token);
        public Task<int> CountAsync(string system,string input,CancellationToken token){if(Requests>=limit){StoppedAtLimit=true;throw new OperationCanceledException("Startup verified; stop before next request.");}return model.CountAsync(system,input,token);}
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){if(Requests>=limit){StoppedAtLimit=true;throw new OperationCanceledException("Startup verified; stop before next request.");}Requests++;return model.ExtractAsync(system,input,token);}
    }
    // One small real request through the same adapter as the application; no book reprocessing.
    public static async Task Run(string root)
    {
        using var http=new HttpClient{Timeout=TimeSpan.FromMinutes(3)};
        using var model=new KinshipModel(http,"Ollama","gemma4:31b",""){TracePrefix=Path.Combine(root,"probe")};
        try{
            var budget=await model.GetBudgetAsync(default);
            string response=await model.ExtractAsync("Return only a JSON object with a participants array containing the names explicitly stated in the supplied scene. Do not add names.","Анна предупредила Бориса о наводнении. Борис увёл детей на холм.",default);
            ResultStore.Text(Path.Combine(root,"response.json"),response);
            using var json=JsonDocument.Parse(response);
            string[] people=json.RootElement.GetProperty("participants").EnumerateArray().Select(p=>p.GetString()!).ToArray();
            bool passed=people.Length==2&&people.Contains("Анна")&&people.Contains("Борис");
            ResultStore.Write(Path.Combine(root,"verification.json"),new{Passed=passed,budget.Capacity,Participants=people});
            Console.WriteLine($"Ollama gemma4:31b: valid JSON={passed}; participants={people.Length}; capacity={budget.Capacity}");
            if(!passed)Environment.ExitCode=1;
        }catch(Exception e){ResultStore.Write(Path.Combine(root,"verification.json"),new{Passed=false,Error=AppLog.Redact(e.ToString())});Console.WriteLine(AppLog.Redact(e.ToString()));Environment.ExitCode=1;}
    }
}
