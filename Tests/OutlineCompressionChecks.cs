// Проверяет сжатие уровня контура при коротком хвосте и отсутствии прогресса. Повторный запуск должен
// использовать кэш предыдущих ответов.

using BookForm;
using System.Text.Json;

static class OutlineCompressionChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        RetellingCard Card(string key,int characters)=>new(key,new(key,1,[],[]),"",new string('а',characters-2),[new("f:"+key,"Факт",25,"plot",[],[])],[]);
        RetellingCard[] cards=[Card("long",6460),Card("tail1",172),Card("tail2",173)];
        await test("outline_short_tail_does_not_block_whole_level_compression",async()=>{
            string folder=Path.Combine(root,"outline-short-tail");var model=new Model(false);
            var result=await SignificancePreparation.Outline(cards,new(folder,model,default),default);
            assert(model.Calls==2&&result.Sum(n=>n.Text.Length)==2313,"Unexpected compression/retry count");
            assert(result.SelectMany(n=>n.Sources).ToHashSet().SetEquals(cards.Select(c=>c.Key)),"Tail source chain was lost");
            assert(model.TailInput==345&&model.TailOutput==313,"Fixture did not exercise rejected small remainder");
            model.Reject=true;
            var replay=await SignificancePreparation.Outline(cards,new(folder,model,default),default);
            assert(JsonSerializer.Serialize(replay)==JsonSerializer.Serialize(result)&&model.Calls==2,"Cached summaries regenerated or altered");
        });
        await test("outline_nonconvergent_whole_level_stops_and_reuses_cache",async()=>{
            string folder=Path.Combine(root,"outline-no-convergence");var model=new Model(true);
            async Task Reject(){
                try{await SignificancePreparation.Outline(cards,new(folder,model,default),default);throw new Exception("Nonconvergent outline was accepted");}
                catch(InvalidDataException ex){assert(ex.Message.Contains("не сократился"),"Unrelated error hid convergence guard");}
            }
            await Reject();int calls=model.Calls;model.Reject=true;await Reject();
            assert(calls==2&&model.Calls==calls,"Failed outline started another level or repeated paid requests");
            assert(!File.Exists(Path.Combine(folder,"outline","final.json")),"Failed outline published as ready");
        });
    }

    sealed class Model(bool noCompression):IKinshipModel
    {
        public int Calls,TailInput,TailOutput;
        public bool Reject;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(1000);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token)
        {
            if(Reject)throw new Exception("Unexpected generation during cache replay");
            if(system!=RetellingProtocol.Digest)throw new Exception("Unexpected model stage");
            Calls++;using var doc=JsonDocument.Parse(input);var source=doc.RootElement.GetProperty("notes").EnumerateArray().ToArray();
            bool tail=source.Length==2;
            var notes=source.Select((n,i)=>new{
                id="s"+(i+1),text=noCompression?n.GetProperty("Text").GetString()!:new string('б',tail?156+i:2000),sources=new[]{n.GetProperty("Id").GetString()!}
            }).ToArray();
            if(tail){TailInput=source.Sum(n=>n.GetProperty("Text").GetString()!.Length);TailOutput=notes.Sum(n=>n.text.Length);}
            return Task.FromResult(JsonSerializer.Serialize(new{notes}));
        }
    }
}
