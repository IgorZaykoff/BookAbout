// Восстанавливает старые адреса по примерам с однозначным и неоднозначным концом цитаты. Угадывание
// координат в неоднозначном случае сломало бы переход к оригиналу.

using BookForm;
using System.Text.Json;

static class EvidenceRecoveryChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert,string? saved=null)
    {
        StoryWork work=new("test",1,[new(1,1,0,26,"Автор"),new(2,2,26,38,"Название"),new(3,3,38,86,"Посвящение"),new(4,4,86,109,"Дата")],[]);
        string Reply(params int[] refs)=>JsonSerializer.Serialize(new{title="Заголовок",synopsis="Обзор",facts=refs.Select(n=>new{id="f"+n,text="Заметка "+n,level=25,kind="plot",events=Array.Empty<string>(),evidence=new[]{n}})});
        await test("legacy_end_offsets_recovered_as_a_complete_unambiguous_set",()=>{
            var result=RetellingProtocol.ParseCard(Reply(26,38,86,109),work);
            assert(result.Facts.SelectMany(f=>f.Evidence).SequenceEqual(new[]{1,2,3,4})&&result.ReferenceWarnings.Length==1,"Wrong recovered evidence");
            assert(result.Facts[0].Text=="Заметка 26","Fact rewritten");return Task.CompletedTask;
        });
        await test("ambiguous_mixed_unknown_and_single_offsets_are_never_guessed",()=>{
            foreach(var values in new[]{new[]{26,38},new[]{1,109},new[]{26,999},new[]{109}}){
                var result=RetellingProtocol.ParseCard(Reply(values),work);
                assert(result.Facts.SelectMany(f=>f.Evidence).All(n=>values.Contains(n)),"Guessed ambiguous reference");
            }
            var correct=RetellingProtocol.ParseCard(Reply(1,2,3,4),work);
            assert(correct.Facts.SelectMany(f=>f.Evidence).SequenceEqual(new[]{1,2,3,4})&&correct.ReferenceWarnings.Length==0,"Valid sentences changed");
            return Task.CompletedTask;
        });
        await test("new_generation_has_only_sentence_addresses_and_constrained_schema",async()=>{
            var model=new Capture();
            string input=JsonSerializer.Serialize(new{current=work.Lines.Select(l=>new{id=RetellingProtocol.SourceId(l),sentence=l.Sentence,text=l.Text}),sourceContext=work.Lines});
            string prefix=Path.Combine(root,"fresh");
            await RequestExecutor.Execute(new("prepare-test",RetellingProtocol.Prepare,input,prefix),model,default);
            using var doc=JsonDocument.Parse(model.Input!);
            assert(model.Input!.Contains("Автор")&&!model.Input.Contains("\\u0410"),"Cyrillic expanded into Unicode escape tokens");
            assert(doc.RootElement.GetProperty("current")[0].GetProperty("sentence").GetInt32()==1&&!model.Input!.Contains("s:1:0:26")&&!doc.RootElement.GetProperty("sourceContext")[0].TryGetProperty("Start",out _),"Offsets leaked into generation");
            var schema=JsonSerializer.SerializeToElement(RetellingProtocol.Schema(RetellingProtocol.Prepare,model.Input));
            var allowed=schema.GetProperty("properties").GetProperty("facts").GetProperty("items").GetProperty("properties").GetProperty("evidence").GetProperty("items").GetProperty("enum");
            assert(allowed.EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(new[]{1,2,3,4}),"Schema allows foreign addresses");
            model.Reject=true;
            await RequestExecutor.Execute(new("prepare-test",RetellingProtocol.Prepare,input,prefix),model,default);
            assert(model.Calls==1,"Cache miss on unchanged request");
        });
        if(saved!=null)await test("actual_failed_response_replayed_without_model_and_without_lost_facts",async()=>{
            var req=JsonDocument.Parse(File.ReadAllText(saved+".request.json"));
            string input=req.RootElement.GetProperty("Input").GetString()!;
            using var data=JsonDocument.Parse(input);
            var lines=data.RootElement.GetProperty("current").EnumerateArray().Select(l=>{
                var id=l.GetProperty("id").GetString()!.Split(':');
                return new StoryLine(l.GetProperty("sentence").GetInt32(),l.GetProperty("paragraph").GetInt32(),int.Parse(id[2]),int.Parse(id[3]),l.GetProperty("text").GetString()!);
            }).ToArray();
            var actual=new StoryWork("000000000-000000109",1,lines,[]);
            string prefix=Path.Combine(root,"actual-cached");
            File.Copy(saved+".response.json",prefix+".response.json");
            var model=new Capture{Reject=true};
            string raw=await RequestExecutor.Execute(new("prepare-"+actual.Key,RetellingProtocol.Prepare,input,prefix),model,default);
            var result=RetellingProtocol.ParseCard(raw,actual);
            assert(result.Facts.Length==4&&result.Facts.SelectMany(f=>f.Evidence).SequenceEqual(lines.Select(l=>l.Sentence))&&model.Calls==0,"Real failed response not recovered");
            var card=new RetellingCard(actual.Key,actual,result.Title,result.Synopsis,result.Facts,result.ReferenceWarnings);
            ResultStore.Write(Path.Combine(root,"recovered-card.json"),card);
            assert(ResultStore.Read<RetellingCard>(Path.Combine(root,"recovered-card.json")).Facts.Length==4,"Recovered checkpoint lost facts");
            string text=string.Concat(lines.Select(l=>l.Text));var structure=BookStructure.FromText(text);
            var book=new BookDocument("fixture.txt","Алые паруса","Грин",text,"",structure.Paragraphs,structure.Boundaries);
            TextChunk[] chunks=[new(1,0,text.Length,text.Length,"test",null,text,[])];
            var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"test","Fixture","fake",KinshipAnalysis.ChunkHash(chunks),1,1,true,[],[],[]);
            var graph=new EventGraph(EventProtocol.Version,people.BookId,EventAnalysis.Fingerprint(people),people.ChunkHash,1,1,true,[],[],[],[],[],[],[],[]);
            string folder=Path.Combine(root,"preparation-stage");
            ResultStore.Write(Path.Combine(folder,"preparation","work.json"),new[]{actual});
            var replay=new Capture{Response=raw};
            var cards=await SignificancePreparation.Load(book,chunks,folder,folder,people,graph,"Fixture","fake",LogicalBlocks.Build(book),new SignificanceSession(folder,replay,default),null,default);
            assert(cards.Length==1&&cards[0].Facts.Length==4&&cards[0].Facts.SelectMany(f=>f.Evidence).SequenceEqual(new[]{1,2,3,4}),"Preparation did not produce a complete card");
            replay.Reject=true;
            var restored=await SignificancePreparation.Load(book,chunks,folder,folder,people,graph,"Fixture","fake",LogicalBlocks.Build(book),new SignificanceSession(folder,replay,default),null,default);
            assert(restored[0].Facts.Length==4&&replay.Calls==1,"Completed preparation not reused on resume");
        });
    }
    public static async Task Measure(string root,string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(path));
        var r=doc.RootElement;
        var original=new GenerationRequest(r.GetProperty("Stage").GetString()!,r.GetProperty("System").GetString()!,r.GetProperty("Input").GetString()!,Path.Combine(root,"measure"));
        var corrected=RetellingProtocol.PrepareEvidenceRequest(original);
        using var before=JsonDocument.Parse(original.Input);using var after=JsonDocument.Parse(corrected.Input);
        if(!JsonElement.DeepEquals(before.RootElement,after.RootElement))throw new Exception("Serialization changed request content");
        using var http=new System.Net.Http.HttpClient();using var model=new KinshipModel(http,"LM Studio","gemma-4-12b-it-qat","");
        int oldTokens=await model.CountAsync(original.System,original.Input,default),newTokens=await model.CountAsync(corrected.System,corrected.Input,default);
        var budget=await model.GetBudgetAsync(default);
        var report=new{OldCharacters=original.Input.Length,NewCharacters=corrected.Input.Length,OldTokens=oldTokens,NewTokens=newTokens,Limit=budget.InputLimit,ContentUnchanged=true};
        ResultStore.Write(Path.Combine(root,"real-token-budget.json"),report);Console.WriteLine(JsonSerializer.Serialize(report));
        if(newTokens>=oldTokens||newTokens>budget.InputLimit)throw new Exception("Real request still exceeds budget");
    }
    sealed class Capture:IKinshipModel
    {
        public int Calls;public bool Reject;public string? Input;public string Response="{}";
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){if(Reject)throw new Exception("Unexpected model call");Calls++;Input=input;return Task.FromResult(Response);}
    }
}
