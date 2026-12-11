// Утилита воспроизведения черновика по блокам научпопа. Раздельные команды для черновика и завершения
// позволяют проверить уже сохранённый этап.

using BookForm;
using System.Diagnostics;
using System.Text.Json;

internal static class BlockDraftPilot
{
    internal static void VerifySaved(string data,string bookId)
    {
        var book=ResultStore.Read<BookDocument>(Path.Combine(data,"books",bookId,"book.json"));
        var rows=NonfictionSourceIndex.Build(book).Sources.ToDictionary(r=>r.Id);
        var folder=NonfictionWork.Workspace(data,book,NonfictionGraphPipeline.Original);
        using var plan=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"working","part-plan.json")));
        var parts=plan.RootElement.GetProperty("Parts").Deserialize<NonfictionPart[]>(ResultStore.Json)!.ToDictionary(p=>p.Id);
        var saved=Directory.GetFiles(Path.Combine(folder,"working","drafts"),"*.json");
        int compatible=0;
        foreach(var path in saved)
        {
            var old=ResultStore.Read<NonfictionPartReading.Candidate>(path);
            if(!parts.TryGetValue(old.Edition.Part.Id,out var part))continue;
            var input=new NonfictionParts.Input(part,part.Sources.Select(id=>rows[id]).ToArray(),part.Context.Select(id=>rows[id]).ToArray());
            if(NonfictionPartReading.Matches(input,old))compatible++;
        }
        Console.WriteLine($"{compatible}/{saved.Length} сохранённых черновиков совместимы с разметкой из {parts.Count} частей.");
        if(compatible!=saved.Length)throw new InvalidDataException("Сохранённая разметка не совпадает.");
    }
    internal static async Task Finish(string output,string sample,string model)
    {
        using var report=JsonDocument.Parse(File.ReadAllText(sample));
        var rows=report.RootElement.GetProperty("original").Deserialize<NonfictionSource[]>(ResultStore.Json)!;
        string original=string.Join("\n",rows.GroupBy(r=>r.Paragraph).Select(p=>string.Concat(p.Select(r=>r.Text)).Trim()));
        var book=new BookDocument("pilot.txt","Контрольный фрагмент «Суммы технологии»","Станислав Лем",original,"");
        await using var writer=new NonfictionLocalModel(model);
        var prep=new NonfictionGraphPipeline.Preparation("",new ChunkSettings(),(_,_)=>Task.FromResult(new Dictionary<int,double>()),
            null,NonfictionLocalModel.SourceIdentity){Writer=writer,WriterIdentity=writer.Identity,Literary=true,FinalLiterary=true,BlockDrafts=true};
        var result=await NonfictionGraphPipeline.RunAll(output,book,NonfictionGraphPipeline.Original,0,null,default,prep);
        var path=Path.Combine(NonfictionWork.Workspace(output,book,NonfictionGraphPipeline.Original),"result.json");
        bool ready=Nonfiction.Ready(result)&&File.Exists(path)&&result.Nonfiction?.LiteraryPolicy==NonfictionLiteraryPass.Policy;
        ResultStore.Write(Path.Combine(output,"finish-check.json"),new {ready,result.Nonfiction?.Limitations,
            policy=result.Nonfiction?.LiteraryPolicy,text=result.Text,parts=result.Nonfiction?.SemanticParts?.Length});
        Console.WriteLine($"Готовность контрольного фрагмента: {ready}.");
    }
    internal static async Task Run(string output,string data,string bookId,string model,string? previousRun=null,bool replayOnly=false,int holdoutOffset=0)
    {
        var book=ResultStore.Read<BookDocument>(Path.Combine(data,"books",bookId,"book.json"));
        var rows=NonfictionSourceIndex.Build(book).Sources.ToDictionary(r=>r.Id);
        var folder=NonfictionWork.Workspace(data,book,NonfictionGraphPipeline.Original);
        var drafts=Directory.EnumerateFiles(Path.Combine(folder,"working","drafts"),"*.json")
            .Order(StringComparer.Ordinal).Select(ResultStore.Read<NonfictionPartReading.Candidate>).ToArray();
        var selected=holdoutOffset>0?drafts.Where(d=>!d.Combined&&!d.Difficult).Skip(holdoutOffset).Take(8).ToArray():drafts.GroupBy(d=>d.Combined?"long":d.Difficult?"complex":"ordinary")
            .SelectMany(g=>g.Take(8)).ToArray();
        var cache=new Dictionary<string,string>();
        var recoveredRows=new Dictionary<(string,int),NonfictionBlockDraft.RowRepair>();
        if(previousRun!=null)
            foreach(string request in previousRun.Split(';').SelectMany(run=>Directory.EnumerateFiles(Path.Combine(run,"logs"),"*.request.json")))
            {
                var reply=request[..^".request.json".Length]+".content.txt";
                if(!File.Exists(reply))continue;
                using var json=JsonDocument.Parse(File.ReadAllText(request));
                var messages=json.RootElement.GetProperty("messages");
                cache[Key(messages[0].GetProperty("content").GetString()!,messages[1].GetProperty("content").GetString()!)]=reply;
                if(replayOnly)
                {
                    var props=json.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("properties");
                    var shape=props.TryGetProperty("rows",out var map)?
                        map.GetProperty("properties").EnumerateObject().First().Value.GetProperty("properties").TryGetProperty("group",out _)?"grouped":"repair":"blocks";
                    cache[Key(shape,messages[1].GetProperty("content").GetString()!)]=reply;
                }
                if(messages[0].GetProperty("content").GetString()==NonfictionBlockDraft.RowDraftPrompt||
                    !json.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema")
                    .GetProperty("properties").TryGetProperty("rows",out _))continue;
                using var payload=JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                var core=payload.RootElement.GetProperty("core").EnumerateArray().ToArray();
                var owners=selected.Where(d=>d.Edition.Part.Section==payload.RootElement.GetProperty("section").GetString() &&
                    core.All(r=>r.GetProperty("id").GetInt32() is int i && i>0 && i<=d.Edition.Part.Sources.Length &&
                        rows[d.Edition.Part.Sources[i-1]].Text==r.GetProperty("text").GetString())).ToArray();
                if(owners.Length!=1)continue;
                try{
                    var prior=RetellingProtocol.Parse<NonfictionBlockDraft.Reply>(File.ReadAllText(reply));
                    foreach(var (key,value) in prior.Rows??[])
                        if(int.TryParse(key,out int id)&&value!=null&&value.Role!="unresolved")
                            recoveredRows[(owners[0].Edition.Part.Id,id)]=value;
                }catch(Exception e)when(e is InvalidDataException or JsonException){}
            }
        static string Key(string prompt,string payload)=>SignificanceSession.Hash(new {prompt,payload});
        await using var gemma=new NonfictionLocalModel(model);
        await Parallel.ForEachAsync(selected,new ParallelOptions{MaxDegreeOfParallelism=3},async(old,ct)=>
        {
            var part=old.Edition.Part;
            var destination=Path.Combine(output,SignificanceSession.Hash(new {part.Id,NonfictionBlockDraft.Prompt})+".json");
            if(File.Exists(destination))return;
            var input=new NonfictionParts.Input(part,part.Sources.Select(k=>rows[k]).ToArray(),part.Context.Select(k=>rows[k]).ToArray());
            var timer=Stopwatch.StartNew();
            int requests=0;
            int corrections=0;
            var result=await NonfictionBlockDraft.Draft(input,async(prompt,payload,token)=>
            {
                var json=JsonSerializer.Serialize(payload,NonfictionGraphModels.Json);
                if(prompt==NonfictionBlockDraft.RepairPrompt)corrections++;
                if(cache.TryGetValue(Key(prompt,json),out string? reply))
                    return RetellingProtocol.Parse<NonfictionBlockDraft.Reply>(File.ReadAllText(reply));
                if(replayOnly && cache.TryGetValue(Key(prompt==NonfictionBlockDraft.RowDraftPrompt?"grouped":
                    prompt==NonfictionBlockDraft.RepairPrompt?"repair":"blocks",json),out reply))
                    return RetellingProtocol.Parse<NonfictionBlockDraft.Reply>(File.ReadAllText(reply));
                var retained=new Dictionary<string,NonfictionBlockDraft.RowRepair>();
                if(prompt==NonfictionBlockDraft.RepairPrompt)
                {
                    using var body=JsonDocument.Parse(json);
                    var root=body.RootElement;
                    var needed=root.GetProperty("core").EnumerateArray().Where(r=>{
                        int id=r.GetProperty("id").GetInt32();
                        if(!recoveredRows.TryGetValue((part.Id,id),out var row))return true;
                        retained[id.ToString()]=row;
                        return false;
                    }).ToArray();
                    if(needed.Length==0)return new NonfictionBlockDraft.Reply("",[],[]){Rows=retained};
                    json=JsonSerializer.Serialize(new {part.Section,core=needed,context=root.GetProperty("context")},NonfictionGraphModels.Json);
                }
                if(replayOnly)return retained.Count==0?null:new NonfictionBlockDraft.Reply("",[],[]){Rows=retained};
                if(await gemma.CountAsync(prompt,json,token)>(await gemma.GetBudgetAsync(token)).InputLimit)return null;
                Interlocked.Increment(ref requests);
                try{
                    var answer=RetellingProtocol.Parse<NonfictionBlockDraft.Reply>(await gemma.ExtractAsync(prompt,json,token));
                    if(answer.Rows!=null)foreach(var row in retained)answer.Rows.TryAdd(row.Key,row.Value);
                    return answer;
                }
                catch(Exception e) when(e is JsonException or InvalidDataException){return null;}
            },ct,replayOnly?null:gemma);
            ResultStore.Write(destination,new {part.Id,part.Section,old.Combined,old.Difficult,requests,corrections,seconds=timer.Elapsed.TotalSeconds,
                accepted=result.Candidate!=null,result.Reason,original=input.Rows,previous=old.Edition.Reading,current=result.Candidate?.Edition.Reading});
            Console.WriteLine($"{part.Id} {requests} {result.Candidate!=null} {timer.Elapsed.TotalSeconds:F0}s");
        });
    }
}
