// Воспроизводит первый отказ обработки на переданных данных. Нужен для анализа конкретного примера с
// исходными материалами запуска.

using System.Text.Json;
using BookForm;

internal static class FirstRejection
{
    private sealed class Rejected(string reason) : Exception(reason);

    internal static async Task Run(string output,string data,string bookId,string modelId,string? resume=null)
    {
        var book=ResultStore.Read<BookDocument>(Path.Combine(data,"books",bookId,"book.json"));
        string folder=NonfictionWork.Workspace(data,book,NonfictionGraphPipeline.Original);
        using var plan=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"working","part-plan.json")));
        var byId=NonfictionSourceIndex.Build(book,Path.Combine(data,"books",bookId,"source.fb2")).Sources.ToDictionary(r=>r.Id);
        var parts=plan.RootElement.GetProperty("Parts").Deserialize<NonfictionPart[]>(ResultStore.Json)!;
        await using var model=new NonfictionLocalModel(modelId);
        int requests=0;
        using var previous=resume==null?null:JsonDocument.Parse(File.ReadAllText(resume));
        var replay=previous?.RootElement;
        string? lastTrace=null;
        int replayed=0;
        Directory.CreateDirectory(AppLog.Folder);
        if(Directory.EnumerateFiles(AppLog.Folder,"*.request.json").Any())
            throw new InvalidOperationException("Для отдельного опыта нужна новая папка журналов.");
        for(int i=0;i<parts.Length;i++)
        {
            var p=parts[i];
            var input=new NonfictionParts.Input(p,p.Sources.Select(id=>byId[id]).ToArray(),p.Context.Select(id=>byId[id]).ToArray());
            try
            {
                var draft=await NonfictionPartReading.Draft(input,async(prompt,payload,ct)=>
                {

                    string wire=JsonSerializer.Serialize(payload,NonfictionGraphModels.Json);
                    string raw;
                    if(replay is {} saved && saved.GetProperty("Id").GetString()==p.Id && replayed==0)
                    {
                        string trace=saved.GetProperty("Request").GetString()!;
                        using var packet=JsonDocument.Parse(File.ReadAllText(trace));
                        if(packet.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!=ContextPack.Pack(wire))
                            throw new InvalidOperationException("Исходный фрагмент сохранённого ответа отличается.");
                        lastTrace=trace;
                        raw=File.ReadAllText(saved.GetProperty("Response").GetString()!);
                        replayed++;
                    }
                    else
                    {
                        requests++;
                        lastTrace=null;
                        raw=await model.ExtractAsync(prompt+NonfictionGraphPipeline.LiteraryStyle,wire,ct);
                    }
                    try{return RetellingProtocol.Parse<NonfictionPartReading.Reading>(raw);}
                    catch(JsonException e){throw new Rejected("Ошибка чтения JSON: "+e.Message);}
                },default,literary:true,onRejected: reason=>throw new Rejected(reason));
                if(draft.Candidate==null)throw new Rejected(draft.Reason);
                ResultStore.Write(Path.Combine(output,"accepted",$"{i+1:D4}.json"),draft.Candidate);
            }
            catch(Exception e) when(e is Rejected or GenerationInterruptedException)
            {
                var request=lastTrace??Directory.GetFiles(AppLog.Folder,"*.request.json").Order(StringComparer.Ordinal).Last();
                var response=request[..^".request.json".Length]+".content.txt";
                ResultStore.Write(Path.Combine(output,"rejection.json"),new {book.Title,Model=modelId,Part=i+1,p.Id,p.Section,
                    p.FirstParagraph,p.LastParagraph,Requests=requests,Replayed=replayed,Reason=e.Message,Request=request,Response=response});
                Console.WriteLine($"Часть {i+1}; запрос {requests}. {e.Message}");
                return;
            }
        }
        Console.WriteLine($"Все {parts.Length} черновиков приняты.");
    }
}
