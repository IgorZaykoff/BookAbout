// Контрольные квитанции различают вход, кэшированный вход и выход. Отдельные запуски одной книги
// должны давать правильные суммы при известной и неизвестной цене.

using BookForm;
static class AccountingChecks {
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        await test("accounting_rates_cached_input_and_unknown_models",()=>{
            assert(RetellingAccounting.Price("gpt-6-luna",1000000,0,0,"default",out _,out _,out _)==null,"Unverified long-context pricing used");
            assert(RetellingAccounting.Price("gpt-6-luna",100000,20000,10000,"default",out _,out _,out _)==.0132m,"Cached tokens counted twice");
            assert(RetellingAccounting.Price("unknown",100,0,10,"default",out _,out _,out _)==null,"Unknown price became zero");return Task.CompletedTask;
        });
        await test("luna_book_cost_separates_runs_and_preserves_unknown_usage", async () =>
        {
            string book = Path.Combine(root, "luna-spend-book");
            var readings = new List<BookLunaSpend>();
            var progress = new NonfictionWork.Progress<BookLunaSpend>(readings.Add);
            using (new BookLunaAccounting(book, progress, true))
            {
                assert(BookLunaAccounting.Start(StageModels.Terra) == null, "Terra counted as Luna");
                await Task.Run(() =>
                {
                    using var charge = BookLunaAccounting.Start(StageModels.Luna)!;
                    charge.Retry();
                    charge.Complete(100000, 20000, 10000, "default");
                });
                using var rejected = BookLunaAccounting.Start(StageModels.Luna)!;
                rejected.Reject();
                assert(readings.Any(value => value.Run.Pending == 1) && readings.Last().Run == new LunaSpend(.0132m, 1, 0),
                    "Live charges or the unconfirmed retry were not reported correctly");
            }
            using (new BookLunaAccounting(book, progress, true))
            {
                assert(readings.Last() == new BookLunaSpend(LunaSpend.Empty, new(.0132m, 1, 0)), "Restart reset the book total");
                using var charge = BookLunaAccounting.Start(StageModels.Luna)!;
                charge.Complete(100000, 20000, 10000, "default");
                assert(readings.Last() == new BookLunaSpend(new(.0132m, 0, 0), new(.0264m, 1, 0)), "Run and book totals were not separated");
            }
            assert(BookLunaAccounting.RestoreBook(book) == new LunaSpend(.0264m, 1, 0) &&
                BookLunaAccounting.RestoreBook(Path.Combine(root, "different-book")) == null,
                "Ledger did not persist or attributed spend to another book");
        });
        await test("fiction_cost_tracks_model_rates_and_survives_resume", () =>
        {
            string book = Path.Combine(root, "fiction-meter");
            var readings = new List<BookLunaSpend>();
            var progress = new NonfictionWork.Progress<BookLunaSpend>(readings.Add);
            using (new BookLunaAccounting(book, progress, true, fiction: true))
            {
                using var luna = BookLunaAccounting.StartFiction(StageModels.Luna)!;
                using var terra = BookLunaAccounting.StartFiction(StageModels.Terra)!;
                assert(readings.Last().Run.Pending == 2, "Parallel fiction requests were lost");
                luna.Complete(100000, 20000, 10000, "default");
                terra.Complete(100000, 20000, 10000, "default");
                assert(readings.Last().Run == new LunaSpend(.1442m, 0, 0), "Wrong mixed-model cost");
            }
            using (new BookLunaAccounting(book, progress, true, fiction: true))
                assert(readings.Last() == new BookLunaSpend(LunaSpend.Empty, new(.1442m, 0, 0)), "Incorrect resumed cost");
            assert(BookLunaAccounting.RestoreBook(book) == null, "Fiction ledger leaked into Luna history");
            return Task.CompletedTask;
        });
        await test("library_cost_survives_index_rebuild_and_history",()=>{
            string data=Path.Combine(root,"cost-library");
            var structure=BookStructure.FromText("Анна вернулась домой.");
            var book=new BookDocument(Path.Combine(root,"missing-original.fb2"),"Стоимость","Автор","Анна вернулась домой.","",structure.Paragraphs,structure.Boundaries);
            string bookFolder=ResultStore.SaveBook(data,book),chunk=Path.Combine(bookFolder,"chunks","fixture");
            ResultStore.Write(Path.Combine(chunk,"manifest.json"),new ChunkManifest(ResultStore.BookId(book),new(),"embedding",Chunking.Version));
            string run=Path.Combine(chunk,"retelling-significance","fixture"),mode=Path.Combine(run,"about"),path=Path.Combine(mode,"result.json");
            LibraryStage[] stages=[new("writing","Написание","GPT API","gpt-6-luna")];
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{Version=LiteraryAbout.Version,BookId=ResultStore.BookId(book),Fingerprint="fixture",provider="GPT API",model="gpt-6-luna",Stages=stages});
            var result=new RetellingResult(LiteraryAbout.Version,ResultStore.BookId(book),"fixture","about",book.Text.Length,5500,1,1,true,
                [new("p","",5500,[new("Возвращение домой.",[]){IntegrityChecked=true}],[],true){IntegrityVerified=true}],[],[],[])
                {Integrity=new(true,true,1,1,[],[],[]),IntegrityPolicy=LiteraryAbout.IntegrityPolicy};
            using(RetellingAccounting.Begin(mode)){
                var charge=RetellingAccounting.StartCharge("gpt-6-luna");RetellingAccounting.CompleteCharge(charge,100000,20000,10000,"default");
                ResultStore.Write(path,result);
            }
            var first=LibraryCatalog.LoadIndex(data).Variants.Single(v=>v.Mode=="about");
            assert(first.Cost is {KnownUsd:.0132m,Complete:true},"Published cost absent from library");
            var rebuilt=LibraryCatalog.Scan(data).Variants.Single(v=>v.Id==first.Id);
            assert(rebuilt.Cost==first.Cost,"Rebuild lost frozen price");
            ResultStore.Write(path,result with{Parts=[new("p","",5500,[new("Другая редакция.",[]){IntegrityChecked=true}],[],true){IntegrityVerified=true}]});
            var old=LibraryCatalog.LoadIndex(data).Variants.Single(v=>v.Id==first.Id);
            assert(old.Cost==first.Cost,"Historical result cost changed");
            ResultStore.Write(Path.Combine(mode,"history","old.json"),result);
            File.Delete(Path.Combine(data,"library","variants",first.Id+".json"));
            assert(LibraryCatalog.Scan(data).Variants.Single(v=>v.Id==first.Id).Cost==first.Cost,"Recreated history lost cost snapshot");
            return Task.CompletedTask;
        });
        await test("accounting_survives_resume_and_freezes_ready_cost",async()=>{
            string folder=Path.Combine(root,"accounting-fixture","about");
            var result=new RetellingResult(LiteraryAbout.Version,"fixture","fixture","about",100,5500,1,1,true,
                [new("p","",5500,[new("Готовый текст.",["source"]){IntegrityChecked=true}],[],true){IntegrityVerified=true}],[],[],[])
                {Integrity=new(true,true,1,1,[],[],[]),IntegrityPolicy=LiteraryAbout.IntegrityPolicy};
            string path=Path.Combine(folder,"result.json");
            assert(RetellingAccounting.ForResult(path,result,false)==null,"Legacy price fabricated");
            using(RetellingAccounting.Begin(folder)){
                using var route=RetellingAccounting.Route("writing","write","GPT API/gpt-6-luna","fixture");
                await Task.Run(()=>{
                    using var span=RetellingAccounting.Span("generation");
                    string? charge=RetellingAccounting.StartCharge("gpt-6-luna");
                    RetellingAccounting.CompleteCharge(charge,100000,20000,10000,"default");span.Success=true;
                });
            }
            using(RetellingAccounting.Begin(folder)){
                var frozen=RetellingAccounting.ForResult(path,result,true)!;
                assert(frozen.Complete&&frozen.PaidResponses==1&&frozen.KnownUsd==.0132m,"Resume lost charge or async attribution");
                string? extra=RetellingAccounting.StartCharge("unknown");
                assert(RetellingAccounting.ForResult(path,result,true)==frozen,"Frozen cost changed");
                var revised=result with{Parts=[new("p","",5500,[new("Новая редакция.",["source"]){IntegrityChecked=true}],[],true){IntegrityVerified=true}]};
                assert(RetellingAccounting.ForResult(path,revised,true) is {Complete:false,UnknownResponses:1},"Unknown cost hidden");
            }
            assert(RetellingAccounting.ForResult(path,result,false) is {KnownUsd:.0132m},"Restart lost snapshot");
            string legacy=Path.Combine(root,"legacy-accounting","about");
            ResultStore.Write(Path.Combine(legacy,"checkpoint.json"),new{Saved=true});
            using(RetellingAccounting.Begin(legacy))
                assert(RetellingAccounting.ForResult(Path.Combine(legacy,"result.json"),result,true) is {Complete:false,UnknownResponses:1},"Previously untracked work called free");
        });
    }
}
