// Подаёт ответы с ошибками синтаксиса и структуры. Восстановление должно соблюдать число элементов,
// лимит повторов и возможность переиграть сохранённый ответ.

using BookForm;
using System.Text.Json;

static class JsonRecoveryChecks
{
    public static async Task MeasureSavedRequest(string root,string prefix){
        using var request=JsonDocument.Parse(File.ReadAllText(prefix+".request.json"));
        string system=request.RootElement.GetProperty("System").GetString()!,input=request.RootElement.GetProperty("Input").GetString()!,raw=File.ReadAllText(prefix+".response.json"),error="";
        try{using var doc=JsonDocument.Parse(raw);}catch(JsonException ex){error=ex.Message;}
        using var http=new System.Net.Http.HttpClient();using var model=new KinshipModel(http,"Ollama","gemma4:31b","");
        string payload=JsonResponseRecovery.Input(system,input,raw,error);
        int count=await model.CountAsync(JsonResponseRecovery.Instructions,payload,default);
        ResultStore.Write(Path.Combine(root,"saved-request-budget.json"),new{InputTokens=count,Limit=StoryProtocol.InputLimit,PayloadCharacters=payload.Length,GenerationRequests=0,Fits=count<=StoryProtocol.InputLimit});
        Console.WriteLine($"Saved-response repair: {count}/{StoryProtocol.InputLimit} input tokens (provider estimate); no generation.");
        if(count>StoryProtocol.InputLimit)Environment.ExitCode=1;
    }
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("json_shape_enforces_requested_paragraph_count",()=>{
            string input="{\"paragraphCount\":2,\"source\":[{\"id\":\"r1\"}],\"obligations\":[]}";
            var schema=JsonSerializer.SerializeToElement(StoryProtocol.Schema(SignificanceAbout.WritePrompt,input));
            foreach(int count in new[]{0,1,2,3}){
                var response=JsonSerializer.SerializeToElement(new{paragraphs=Enumerable.Range(0,count).Select(i=>new{text="Абзац "+i,sources=new[]{"r1"}}).ToArray()});
                bool rejected=false;
                try{ModelJsonShape.Validate(response,schema);}catch(JsonException ex){rejected=true;assert(ex.Message.Contains("$.paragraphs"),"Array bound error lost the response address");}
                assert(rejected==(count!=2),"Requested paragraph count was ignored or exact count rejected");
            }
            return Task.CompletedTask;
        });
        foreach(bool tooMany in new[]{false,true})await test("json_paragraph_count_repair_"+(tooMany?"too_many":"too_few"),async()=>{
            string input="{\"paragraphCount\":2,\"source\":[{\"id\":\"r1\"}],\"obligations\":[]}";
            string raw=JsonSerializer.Serialize(new{paragraphs=Enumerable.Range(0,tooMany?3:1).Select(i=>new{text="Сохранённый абзац "+i,sources=new[]{"r1"}}).ToArray()});
            string corrected="{\"paragraphs\":[{\"text\":\"Первая часть.\",\"sources\":[\"r1\"]},{\"text\":\"Вторая часть.\",\"sources\":[\"r1\"]}]}";
            string prefix=Path.Combine(root,"paragraph-count-"+tooMany,"request");ResultStore.Text(prefix+".response.json",raw);
            var model=new ParagraphRepair(raw,corrected);
            string accepted=await JsonResponseRecovery.Read(raw,prefix,SignificanceAbout.WritePrompt,input,model,default);
            assert(RetellingVariantGate.Read(accepted).Length==2&&model.Calls==1,"Wrong count bypassed recovery or repair count changed");
            string replay=await JsonResponseRecovery.Read(raw,prefix,SignificanceAbout.WritePrompt,input,model,default);
            assert(replay==accepted&&model.Calls==1&&File.ReadAllText(prefix+".response.json")==raw,"Replay regenerated repair or overwrote original response");
        });
        await test("json_paragraph_count_invalid_repair_is_not_retried",async()=>{
            string input="{\"paragraphCount\":2,\"source\":[{\"id\":\"r1\"}],\"obligations\":[]}";
            string raw="{\"paragraphs\":[{\"text\":\"Сохранённый текст.\",\"sources\":[\"r1\"]}]}";
            string prefix=Path.Combine(root,"paragraph-count-rejected","request");ResultStore.Text(prefix+".response.json",raw);
            var model=new ParagraphRepair(raw,raw);
            for(int replay=0;replay<2;replay++){
                try{await JsonResponseRecovery.Read(raw,prefix,SignificanceAbout.WritePrompt,input,model,default);throw new Exception("Repair with wrong paragraph count was accepted");}
                catch(InvalidDataException ex){assert(ex.InnerException is JsonException,"Rejected repair lost structural failure");}
            }
            assert(model.Calls==1&&File.ReadAllText(prefix+".response.json")==raw,"Invalid repair was retried or original response lost");
        });
        await test("json_shape_rejects_wrong_reference_types_before_candidate_reader",async()=>{
            string input="{\"paragraphCount\":1,\"source\":[{\"id\":\"r1\"}],\"obligations\":[]}";
            string prefix=Path.Combine(root,"shape-repair","request"),raw="{\"paragraphs\":[{\"text\":\"Пример.\",\"sources\":[1849,1850]}]}";
            ResultStore.Text(prefix+".response.json",raw);var model=new ShapeRepair();
            string accepted=await JsonResponseRecovery.Read(raw,prefix,SignificanceProtocol.Edit,input,model,default);
            assert(RetellingVariantGate.Read(accepted)[0][0].Sources.SequenceEqual(new[]{"r1"})&&model.Calls==1,"Typed recovery failed");
            await JsonResponseRecovery.Read(raw,prefix,SignificanceProtocol.Edit,input,model,default);
            assert(model.Calls==1&&File.ReadAllText(prefix+".response.json")==raw,"Replay lost raw response or regenerated repair");
            foreach(string invalid in new[]{"{\"paragraphs\":null}","{\"paragraphs\":[{\"text\":true,\"sources\":[]}]}","{\"paragraphs\":[{\"text\":\"Пример.\",\"sources\":[\"unknown\"]}]}","{}"}){
                using var doc=JsonDocument.Parse(invalid);try{ModelJsonShape.Validate(doc.RootElement,JsonSerializer.SerializeToElement(StoryProtocol.Schema(SignificanceProtocol.Edit,input)));throw new Exception("Invalid structure accepted");}catch(JsonException){}
            }
        });
        foreach(bool rejects in new[]{false,true})await test("json_protocol_recovery_"+(rejects?"bounded_failure":"cached_success"),async()=>{
            string folder=Path.Combine(root,"json-recovery-"+rejects);
            SignificanceObject[] objects=[new("o1","event","Событие",[],[]),new("o2","event","Последствие",[],[])];
            var model=new RecoveryModel{RejectRepair=rejects};
            async Task Run(){
                try{
                    var rows=await SignificancePreparation.Rate(objects,[],[],folder,new SignificanceSession(folder,model,default),null,default);
                    assert(!rejects&&rows.Length==2&&rows[0].Weight==5&&rows[1].Requires.SequenceEqual(new[]{"o1"}),"Accepted invalid repair or lost judgments");
                }catch(InvalidDataException ex){assert(rejects&&ex.InnerException is JsonException,"Repair failure lost protocol details");}
            }
            await Run();assert(model.Calls==2,"Expected one original request plus one repair");
            await Run();assert(model.Calls==2,"Restart regenerated pending ratings or repeated failed repair");
            string original=Directory.GetFiles(Path.Combine(folder,"requests"),"*.response.json").Single(p=>!p.Contains(".repair-"));
            assert(File.ReadAllText(original)==RecoveryModel.Broken,"Raw response was overwritten");
            assert(Directory.GetFiles(Path.Combine(folder,"requests"),"*.repair-*.response.json").Length==1,"Repair response missing");
        });
        await test("json_repair_respects_input_budget_and_never_splits_source",async()=>{
            var model=new RecoveryModel{TooLarge=true};string prefix=Path.Combine(root,"repair-budget","request");
            try{await JsonResponseRecovery.Read(RecoveryModel.Broken,prefix,SignificanceProtocol.Rate,"{\"objects\":[{\"Id\":\"o1\"}]}",model,default);throw new Exception("Oversized repair sent");}
            catch(InvalidDataException){assert(model.Calls==0&&!File.Exists(prefix+".started.json"),"Oversized repair generated tokens");}
        });
        await test("json_repair_context_contains_only_protocol_data_without_unicode_expansion",()=>{
            string input=JsonSerializer.Serialize(new{objects=new[]{new{Id="o1",Text=new string('я',50000)}}});
            string serialized=JsonResponseRecovery.Input(SignificanceProtocol.Rate,input,RecoveryModel.Broken,"Syntax error");
            using var doc=JsonDocument.Parse(serialized);
            assert(doc.RootElement.EnumerateObject().Select(p=>p.Name).SequenceEqual(new[]{"schema","response","error"}),"Source material leaked into format repair");
            assert(serialized.Length<3000&&serialized.Contains("Причина")&&!serialized.Contains("\\u041"),"Repair inflated Cyrillic text");
            assert(JsonSerializer.Serialize(StoryProtocol.Schema(JsonResponseRecovery.Instructions,serialized))==JsonSerializer.Serialize(StoryProtocol.Schema(SignificanceProtocol.Rate,input)),"Original schema lost");
            assert(KinshipModel.CloudInstructions(JsonResponseRecovery.Instructions,serialized)==JsonResponseRecovery.Instructions,"Schema duplicated in cloud repair");
            return Task.CompletedTask;
        });
    }
    sealed class ParagraphRepair(string original,string corrected):IKinshipModel{
        public int Calls;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(500);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            Calls++;using var doc=JsonDocument.Parse(input);
            if(system!=JsonResponseRecovery.Instructions||doc.RootElement.GetProperty("response").GetString()!=original||!doc.RootElement.GetProperty("error").GetString()!.Contains("$.paragraphs"))throw new Exception("Paragraph count recovery lost its original response or validator error");
            var paragraphs=doc.RootElement.GetProperty("schema").GetProperty("properties").GetProperty("paragraphs");
            if(paragraphs.GetProperty("minItems").GetInt32()!=2||paragraphs.GetProperty("maxItems").GetInt32()!=2)throw new Exception("Repair lost requested paragraph count");
            return Task.FromResult(corrected);
        }
    }
    sealed class ShapeRepair:IKinshipModel{
        public int Calls;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(500);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){Calls++;using var doc=JsonDocument.Parse(input);
            if(system!=JsonResponseRecovery.Instructions||!doc.RootElement.GetProperty("error").GetString()!.Contains("$.paragraphs[0].sources[0]"))throw new Exception("Type error lacks address");
            return Task.FromResult("{\"paragraphs\":[{\"text\":\"Пример.\",\"sources\":[\"r1\"]}]}");}
    }
    sealed class RecoveryModel:IKinshipModel
    {
        public const string Good="{\"ratings\":[{\"id\":\"o1\",\"weight\":5,\"reason\":\"Причина\",\"essential\":false,\"requires\":[]},{\"id\":\"o2\",\"weight\":8,\"reason\":\"Последствие\",\"essential\":true,\"requires\":[\"o1\"]}]}";
        public static readonly string Broken=Good.Replace("},{\"id\":\"o2\"","},\"id\":\"o2\"");
        public int Calls;public bool RejectRepair,TooLarge;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(TooLarge?100000:1000);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            Calls++;if(system!=JsonResponseRecovery.Instructions)return Task.FromResult(Broken);
            using var doc=JsonDocument.Parse(input);
            if(doc.RootElement.GetProperty("response").GetString()!=Broken)throw new Exception("Original response missing");
            string originalSchema=doc.RootElement.GetProperty("schema").GetRawText();
            if(JsonSerializer.Serialize(StoryProtocol.Schema(system,input))!=originalSchema)throw new Exception("Repair used a different schema");
            return Task.FromResult(RejectRepair?"{\"ratings\":[]}":Good);
        }
    }
}
