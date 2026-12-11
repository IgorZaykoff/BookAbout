// Повреждает отдельные записи каталога и проверяет восстановление оставшихся. Ошибка одной редакции не
// должна скрыть доступную часть библиотеки.

using BookForm;
using System.Text.Json;

static class StorageRecoveryChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("library_invalid_variant_records_do_not_hide_valid_entries",()=>{
            string data=Path.Combine(root,"storage-invalid-variants"),variants=Path.Combine(data,"library","variants");
            string id=ResultStore.Hash("valid variant"),bookId=ResultStore.Hash("book");
            var good=new LibraryVariant(id,bookId,"chunks","stage",[],"books/fixture/chunks/run","","","fixture",0,"Частично",DateTime.UnixEpoch);
            ResultStore.Write(Path.Combine(variants,id+".json"),good);
            string empty=Path.Combine(variants,ResultStore.Hash("empty")+".json");ResultStore.Text(empty,"{}");
            foreach(bool nullElement in new[]{false,true}){
                string invalidId=ResultStore.Hash("invalid stages "+nullElement);
                var invalid=good with{Id=invalidId,Stages=nullElement?[null!]:null!};
                ResultStore.Write(Path.Combine(variants,invalidId+".json"),invalid);
            }
            var index=LibraryCatalog.Scan(data);
            assert(index.Variants.Length==1&&JsonSerializer.Serialize(index.Variants[0])==JsonSerializer.Serialize(good),"Corrupt metadata hid or changed a valid variant");
            assert(index.Warnings.Length==3&&ResultStore.ReadText(empty)=="{}","Corrupt records were silently accepted or overwritten");
            return Task.CompletedTask;
        });
        await test("library_book_summary_recovers_from_syntax_and_shape_damage",()=>{
            string data=Path.Combine(root,"storage-summary"),folder=ResultStore.SaveBook(data,Book());
            string original=ResultStore.ReadText(Path.Combine(folder,"book.json"));
            var expected=LibraryCatalog.Scan(data).Books.Single();
            foreach(string damaged in new[]{"{","{}"}){
                ResultStore.Text(Path.Combine(folder,"library-book.json"),damaged);
                var index=LibraryCatalog.Scan(data);
                assert(index.Books.Single()==expected&&index.Warnings.Length>0,"Damaged summary hid a recoverable book");
                assert(ResultStore.Read<LibraryBook>(Path.Combine(folder,"library-book.json"))==expected,"Derived summary was not restored");
                assert(ResultStore.ReadText(Path.Combine(folder,"book.json"))==original,"Recovery changed the source book");
            }
            return Task.CompletedTask;
        });
        await test("library_damaged_stage_runs_do_not_hide_healthy_siblings",()=>{
            string data=Path.Combine(root,"storage-stages");var book=Book();string folder=ResultStore.SaveBook(data,book);
            string chunks=Path.Combine(folder,"chunks","fixture"),bookId=ResultStore.BookId(book);
            ResultStore.Write(Path.Combine(chunks,"manifest.json"),new ChunkManifest(bookId,new(),"fixture",Chunking.Version));
            ResultStore.Write(Path.Combine(chunks,"chunk-000001.json"),new TextChunk(1,0,book.Text.Length,book.Text.Length,"fixture",null,book.Text,[]));
            var people=new KinshipGraph(KinshipAnalysis.Version,bookId,"dictionary","Fixture","people","chunks",1,1,true,[],[],[]){ImportanceFinal=true};
            var events=new EventGraph(EventProtocol.Version,bookId,EventAnalysis.Fingerprint(people),people.ChunkHash,1,1,true,[],[],[],[],[],[],[],[]);
            string badPeople=Path.Combine(chunks,"kinship","000-bad"),goodPeople=Path.Combine(chunks,"kinship","100-good");
            ResultStore.Text(Path.Combine(badPeople,"relations.json"),"{");
            ResultStore.Write(Path.Combine(goodPeople,"relations.json"),people);
            string badEvents=Path.Combine(chunks,"events","000-bad"),goodEvents=Path.Combine(chunks,"events","100-good");
            foreach(string run in new[]{badEvents,goodEvents}){
                ResultStore.Write(Path.Combine(run,"characters.json"),people);
                ResultStore.Write(Path.Combine(run,"run-info.json"),new{provider="Fixture",model="events"});
            }
            ResultStore.Text(Path.Combine(badEvents,"events.json"),"{}");
            ResultStore.Write(Path.Combine(goodEvents,"events.json"),events);
            var index=LibraryCatalog.Scan(data);
            assert(index.Variants.Any(v=>v.Method=="characters"&&v.RunFolder==Path.GetRelativePath(data,goodPeople)&&v.Status=="Этап завершён"),"Healthy character run disappeared");
            assert(index.Variants.Any(v=>v.Method=="events"&&v.RunFolder==Path.GetRelativePath(data,goodEvents)&&v.Status=="Этап завершён"),"Healthy event run disappeared");
            assert(index.Variants.Count(v=>v.Method=="characters"||v.Method=="events")==2&&index.Warnings.Length==2,"Damaged stages were accepted or not reported");
            return Task.CompletedTask;
        });
        await test("library_incomplete_result_does_not_hide_history_or_other_runs",()=>{
            string data=Path.Combine(root,"storage-results");var book=Book();string folder=ResultStore.SaveBook(data,book);
            string chunks=Path.Combine(folder,"chunks","fixture"),badRun=Path.Combine(chunks,"retelling","000-bad"),goodRun=Path.Combine(chunks,"retelling","100-good");
            LibraryStage[] stages=[new("writing","Написание","Fixture","writer")];
            foreach(string run in new[]{badRun,goodRun})ResultStore.Write(Path.Combine(run,"run-info.json"),new{Stages=stages});
            string broken=Path.Combine(badRun,"about","result.json");
            string damaged=JsonSerializer.Serialize(new{Version=LiteraryAbout.Version,BookId=ResultStore.BookId(book),Fingerprint="fixture",Mode="about",Parts=new object?[]{null},References=Array.Empty<object>(),Citations=Array.Empty<object>(),Warnings=Array.Empty<string>()});
            ResultStore.Text(broken,damaged);
            // Write raw fixtures so discovery, including history recovery, is exercised by Scan.
            ResultStore.Text(Path.Combine(badRun,"about","history","saved.json"),JsonSerializer.Serialize(Result(book,"Сохранённая редакция."),ResultStore.Json));
            ResultStore.Text(Path.Combine(goodRun,"about","result.json"),JsonSerializer.Serialize(Result(book,"Другой исправный результат."),ResultStore.Json));
            var index=LibraryCatalog.Scan(data);
            var variants=index.Variants.Where(v=>v.Mode=="about").ToArray();
            assert(variants.Length==2&&variants.All(v=>v.Status=="Готов"),"A damaged result hid history or changed readiness");
            assert(variants.Select(v=>LibraryCatalog.OpenResult(data,v).Text).Order().SequenceEqual(new[]{"Сохранённая редакция.","Другой исправный результат."}.Order()),"Recovered texts or revisions changed");
            assert(index.Warnings.Length>0&&ResultStore.ReadText(broken)==damaged,"Damaged source result was silently rewritten");
            try{LibraryCatalog.OpenResult(data,variants[0] with{SnapshotFile="",ResultFile=Path.GetRelativePath(data,broken)});throw new Exception("Incomplete result opened");}catch(InvalidDataException){}
            return Task.CompletedTask;
        });
        await test("library_history_rebuilds_damaged_variant_index_without_rewriting_sources",()=>{
            string data=Path.Combine(root,"storage-history-index");var book=Book();string folder=ResultStore.SaveBook(data,book);
            string run=Path.Combine(folder,"chunks","fixture","retelling","run");
            LibraryStage[] stages=[new("writing","Написание","Fixture","writer")];
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{Stages=stages});
            string current=Path.Combine(run,"about","result.json"),history=Path.Combine(run,"about","history","saved.json");
            string originalBook=ResultStore.ReadText(Path.Combine(folder,"book.json")),historical=JsonSerializer.Serialize(Result(book,"Исправная сохранённая редакция."),ResultStore.Json);
            ResultStore.Text(current,"{");ResultStore.Text(history,historical);
            var expected=LibraryCatalog.Scan(data).Variants.Single(v=>v.Mode=="about");
            string entry=Path.Combine(data,"library","variants",expected.Id+".json");ResultStore.Text(entry,"{}");
            var recovered=LibraryCatalog.Scan(data);var actual=recovered.Variants.Single(v=>v.Mode=="about");
            assert(JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(expected),"Damaged derived index hid or changed the saved historical verdict");
            assert(JsonSerializer.Serialize(ResultStore.Read<LibraryVariant>(entry))==JsonSerializer.Serialize(expected),"Recovered variant was not persisted");
            assert(recovered.Warnings.Any(w=>w.Contains(expected.Id+".json",StringComparison.Ordinal)),"Recovery hid the damaged-index warning");
            assert(LibraryCatalog.OpenResult(data,actual).Text=="Исправная сохранённая редакция.","History text did not reopen");
            assert(ResultStore.ReadText(history)==historical&&ResultStore.ReadText(current)=="{"&&ResultStore.ReadText(Path.Combine(folder,"book.json"))==originalBook,"Recovery rewrote source files");
            return Task.CompletedTask;
        });
    }

    static BookDocument Book()
    {
        const string text="Анна вернулась домой. Борис открыл дверь.\n";var structure=BookStructure.FromText(text);
        return new("fixture.txt","Книга для проверки восстановления","Fixture",text,"",structure.Paragraphs,structure.Boundaries);
    }
    static RetellingResult Result(BookDocument book,string text)=>new(LiteraryAbout.Version,ResultStore.BookId(book),"fixture","about",book.Text.Length,5500,1,1,true,
        [new("part","",5500,[new(text,["source"]){IntegrityChecked=true}],[],true){IntegrityVerified=true}],[],[],[])
        {Integrity=new(true,true,1,1,[],[],[]),IntegrityPolicy=LiteraryAbout.IntegrityPolicy};
}
