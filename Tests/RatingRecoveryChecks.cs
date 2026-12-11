// Воспроизводит конфликтующие и частичные оценки. Повтор должен запрашивать лишь недостающие ID и
// завершаться при невозможности дальнейшего уточнения.

using BookForm;
using System.Text.Json;

static class RatingRecoveryChecks
{
    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        foreach(bool missingField in new[]{false,true})await test("ratings_partial_conflicts_resume_only_missing_ids_"+missingField,async()=>{
            var objects=new[]{"a","b","c","d"}.Select(id=>new SignificanceObject(id,"passage",id,[],[])).ToArray();
            string folder=Path.Combine(root,"partial-ratings-"+missingField);var model=new Partial{MissingField=missingField};
            Task<SignificanceRating[]> Run()=>SignificancePreparation.Rate(objects,[],[],folder,new SignificanceSession(folder,model,default),null,default);
            try{await Run();throw new Exception("Expected interruption");}catch(OperationCanceledException){}
            assert(model.Batches.Count==2&&model.Batches[1].SequenceEqual(new[]{"b","c"}),"Accepted IDs re-requested or conflict ignored");
            var result=await Run();
            assert(result.Length==4&&result.Single(r=>r.Id=="a").Weight==4&&result.Single(r=>r.Id=="d").Weight==7,"Valid scores changed");
            assert(model.Batches.Count==3&&model.Batches[2].SequenceEqual(new[]{"b","c"}),"Resume repeated a paid parent response");
            model.Reject=true;assert((await Run()).Length==4,"Completed checkpoint replay failed");
        });
        await test("ratings_no_progress_splits_and_stops_at_singleton",async()=>{
            var objects=new[]{"a","b"}.Select(id=>new SignificanceObject(id,"passage",id,[],[])).ToArray();
            string folder=Path.Combine(root,"empty-ratings");var model=new Partial{Empty=true};
            for(int i=0;i<2;i++)try{await SignificancePreparation.Rate(objects,[],[],folder,new SignificanceSession(folder,model,default),null,default);throw new Exception("Invalid rating accepted");}catch(InvalidDataException){}
            assert(model.Batches.Count==2,"Unproductive singleton repeated or split was unbounded");
        });
    }
    sealed class Partial:IKinshipModel{
        public List<string[]> Batches=[];public bool Reject,Empty,MissingField;
        public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(100);
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){
            if(Reject||system!=SignificanceProtocol.Rate)throw new Exception("Unexpected generation or semantic JSON repair");
            using var doc=JsonDocument.Parse(input);var ids=doc.RootElement.GetProperty("objects").EnumerateArray().Select(o=>o.GetProperty("Id").GetString()!).ToArray();Batches.Add(ids);
            if(Empty)return Task.FromResult("{\"ratings\":[]}");
            if(Batches.Count==2)throw new OperationCanceledException();
            SignificanceRating[] rows=ids.Length==4?[new("a",4,"Saved",false,[]),new("b",3,"Conflict one",false,[]),new("b",8,"Conflict two",false,[]),new("d",7,"Saved",false,[])]:ids.Select(id=>new SignificanceRating(id,6,"Resolved",false,[])).ToArray();
            if(MissingField&&ids.Length==4){
                var node=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new SignificanceRatings([rows[0],rows[1],rows[3]])))!;
                node["Ratings"]![1]!.AsObject().Remove("Essential");return Task.FromResult(node.ToJsonString());
            }
            return Task.FromResult(JsonSerializer.Serialize(new SignificanceRatings(rows)));
        }
    }
}
