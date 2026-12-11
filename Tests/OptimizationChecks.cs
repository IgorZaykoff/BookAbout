// Сопоставляет оптимизированные операции с эталонным полным обходом. Примеры с общими узлами, пустыми
// диапазонами и циклами проверяют сохранение семантики.

using BookForm;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

static class OptimizationChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("optimized_links_match_full_scan_for_partial_and_empty_ranges",()=>{
            string text=string.Join('\n',Enumerable.Range(0,200).Select(i=>$"Абзац {i}. Продолжение!"));
            var s=BookStructure.FromText(text);var book=new BookDocument("fixture.txt","Test","",s.Text,"",s.Paragraphs,s.Boundaries);
            var index=TextIndex.For(book);var random=new Random(42);
            for(int i=0;i<300;i++){
                int start=random.Next(book.Text.Length+1),end=random.Next(start,book.Text.Length+1);
                var link=TextIndex.Link(index,new(1,start,end,end,"",null,"",[]));
                assert(link.ParagraphNumbers.SequenceEqual(index.Paragraphs.Where(p=>p.Start>=start&&p.End<=end).Select(p=>p.Number)),"Paragraph bounds changed");
                assert(link.SentenceNumbers.SequenceEqual(index.Sentences.Where(p=>p.Start>=start&&p.End<=end).Select(p=>p.Number)),"Sentence bounds changed");
            }return Task.CompletedTask;
        });
        await test("optimized_selection_matches_original_with_cycles_and_shared_blocks",()=>{
            var random=new Random(73);
            for(int sample=0;sample<60;sample++){
                const int n=24;
                var objects=Enumerable.Range(0,n).Select(i=>new SignificanceObject("o"+i,"event","Fixture",[],Enumerable.Range(0,random.Next(3)).Select(_=>"o"+random.Next(n)).Distinct().ToArray())).ToArray();
                var units=objects.Select((o,i)=>new SelectionUnit("u"+i,i*100,(i+1)*100,i/4,new[]{o.Id,"o"+random.Next(n)}.Distinct().ToArray())).ToArray();
                var ratings=objects.Select(o=>new SignificanceRating(o.Id,random.Next(1,11),"Fixture",random.Next(12)==0,[])).ToArray();
                foreach(string mode in new[]{"25","50","75"}){
                    var expected=SelectionBaseline.Select(mode,2400,objects,units,ratings);
                    var actual=SignificancePlanning.Select(mode,2400,objects,units,ratings);
                    assert(JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(expected),"Selection/order changed at "+sample+" / "+mode);
                }
            }
            using var stop=new CancellationTokenSource();stop.Cancel();
            try{SignificancePlanning.Select("25",100,[new("a","event","",[],["a"])],[new("u",0,100,0,["a"])],[new("a",1,"",false,[])],token:stop.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
            return Task.CompletedTask;
        });
        await test("incremental_json_repetition_handles_nested_records_escapes_and_unicode",()=>{
            string record="{\"text\":\"Русский 😀 \\\" текст\",\"nested\":{\"x\":[1,2]}}";
            string[] inputs=["{\"items\":["+string.Join(',',Enumerable.Repeat(record,4))+"]}","{\"items\":["+string.Join(',',Enumerable.Range(0,100).Select(i=>"{\"id\":"+i+",\"value\":"+record+"}"))+"]}","{\"items\":[{}, {}, {}],\"more\":[{}]}"];
            foreach(string input in inputs)foreach(int size in new[]{1,2,7,31,1000}){
                var detector=new KinshipModel.RepeatedRecordDetector();bool repeated=false;
                foreach(var part in input.Chunk(size))repeated|=detector.Append(new string(part));
                assert(repeated==KinshipModel.HasRepeatedRecords(input),"Incremental detector differs at packet size "+size);
            }return Task.CompletedTask;
        });
        foreach(string reason in new[]{"idle","total","cancel","disconnect","success"})await test("local_stream_"+reason+"_preserves_partial_and_reason",async()=>{
            string trace=Path.Combine(root,"stream-"+reason,"trace");Directory.CreateDirectory(Path.GetDirectoryName(trace)!);
            string packet="data: {\"choices\":[{\"delta\":{\"content\":\"{}\"}}]}\n\n";
            if(reason=="success")packet+="data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            using var http=new HttpClient();using var model=new KinshipModel(http,"LM Studio","fixture",""){
                StreamIdleTimeout=reason=="idle"?TimeSpan.FromMilliseconds(150):TimeSpan.FromSeconds(5),
                StreamTimeout=reason=="total"?TimeSpan.FromMilliseconds(150):TimeSpan.FromSeconds(5)};
            using var stop=new CancellationTokenSource();if(reason=="cancel")stop.CancelAfter(150);
            using var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new PausingStream(Encoding.UTF8.GetBytes(packet),reason is "idle" or "total" or "cancel"))};
            try{var text=await model.ReadLocalStream(response,trace,stop.Token).WaitAsync(TimeSpan.FromSeconds(8));assert(reason=="success"&&text=="{}","Unexpected stream success");}
            catch(GenerationInterruptedException ex){assert(ex.Reason==(reason=="disconnect"?"connection_closed":"timeout")&&reason!="cancel","Wrong interruption reason");}
            catch(OperationCanceledException){assert(reason=="cancel","Timeout disguised as cancellation");}
            assert(File.ReadAllText(trace+".content.txt")=="{}","Partial response lost");
            using var completion=JsonDocument.Parse(File.ReadAllText(trace+".completion.json"));
            string expected=reason switch{"success"=>"stop","cancel"=>"cancelled","disconnect"=>"connection_closed",_=>"timeout"};
            assert(completion.RootElement.GetProperty("FinishReason").GetString()==expected,"Completion status wrong");
        });
        await test("atomic_stream_serialization_keeps_previous_file_on_failure",()=>{
            string path=Path.Combine(root,"atomic.json");ResultStore.Text(path,"previous");
            try{ResultStore.Write(path,new Broken());throw new Exception("Serialization should fail");}catch(InvalidOperationException){}
            assert(File.ReadAllText(path)=="previous"&&!Directory.GetFiles(root,"atomic.json.*.tmp").Any(),"Old file damaged or temporary leaked");
            var value=new {Text="Русский 😀",Numbers=Enumerable.Range(0,2000).ToArray()};ResultStore.Write(path,value);
            assert(File.ReadAllText(path)==JsonSerializer.Serialize(value,ResultStore.Json),"Serialization format changed");return Task.CompletedTask;
        });
        await test("ui_snapshot_publications_coalesce_but_chunk_updates_are_lossless",()=>{
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{try{
                using var form=new BookSettingsForm(false);var type=typeof(BookSettingsForm);
                using var context=new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(context);
                type.GetMethod("StartProcessingStatus",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,["Fixture",WorkflowPhase.Preparation]);
                var received=new List<int>();var method=type.GetMethod("PublishOnUi",BindingFlags.Instance|BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
                var latest=(Action<int>)method.Invoke(form,[(Action<int>)received.Add,true])!;
                for(int i=0;i<100;i++)latest(i);Application.DoEvents();assert(received.SequenceEqual(new[]{99}),"Snapshot backlog not coalesced");received.Clear();
                SynchronizationContext.SetSynchronizationContext(context);
                var every=(Action<int>)method.Invoke(form,[(Action<int>)received.Add,false])!;
                for(int i=0;i<100;i++)every(i);Application.DoEvents();assert(received.SequenceEqual(Enumerable.Range(0,100)),"Chunk publication lost");
                received.Clear();latest(999);type.GetMethod("StartProcessingStatus",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,["Next",WorkflowPhase.Preparation]);Application.DoEvents();assert(received.Count==0,"Stale snapshot applied");done.SetResult();
            }catch(Exception ex){done.SetException(ex);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
        });
        await test("chunk_cancellation_rebuilds_derived_links_and_resume_is_exact",async()=>{
            string text=string.Join('\n',Enumerable.Range(0,300).Select(i=>$"Абзац {i}. Продолжение истории."));var structure=BookStructure.FromText(text);
            var book=new BookDocument("fixture.txt","Fixture","",structure.Text,"",structure.Paragraphs,structure.Boundaries);
            var settings=new ChunkSettings(400,60,60);string folder=Path.Combine(root,"cancel-chunks");using var stop=new CancellationTokenSource();
            try{await Chunking.Run(book,settings,"fixture",folder,new Embeddings(),null,c=>{if(c.Number==3)stop.Cancel();},stop.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
            string run=Chunking.Folder(folder,book,settings,"fixture");var links=ResultStore.Read<ChunkTextIndex>(Path.Combine(run,$"text-links-{TextIndex.Version}.json"));assert(links.Chunks.Length==3,"Stopped links incomplete");
            var saved=Directory.GetFiles(run,"chunk-*.json").ToDictionary(p=>p,File.ReadAllText);
            var resumed=await Chunking.Run(book,settings,"fixture",folder,new Embeddings(),null,null,default);
            var fresh=await Chunking.Run(book,settings,"fixture",Path.Combine(root,"fresh-chunks"),new Embeddings(),null,null,default);
            assert(JsonSerializer.Serialize(resumed.Chunks)==JsonSerializer.Serialize(fresh.Chunks)&&saved.All(p=>File.ReadAllText(p.Key)==p.Value),"Resume changed chunks");
        });
        await test("cached_outline_needs_no_model_preparation_or_generation",async()=>{
            var model=new OutlineModel();var cards=Enumerable.Range(0,3).Select(i=>new RetellingCard("c"+i,new("c"+i,1,[],[]),"Title",new string('x',4000),[],[])).ToArray();
            var session=new SignificanceSession(Path.Combine(root,"cached-outline"),model,default);
            var first=await SignificancePreparation.Outline(cards,session,default);int calls=model.Calls;model.Offline=true;
            var second=await SignificancePreparation.Outline(cards,session,default);
            assert(calls>0&&model.Calls==calls&&JsonSerializer.Serialize(first)==JsonSerializer.Serialize(second),"Cached outline called model or changed");
        });
        await test("book_open_restores_chunks_in_background_with_busy_controls",async()=>{
            string data=Path.Combine(root,"open-book");var s=BookStructure.FromText(string.Join('\n',Enumerable.Range(0,120).Select(i=>$"Абзац {i}. Рассказ продолжается.")));
            var book=new BookDocument("fixture.txt","Fixture","",s.Text,"",s.Paragraphs,s.Boundaries);
            var result=await Chunking.Run(book,new(400,60,60),"fixture",data,new Embeddings(),null,null,default);
            string path=Path.Combine(data,"books",ResultStore.BookId(book),"book.json");
            string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{try{
                using var form=new BookSettingsForm(false);using var context=new WindowsFormsSynchronizationContext();SynchronizationContext.SetSynchronizationContext(context);
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                var opening=form.LoadBookAsync(path,true);
                assert(!Field<Button>("browse").Enabled&&!Field<Button>("createRetelling").Enabled,"Actions enabled while loading");
                var timer=System.Diagnostics.Stopwatch.StartNew();while(!opening.IsCompleted&&timer.Elapsed<TimeSpan.FromSeconds(10)){Application.DoEvents();Thread.Sleep(1);}
                assert(opening.IsCompleted,"Book open did not finish");opening.GetAwaiter().GetResult();
                assert(form.LoadedBook?.Text==book.Text&&Field<DataGridView>("chunkGrid").Rows.Count==result.Chunks.Length,"Saved book/chunks not restored");
                assert(Field<Button>("browse").Enabled&&Field<Button>("createRetelling").Enabled,"Controls remained busy");done.SetResult();
            }catch(Exception ex){done.SetException(ex);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();
            try{await done.Task;}finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}
        });
    }
    sealed class Broken {public int Value=>throw new InvalidOperationException("Fixture");}
    sealed class OutlineModel:IKinshipModel
    {
        public bool Offline;public int Calls;
        public Task<ContextBudget> GetBudgetAsync(CancellationToken token){if(Offline)throw new Exception("Model preparation while offline");return Task.FromResult(new ContextBudget(32768,8192,1024,false));}
        public Task<int> CountAsync(string system,string input,CancellationToken token){if(Offline)throw new Exception("Count while offline");return Task.FromResult(100);}
        public Task<string> ExtractAsync(string system,string input,CancellationToken token){if(Offline)throw new Exception("Generation while offline");Calls++;using var doc=JsonDocument.Parse(input);return Task.FromResult(JsonSerializer.Serialize(new {notes=new[]{new {id="summary",text="Summary",sources=doc.RootElement.GetProperty("notes").EnumerateArray().Select(n=>n.GetProperty("Id").GetString()).ToArray()}}}));}
    }
    sealed class Embeddings:IWindowEmbeddings {public Task<float[][]> GetAsync(string[] texts,CancellationToken token)=>Task.FromResult(texts.Select(_=>new float[]{1,0}).ToArray());}
    sealed class PausingStream(byte[] bytes,bool pause):MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){if(Position==Length&&pause)await Task.Delay(Timeout.Infinite,token);return await base.ReadAsync(buffer,token);}
    }
}

