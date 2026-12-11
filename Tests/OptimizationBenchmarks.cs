// Измеряет время выполнения на подготовленных данных. Эти результаты нужны для сравнения алгоритмов и
// зависят от машины запуска.

using BookForm;
using BookForm.Providers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

// Offline, deterministic workloads. Never contacts a model or reads user books.
static class OptimizationBenchmarks
{
    public static async Task Run(string root)
    {
        var reports = new List<object>();
        string text = string.Join('\n', Enumerable.Range(0, 4000).Select(i => $"Абзац {i}: Анна открыла окно. Затем она вернулась к столу."));
        var structure = BookStructure.FromText(text);
        var book = new BookDocument("synthetic.txt", "Benchmark", "Fixture", structure.Text, "", structure.Paragraphs, structure.Boundaries);
        var index = TextIndex.For(book);
        var chunks = index.Paragraphs.Chunk(10).Select((p,i) => new TextChunk(i+1,p[0].Start,p[^1].End,p[^1].End,"fixture",null,book.Text[p[0].Start..p[^1].End],[])).ToArray();
        await Measure("text_links_400_chunks_8000_sentences", () => Task.FromResult(ResultStore.Hash(JsonSerializer.Serialize(chunks.Select(c => TextIndex.Link(index,c))))));
        await Measure("chunking_4000_paragraphs", async () => {
            var result = await Chunking.Run(book,new(1800,100,100),"fixture",Path.Combine(root,"chunks-"+Guid.NewGuid().ToString("N")),new Embeddings(),null,null,default);
            return ResultStore.Hash(JsonSerializer.Serialize(result.Chunks));
        });
        var objects=Enumerable.Range(0,500).Select(i=>new SignificanceObject("o"+i,"event","Event",[],i%5==0&&i>0?["o"+(i-1)]:[])).ToArray();
        var units=objects.Select((o,i)=>new SelectionUnit("u"+i,i*100,(i+1)*100,i/50,[o.Id])).ToArray();
        var ratings=objects.Select((o,i)=>new SignificanceRating(o.Id,1+i%10,"Fixture",false,[])).ToArray();
        await Measure("selection_500_objects",()=>Task.FromResult(ResultStore.Hash(JsonSerializer.Serialize(SignificancePlanning.Select("25",50000,objects,units,ratings)))));
        var prose=JsonSerializer.Serialize(new { items=Enumerable.Range(0,1600).Select(i=>new {id=i,text="A distinct sentence number "+i}) });
        string packets=string.Concat(prose.Chunk(16).Select(c=>"data: "+JsonSerializer.Serialize(new {choices=new[]{new {index=0,delta=new {content=new string(c)}}}})+"\n\n"))+
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}\n\ndata: [DONE]\n\n";
        await Measure("cloud_stream_16_char_packets",async()=>{
            using var http=new HttpClient(new StreamHandler(packets));using var client=new CloudModelClient(http){OpenAiKey="fixture"};
            var reply=await client.Complete(new("openai/test","test","test",32768,Provider:"openai"),"fixture","fixture",8192,"benchmark",Path.Combine(root,Guid.NewGuid().ToString("N"),"run"),null,default,false,null,false);
            if(reply.Text!=prose)throw new Exception("Stream changed text");return ResultStore.Hash(reply.Text);
        });
        ResultStore.Write(Path.Combine(root,"benchmark.json"),reports);
        async Task Measure(string name,Func<Task<string>> action)
        {
            string expected=await action();var times=new List<double>();var allocations=new List<long>();
            for(int i=0;i<3;i++){
                GC.Collect();GC.WaitForPendingFinalizers();long before=GC.GetTotalAllocatedBytes(true);var clock=Stopwatch.StartNew();
                string digest=await action();clock.Stop();allocations.Add(GC.GetTotalAllocatedBytes(true)-before);times.Add(clock.Elapsed.TotalMilliseconds);
                if(digest!=expected)throw new Exception("Nondeterministic benchmark "+name);
            }
            reports.Add(new{Name=name,Milliseconds=times.Order().ElementAt(1),AllocatedBytes=allocations.Order().ElementAt(1),Digest=expected,Samples=times});
            Console.WriteLine($"BENCH {name}: {times.Order().ElementAt(1):F2} ms, {allocations.Order().ElementAt(1):N0} bytes");
        }
    }
    sealed class Embeddings:IWindowEmbeddings {public Task<float[][]> GetAsync(string[] texts,CancellationToken token)=>Task.FromResult(texts.Select(_=>new float[]{1,0}).ToArray());}
    sealed class StreamHandler(string packets):HttpMessageHandler {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(packets,Encoding.UTF8,"text/event-stream")});}
}
