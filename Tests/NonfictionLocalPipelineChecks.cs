// Проверяет совместную работу стадий локального научпопа. При возобновлении готовые материалы должны
// снова войти в тот же результат.

using BookForm;

static class NonfictionLocalPipelineChecks
{
    sealed class Forbidden : IKinshipModel
    {
        public Task<string> ExtractAsync(string s,string i,CancellationToken t)=>throw new Exception("Provider was reached");
    }

    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        var book=new BookDocument("fixture.txt","Газ","","Объём увеличился только при нагревании. Например, газ в колбе расширился на 2 процента.\nОхлаждение вызывает обратный эффект.","");
        await test("nonfiction_local_refuses_all_other_routes_before_request",async()=>{
            try { await NonfictionPipeline.Run(root,book,new Forbidden(),"GPT API",default); throw new Exception("Accepted nonlocal provider"); }
            catch(InvalidOperationException e) when(e.Message.Contains("локальный редактор")) {}
            using var cts=new CancellationTokenSource();cts.Cancel();
            try{await NonfictionPipeline.RunLocal(root,book,null,NonfictionLocalModel.SourceIdentity,cts.Token);throw new Exception("Cancellation ignored");}
            catch(OperationCanceledException){}
        });
        await test("nonfiction_local_reuses_only_audited_original_leaves",async()=>{
            string data=Path.Combine(root,"migration");
            string bookFolder=ResultStore.SaveBook(data,book);
            var (source,_)=NonfictionSourceIndex.Build(book);
            string legacy=Path.Combine(bookFolder,"chunks",ResultStore.Hash(Nonfiction.LegacyVersion+NonfictionSourceIndex.Fingerprint(book)),
                "retelling-nonfiction","saved","nonfiction");
            ResultStore.Write(Path.Combine(legacy,"source-index.json"),source);
            var (x,a)=NonfictionLocalExtraction.Build(source[..1],default);
            ResultStore.Write(Path.Combine(legacy,"extraction","w00000.json"),new NonfictionCheckpointImport.Leaf(x,a));
            ResultStore.Write(Path.Combine(legacy,"extraction","w00001.json"),new NonfictionCheckpointImport.Leaf(x,a with {Issues=["не проверено"]}));
            var r=await NonfictionPipeline.RunLocal(data,book,null,NonfictionLocalModel.SourceIdentity,default);
            var d=r.Nonfiction!;
            assert(Nonfiction.Ready(r)&&d.Claims.Count(c=>c.Id.StartsWith("w00000:"))==1&&d.Coverage.Length==source.Length,"Migration lost coverage or accepted an unaudited leaf.");
            var v=LibraryCatalog.LoadIndex(data).Variants.Single(v=>v.Mode==Nonfiction.Mode);
            assert(v.Cost is {KnownUsd:0,UnknownResponses:0,PaidResponses:0,Complete:true},"Zero API ledger missing.");
            var swapped=source.Select((s,i)=>i==0?s with{Chapter="Другая редакция"}:s).ToArray();
            assert(NonfictionCheckpointImport.Read(bookFolder,NonfictionSourceIndex.Fingerprint(book),swapped,default).Count==0,"Imported index for a different source.");
        });
        await test("nonfiction_editor_rejects_changed_measurement_and_direction",()=>{
            var s=NonfictionSourceIndex.Build(book).Sources[0];
            var c=new NonfictionClaim("c","В основной выборке масса увеличилась на 4 кг за день.","observation","author","",[],[s.Id]);
            var p=new NonfictionEdition.Packet("p","",[c]);var input=NonfictionEditor.Request(p,new(){[s.Id]=s});
            foreach(string changed in new[]{c.Text.Replace("кг","мг"),c.Text.Replace("увеличилась","снизилась")})
                assert(NonfictionEditor.Review(p,input,new([new(1,changed)],[],[])).Edits.Length==0,"Changed unit or direction accepted.");
            return Task.CompletedTask;
        });
        await test("nonfiction_editor_schema_bounds_local_and_related_roles",()=>{
            var src=NonfictionSourceIndex.Build(book).Sources;
            var a=new NonfictionClaim("a","Измерения показали рост.","observation","author","",[],[src[0].Id]);
            var b=new NonfictionClaim("b","Измерения продолжались.","observation","author","",[],[src[1].Id]);
            var packet=new NonfictionEdition.Packet("p","Раздел",[a]);
            var input=NonfictionEditor.Request(packet,src.ToDictionary(s=>s.Id),[b]);
            var schema=System.Text.Json.JsonSerializer.SerializeToElement(NonfictionEditor.Schema(SignificanceSession.Serialize(input))).GetProperty("properties");
            assert(schema.GetProperty("edits").GetProperty("maxItems").GetInt32()==1 &&
                schema.GetProperty("relations").GetProperty("items").GetProperty("properties").GetProperty("to").GetProperty("maximum").GetInt32()==2,
                "Readonly retrieval or per-packet editorial budget is not enforced by the generation schema.");
            return Task.CompletedTask;
        });
        await test("nonfiction_editor_keeps_numbers_scope_and_marks_interpretation",()=>{
            var src=NonfictionSourceIndex.Build(book).Sources;
            var first=new NonfictionClaim("a","Объём увеличился только при нагревании.","observation","author","",[],[src[0].Id]);
            var second=new NonfictionClaim("b","Например, газ в колбе расширился на 2 процента.","observation","author","",[],[src[1].Id]);
            var packet=new NonfictionEdition.Packet("p0","Глава",[first,second]);
            var input=NonfictionEditor.Request(packet,src.ToDictionary(s=>s.Id));
            var res=NonfictionEditor.Review(packet,input,new([new(1,"Объём увеличился при нагревании."),new(2,"Газ в колбе расширился на 20 процентов.")],
                [new(1,"Что происходит при нагревании?")],[new(2,1,"illustrates",2,src[1].Text.Trim()),new(1,2,"causes",1,"нет такой цитаты")],[2,99]));
            assert(res.Edits.Length==0&&res.Discarded==3&&res.Bridges.Length==1&&res.Relations.Single().Origin=="local-editor"&&res.Leads.SequenceEqual(["b"]),"Editor changed a qualifier/number, escaped evidence, or lost provenance.");
            var d=NonfictionPipeline.Extract("book","source",src,[],[],default) with{Claims=[first,second],Arguments=res.Relations};
            var p=NonfictionEdition.Compose(packet,src.ToDictionary(s=>s.Id),res.Relations,res);
            assert(p.Blocks.Count(b=>b.Kind=="thesis")==2&&NonfictionReadingRoute.Blocks(d with{Passages=[p]}).Count(b=>b.Kind=="thesis")==1,"Short reading lost distinction from full ledger.");
            return Task.CompletedTask;
        });
    }
}
