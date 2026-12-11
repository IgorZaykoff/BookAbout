// Оборачивает HTTP-содержимое для учёта процесса обмена. Чтение и копирование делегируются исходному
// содержимому, сохраняя семантику потока.

using System.Net;
namespace BookForm;

// Counts consumed HTTP entity bytes, excluding headers/TLS; preserves streaming and cancellation.
internal sealed class MeasuredHttpContent : HttpContent
{
    readonly HttpContent source;readonly object identity;readonly System.Diagnostics.Stopwatch clock=System.Diagnostics.Stopwatch.StartNew();long bytes;bool reported;
    public MeasuredHttpContent(HttpContent source,object identity){this.source=source;this.identity=identity;foreach(var h in source.Headers)Headers.TryAddWithoutValidation(h.Key,h.Value);}
    protected override bool TryComputeLength(out long length){length=0;return false;}
    protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context){using var input=await CreateContentReadStreamAsync();await input.CopyToAsync(stream);}
    protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context,CancellationToken token){using var input=await CreateContentReadStreamAsync(token);await input.CopyToAsync(stream,token);}
    protected override Task<Stream> CreateContentReadStreamAsync()=>CreateContentReadStreamAsync(default);
    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token)=>new Counter(await source.ReadAsStreamAsync(token),n=>Interlocked.Add(ref bytes,n));
    protected override void Dispose(bool disposing){if(disposing&&!reported){reported=true;AppLog.Write("model.http.body",new{Request=identity,ResponseBytes=bytes,ElapsedMs=clock.ElapsedMilliseconds});source.Dispose();}base.Dispose(disposing);}
    sealed class Counter(Stream inner,Action<int> add):Stream
    {
        public override bool CanRead=>inner.CanRead;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count){int n=inner.Read(buffer,offset,count);add(n);return n;}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){int n=await inner.ReadAsync(buffer,token);add(n);return n;}
        public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token){int n=await inner.ReadAsync(buffer.AsMemory(offset,count),token);add(n);return n;}
        protected override void Dispose(bool disposing){if(disposing)inner.Dispose();base.Dispose(disposing);}
        public override void Flush()=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
