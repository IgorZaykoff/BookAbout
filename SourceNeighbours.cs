// Подбирает связанные исходные фрагменты по сходству их представлений. Включение соседнего контекста
// помогает проверить утверждение по книге.

using System.Numerics;
using System.Text.RegularExpressions;

namespace BookForm;

// Immutable book-local index. A neighbour is context for reading, never evidence for a claim.
internal sealed class SourceNeighbours
{
    internal sealed record Passage(int Id,int Start,int End,string Text);
    private readonly Passage[] passages;
    private readonly HashSet<string>[] terms;
    private readonly Dictionary<string,List<int>> postings=new(StringComparer.Ordinal);
    private readonly float[][]? vectors;
    private readonly Dictionary<int,int> positions;
    internal string Mode {get;}

    internal SourceNeighbours(Passage[] passages,float[][]? vectors,string mode)
    {
        this.passages=passages;this.vectors=vectors;Mode=mode;
        positions=passages.Select((p,i)=>(p.Id,i)).ToDictionary(p=>p.Id,p=>p.i);
        terms=passages.Select(p=>Regex.Matches(p.Text.ToLowerInvariant().Replace('ё','е'),@"\p{L}{5,}")
            .Select(m=>m.Value[..Math.Min(6,m.Length)]).ToHashSet()).ToArray();
        for(int i=0;i<terms.Length;i++)foreach(string term in terms[i]){
            if(!postings.TryGetValue(term,out var list))postings[term]=list=[];
            list.Add(i);
        }
    }

    internal static async Task<SourceNeighbours> Build(Passage[] passages,string root,string? embedding,CancellationToken token)
    {
        float[][]? vectors=null;
        string mode="лексический поиск";
        if(passages.Length>1 && !string.IsNullOrWhiteSpace(embedding))
        {
            try
            {
                using var http=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromMinutes(3)};
                await using var session=new EmbeddingSession(http,root,embedding,"",false,null);
                await session.RecoverAsync();
                vectors=await session.GetAsync(passages.Select(p=>p.Text.Length<=600?p.Text:p.Text[..360]+"\n"+p.Text[^240..]).ToArray(),token);
                if(vectors.Length!=passages.Length || vectors.Any(v=>v.Length==0 || v.Length!=vectors[0].Length))
                    throw new InvalidDataException("Несовместимые размеры векторов исходных отрывков.");
                foreach(var v in vectors)
                {
                    double length=Math.Sqrt(Dot(v,v));
                    if(!double.IsFinite(length)||length<=0)throw new InvalidDataException("Пустой вектор исходного отрывка.");
                    for(int j=0;j<v.Length;j++)v[j]/=(float)length;
                }
                mode=embedding;
            }
            catch(Exception error) when(!token.IsCancellationRequested && error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
            {
                vectors=null; AppLog.Write("source-neighbours.lexical",new{embedding},error);
            }
        }
        token.ThrowIfCancellationRequested();
        return new(passages,vectors,mode);
    }

    static float Dot(float[] a,float[] b)
    {
        float sum=0;int i=0;
        for(;i<=a.Length-Vector<float>.Count;i+=Vector<float>.Count)
            sum+=Vector.Dot(new Vector<float>(a,i),new Vector<float>(b,i));
        for(;i<a.Length;i++)sum+=a[i]*b[i];
        return sum;
    }

    // Для обращения к предыстории ограничивает кандидатов материалом, уже встречавшимся по ходу книги. Это
    // сохраняет последовательность раскрытия информации.
    internal Passage? Earlier(int id,int distance=2)
    {
        int pos=positions[id],last=pos-distance;
        if(last<0)return null;
        var lexical=new Dictionary<int,double>();
        foreach(string word in terms[pos])
        {
            var list=postings[word];
            if(list.Count>Math.Clamp(passages.Length/8,6,80))continue;
            foreach(int at in list)if(at<=last)lexical[at]=lexical.GetValueOrDefault(at)+Math.Log(1d+passages.Length/list.Count);
        }
        // Small books use every preceding passage. Bound work on a very large book while
        // retaining rare-term matches and sampling across its full preceding history.
        var pool=lexical.Keys.ToHashSet();
        if(vectors!=null)
        {
            for(int i=0;i<=last;i+=Math.Max(1,(last+1)/400))pool.Add(i);
            for(int i=Math.Max(0,last-24);i<=last;i++)pool.Add(i);
        }
        double high=0;Passage? best=null;
        foreach(int i in pool.Order())
        {
            double lex=lexical.GetValueOrDefault(i);
            double cosine=vectors==null?0:Dot(vectors[pos],vectors[i]);
            if(lex<2 && cosine<.64)continue;
            double score=Math.Min(lex,12)/12+cosine;
            if(score>high){high=score;best=passages[i];}
        }
        return best;
    }

    internal object? Hint(int id)
    {
        var p=Earlier(id);
        return p==null?null:new {source=p.Id,earlierContext=p.Text[..Math.Min(240,p.Text.Length)]};
    }
}
