// Проверяет оценку остатка по этапам и очистку видимых служебных ссылок. Оценка всего этапа должна
// учитывать ещё выполняемую операцию.

using BookForm;

static class ProcessingHistoryChecks
{
    public static async Task Run(Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("whole_stage_forecast_cannot_undercut_current_step",()=>{
            var forecast=new TimeForecast(150,2,100,220);
            assert(ProcessingHistory.Remaining(forecast,145,720)==720,"History forecast undercut the live step");
            assert(ProcessingHistory.Remaining(forecast,10,20)==140,"Live step erased later stage work");
            assert(ProcessingHistory.Remaining(forecast,200,60)==60,"Overrun discarded live evidence");
            assert(ProcessingHistory.Remaining(forecast,200,null)==null,"Overrun fabricated zero remaining time");
            assert(ProcessingHistory.Remaining(null,10,60)==null,"Step estimate invented unknown whole-stage duration");
            return Task.CompletedTask;
        });
        await test("reader_prose_removes_only_declared_terminal_source_annotations",()=>{
            string[] ids=["review-source:8","review-source:3"];
            assert(SourceAnnotations.Clean("Текст. (review-source:8, review-source:3)",ids)=="Текст.","Known metadata retained");
            assert(SourceAnnotations.Clean("Текст. [review-source:8] (review-source:3)",ids)=="Текст.","Repeated metadata retained");
            foreach(string prose in new[]{"Текст (важная оговорка).","Текст. (review-source:99)","Текст. (review-source:8, пояснение)","Герой произнёс (review-source:8) вслух."})
                assert(SourceAnnotations.Clean(prose,ids)==prose,"Prose or unknown reference silently removed");
            string raw=System.Text.Json.JsonSerializer.Serialize(new{paragraphs=new[]{new{text="Суждение. (review-source:8)",sources=ids}}});
            var candidate=RetellingVariantGate.Read(raw)[0][0];
            assert(candidate.Text=="Суждение."&&candidate.Sources.SequenceEqual(ids),"Structured evidence lost while cleaning prose");
            return Task.CompletedTask;
        });
        await test("time_estimate_excludes_replays_failures_and_other_profiles",()=>{
            ProcessingTiming Row(string id,double seconds,string profile="p",bool success=true,bool resumed=false)=>new("run",id,"Book",10000,profile,"about","retelling",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,seconds,success,resumed);
            var rows=new[]{Row("a",100),Row("b",200),Row("c",1,success:false),Row("d",1,resumed:true),Row("e",9999,"other")};
            var estimate=ProcessingHistory.Estimate(rows,"p","about","retelling",10000)!;
            assert(estimate.Samples==2&&estimate.Seconds==150&&estimate.Low<150&&estimate.High>150,"Invalid training sample admitted");
            assert(ProcessingHistory.Estimate(rows,"p","25","retelling",10000)==null,"Mode costs mixed");
            assert(ProcessingHistory.Estimate([],"p","about","retelling",10000)==null,"Cold-start prediction fabricated");
            assert(ProcessingHistory.Estimate(rows,"p","about","retelling",20000)!.Seconds>150,"Book size ignored");
            var repeated=ProcessingHistory.Estimate(rows.Append(Row("a",110)),"p","about","retelling",10000)!;
            assert(repeated.Samples==2&&repeated.Seconds==155,"Repeated book biased sample count");
            return Task.CompletedTask;
        });
    }
}
