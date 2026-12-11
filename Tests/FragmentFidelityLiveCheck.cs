// Запускает предметную проверку верности фрагментов на указанном материале. Это явный режим работы с
// моделью для проверки качества текста.

using BookForm;
using System.Text.Json;

// Explicit diagnostic on saved inputs. Never modifies a book or accepted text.
static class FragmentFidelityLiveCheck
{
    public static async Task Run(string output,string list,string profilePath,string keyPath,string modeFolder,string cache){
        var profile=ResultStore.Read<StageModelProfile>(profilePath);profile.Validate();
        if(profile.For("verification") is not {Provider:"GPT API",Model:StageModels.Luna})throw new InvalidDataException("This experiment permits only Luna for verification.");
        using var http=new HttpClient{Timeout=Timeout.InfiniteTimeSpan};
        await using var model=new StageModelRouter(http,profile,File.ReadAllText(keyPath).Trim(),cache);
        using var accounting=RetellingAccounting.Begin(modeFolder);
        var session=new SignificanceSession(output,model,default);
        var bookDirectory=new DirectoryInfo(modeFolder);
        while(bookDirectory!=null&&!File.Exists(Path.Combine(bookDirectory.FullName,"book.json")))bookDirectory=bookDirectory.Parent;
        if(bookDirectory==null)throw new InvalidDataException("Cannot locate authoritative book for source-context diagnostic.");
        var book=ResultStore.Read<BookDocument>(Path.Combine(bookDirectory.FullName,"book.json"));
        string logicalPath=Path.Combine(new DirectoryInfo(modeFolder).Parent!.Parent!.Parent!.FullName,"logical-blocks.json");
        var units=FragmentGraph.Units(book,ResultStore.Read<LogicalBlockIndex>(logicalPath)).ToDictionary(u=>u.Id);
        foreach(string path in ResultStore.Read<string[]>(list)){
            using var document=JsonDocument.Parse(File.ReadAllText(path));var saved=document.RootElement.GetProperty("Input");
            var edit=RetellingProtocol.Parse<FragmentReplacement[]>(saved.GetProperty("edited").GetRawText());
            var sources=saved.GetProperty("original").EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>{var unit=units[x.GetProperty("id").GetString()!];return book.Text[unit.Start..unit.End];});
            var scopes=saved.GetProperty("original").EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.TryGetProperty("scope",out var scope)?scope.GetString()!:"current");
            var ids=edit.SelectMany(r=>r.Sources.Length>0?r.Sources:[r.Id]).ToHashSet();
            int start=ids.Min(id=>units[id].Start);
            foreach(var context in units.Values.Where(u=>u.End>start-5500&&u.End<=start)){
                sources[context.Id]=book.Text[context.Start..context.End];scopes[context.Id]="preceding-context";
            }
            sources=sources.OrderBy(p=>units[p.Key].Start).ToDictionary(p=>p.Key,p=>p.Value);
            var index=new FragmentEvidenceIndex(sources);
            var input=new{mode=saved.GetProperty("mode").GetString(),outputTarget=saved.GetProperty("outputTarget").GetInt32(),original=index.ForModel(scopes),edited=edit,editableUnits=ids,previousTail=saved.GetProperty("previousTail").GetString(),readerState=saved.GetProperty("readerState")};
            string raw=await FragmentRequests.Read(session,"fragment-fidelity-diagnostic-"+Path.GetFileNameWithoutExtension(path),FragmentProtocol.Fidelity,input,r=>FragmentRetelling.ValidateAudit(index.ResolveFidelity(r),[],new(edit),ids,sources));
            var result=index.ResolveFidelity(raw);ResultStore.Write(Path.Combine(output,Path.GetFileName(path)),new{Source=path,Audit=result});
            Console.WriteLine(JsonSerializer.Serialize(new{Source=Path.GetFileName(path),result.Issues},ResultStore.Json));
            var focus=edit.MaxBy(r=>r.Text.Length)!;var focusIds=(focus.Sources.Length>0?focus.Sources:[focus.Id]).ToHashSet();
            var roleText=new FragmentEvidenceIndex(new Dictionary<string,string>{{focus.Id,focus.Text}},"t");
            string sourceRaw=await FragmentRequests.Read(session,"fragment-fidelity-source-roles-diagnostic-"+Path.GetFileNameWithoutExtension(path),FragmentProtocol.SourceRoles,new{original=index.ForModel(scopes)},r=>index.ResolveBindings(r));
            var sourceRoles=index.ResolveBindings(sourceRaw);ResultStore.Write(Path.Combine(output,"source-roles.json"),sourceRoles);
            var focusInput=new{mode=saved.GetProperty("mode").GetString(),original=index.ForModel(scopes),sourceRoles,edited=new[]{focus},editedEvidence=roleText.ForModel(),editableUnits=focusIds};
            string rolesRaw=await FragmentRequests.Read(session,"fragment-fidelity-attribution-diagnostic-"+Path.GetFileNameWithoutExtension(path),FragmentProtocol.Attribution,focusInput,r=>FragmentRetelling.ValidateAudit(index.ResolveRoles(r,roleText),[],new([focus]),focusIds,sources));
            var roles=index.ResolveRoles(rolesRaw,roleText);ResultStore.Write(Path.Combine(output,"attribution-"+Path.GetFileName(path)),roles);
            Console.WriteLine(JsonSerializer.Serialize(new{Attribution=roles.Issues},ResultStore.Json));
        }
    }
}
