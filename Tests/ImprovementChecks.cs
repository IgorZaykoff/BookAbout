// Проверяет готовность результатов, обновление индекса библиотеки и измерение HTTP-потока.
// Кириллический текст позволяет отличить символы от байтов.

using BookForm;
using System.Text;
using System.Text.Json;

static class ImprovementChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("readiness_and_incremental_library_policy",()=>{
            string data=Path.Combine(root,"incremental-library");string text="Анна пришла домой.\n";var st=BookStructure.FromText(text);
            var book=new BookDocument("fixture.fb2","Тест","Автор",text,"",st.Paragraphs,st.Boundaries);
            string folder=ResultStore.SaveBook(data,book),run=Path.Combine(folder,"chunks","fixture","retelling","run");
            var result=new RetellingResult(LiteraryAbout.Version,ResultStore.BookId(book),"fixture","about",text.Length,5500,1,1,true,
                [new("one","",5500,[new("Готовый рассказ.",["s1"])],[],true){IntegrityVerified=true}],[],[],[]){Integrity=new(true,true,1,1,[],[],[]),IntegrityPolicy=LiteraryAbout.IntegrityPolicy};
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{Stages=new[]{new LibraryStage("writing","Текст","Fixture","fake")}});
            string path=Path.Combine(run,"about","result.json");ResultStore.Write(path,result);
            var index=LibraryCatalog.LoadIndex(data);assert(index.Variants.Single().Status=="Готов","Ready result absent");
            // An ordinary open must not touch the full source result or its snapshot.
            File.WriteAllText(path,"damaged");var v=index.Variants.Single();File.WriteAllText(LibraryCatalog.Resolve(data,v.SnapshotFile),"damaged");
            assert(LibraryCatalog.LoadIndex(data).Variants.Single().Status=="Готов","Normal open read full results");
            File.WriteAllText(Path.Combine(data,"library","variants",v.Id+".json"),"damaged");
            assert(LibraryCatalog.LoadIndex(data).Variants.Single().Id==v.Id,"Compact entry not recovered independently");
            var stale=result with{IntegrityPolicy="old"};assert(!ResultReadiness.Ready(stale),"Old policy accepted");ResultStore.Write(path,stale);
            assert(LibraryCatalog.LoadIndex(data).Variants.Any(x=>x.Status=="Перепроверить"),"Published policy not updated");
            var a=result.Parts[0];var b=a with{Key="two",PredecessorHash=RetellingContinuity.Hash(a)};
            var pair=result with{Parts=[a,b],Total=2,Completed=2};assert(ResultReadiness.Ready(pair),"Valid seam rejected");
            assert(!ResultReadiness.Ready(pair with{Parts=[a with{Paragraphs=[new("Изменённый текст.",["s1"])]},b]}),"Stale seam marked ready");
            var draft=result with{Complete=false,Integrity=null};ResultStore.Write(path,draft);
            assert(LibraryCatalog.LoadIndex(data).Variants.Any(x=>x.Status=="Черновик"),"Draft publication missing");
            return Task.CompletedTask;
        });
        await test("http_entity_bytes_are_counted_with_streaming_unicode",async()=>{
            byte[] bytes=Encoding.UTF8.GetBytes("Тест 🌍\n");string id=Guid.NewGuid().ToString("N");
            using(var content=new MeasuredHttpContent(new ByteArrayContent(bytes),new{RequestId=id})){
                using var stream=await content.ReadAsStreamAsync();using var memory=new MemoryStream();await stream.CopyToAsync(memory);
                assert(memory.ToArray().SequenceEqual(bytes),"Response bytes changed");
            }
            var line=File.ReadLines(AppLog.FilePath).Last(x=>x.Contains(id));using var record=JsonDocument.Parse(line);
            assert(record.RootElement.GetProperty("Data").GetProperty("ResponseBytes").GetInt64()==bytes.Length,"Incorrect consumed byte count");
        });
        await test("whole_volume_compensation_and_direction",()=>{
            assert(!RetellingVolume.ShouldAdjust("50",1000,1000,200,400),"Compensated part triggers volume correction");
            assert(!RetellingVolume.ShouldAdjust("50",700,1000,600,400),"Wrong direction corrected");
            assert(RetellingVolume.ShouldAdjust("50",700,1000,200,400),"Necessary correction missed");return Task.CompletedTask;
        });
    }
}
