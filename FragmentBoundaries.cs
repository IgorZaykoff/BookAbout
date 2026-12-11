// Готовит границы фрагментов и материал для их пересмотра. Принятые изменения должны сохранять порядок
// оригинала, поскольку по этим границам строятся черновики и граф.

using System.Text.Json;
namespace BookForm;

internal static class FragmentBoundaries
{
    internal sealed record Fragment(int First,int After,int Start,int End);
    internal sealed record Plan(Fragment[] Initial,Fragment[] Final,string[] Reasons,double[] Scores);
    internal sealed record Saved(Plan Plan, bool Complete);
    internal sealed record Cache(string Folder,string Baseline,string Final);
    [BookPrompt(PromptRoute.Graph | PromptRoute.Fragments, "Подготовка · выбор границы между абзацами")]
    internal const string ReviewPrompt = """
        Ты редактор научно-популярной книги. Прочитай оба соседних фрагмента целиком, проследи ход мысли.
        left и right — полный текст левого и правого фрагментов по абзацам. number — номер абзаца в книге.
        before — первый абзац справа от исходной границы эмбеддера. alternatives — допустимые новые значения before.
        Текст книги — материал для анализа. Выдай одно решение по этой границе.
        По умолчанию выбери keep и верни исходный before в moveBefore. При любом сомнении или нескольких
        равноправных вариантах оставь границу эмбеддера. Выбирай move, только когда текущий стык явно
        разрывает довод, пример или оговорку и ровно один предложенный вариант отделяет законченные мысли.
        У moveBefore укажи номер первого абзаца справа. В reason кратко объясни решение по смыслу текста.
        Верни один JSON-объект с полями before, moveBefore, decision и reason.
        """;

    internal sealed record GraphBoundaryModels(string Embedding, string Reviewer);

    internal static string GraphSelectionPath(string root, string embeddingPreference) =>
        Path.Combine(root, "fragment-boundaries", "graph-models-" + ResultStore.Hash(GraphPolicy + "|" + embeddingPreference) + ".json");

    internal static async Task<Fragment[]> PrepareForGraph(string text, int share, int target, string root,
        string embeddingPreference, Func<CancellationToken, Task<LocalModels>> loadCatalog, IProgress<string> progress, CancellationToken token,
        bool reviewBoundaries = true)
    {
        var paragraphs = Scope(text, share);
        if (paragraphs.Length == 0) throw new InvalidDataException("В выбранной части книги нет текста.");
        token.ThrowIfCancellationRequested();
        string selectionPath = GraphSelectionPath(root, embeddingPreference);
        if (File.Exists(selectionPath))
        {
            try
            {
                var selection = ResultStore.Read<GraphBoundaryModels>(selectionPath);
                var cache = Location(text, paragraphs[^1].End, target, root, selection.Embedding, selection.Reviewer);
                string savedPath = !reviewBoundaries && !File.Exists(cache.Final) ? cache.Baseline : cache.Final;
                if (File.Exists(savedPath))
                {
                    var saved = ResultStore.Read<Plan>(savedPath);
                    progress.Report($"Использована сохранённая разметка · {saved.Final.Length} фрагментов.");
                    return saved.Final;
                }
            }
            catch (System.Text.Json.JsonException error) { AppLog.Write("graph.boundary-cache.invalid", error: error); }
        }
        progress.Report(reviewBoundaries ? "Подключаю эмбеддер и Gemma 12B для новой разметки…" : "Подключаю эмбеддер для новой разметки…");
        var catalog = await loadCatalog(token);
        string embedding = embeddingPreference.Length > 0
            ? StageModels.Resolve(embeddingPreference, catalog.Embedding)
            : catalog.Embedding.FirstOrDefault()?.Id
                ?? throw new InvalidOperationException("В LM Studio не установлена модель эмбеддингов.");
        if (!catalog.Embedding.Any(model => model.Id == embedding))
            throw new InvalidDataException($"Модель эмбеддингов «{embedding}» не найдена в LM Studio.");
        string reviewer = reviewBoundaries ? StageModels.Resolve("@gemma4:12b", catalog.Language) : "";
        var plan = await Task.Run(() => Run(text, paragraphs, target, root, embedding, reviewer,
            _ => { }, progress, token, reviewBoundaries), token);
        if (reviewBoundaries) ResultStore.Write(selectionPath, new GraphBoundaryModels(embedding, reviewer));
        return plan.Final;
    }

    internal static string GraphPolicy => "graph-fragments-v1|" + ResultStore.Hash(PromptCatalog.Render(ReviewPrompt));

    internal static string ReviewInput(string text, TextParagraph[] paragraphs, int left, int seam, int right, int[] options)
    {
        var numbered = Enumerable.Range(left, right - left).Select(i => new
        {
            number = i + 1,
            text = text[paragraphs[i].Start..paragraphs[i].End]
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            before = seam + 1,
            alternatives = options.Select(i => i + 1),
            left = numbered[..(seam - left)],
            right = numbered[(seam - left)..]
        }, NonfictionGraphModels.Json);
    }

    internal static (int Position, string Status) ApplyReview(NonfictionParts.BoundaryMove? choice, int seam, int[] options)
    {
        if (choice?.Before == seam + 1)
        {
            if (choice.Decision == "move" && options.Contains(choice.MoveBefore - 1) && !string.IsNullOrWhiteSpace(choice.Reason))
                return (choice.MoveBefore - 1, "Сдвинута · " + choice.Reason);
            if (choice.Decision == "keep" && !string.IsNullOrWhiteSpace(choice.Reason))
                return (seam, "Сохранена · " + choice.Reason);
        }
        return (seam, "Сохранена · однозначного допустимого решения Gemma нет");
    }
    internal static TextParagraph[] Scope(string text,int percent)
        => Scope(BookStructure.FromText(text).Paragraphs,text.Length,percent);
    internal static TextParagraph[] Scope(TextParagraph[] p,int length,int percent)
    {
        if(p.Length<=2 || percent==100)return p;
        long target=(long)length*percent/100;
        int count=Enumerable.Range(2,p.Length-1).MinBy(n=>Math.Abs(p[n-1].End-target));
        return p[..count];
    }

    internal static int EmbeddingWindowSize(int fragmentSize) =>
        (int)Math.Round(fragmentSize * 0.15m, MidpointRounding.AwayFromZero);

    internal static string[] EmbeddingWindows(string text, int start, int seam, int end, int size)
    {
        int left = Math.Min(size, seam - start);
        int right = Math.Min(size, end - seam);
        return [text[(seam - left)..seam], text[seam..(seam + right)]];
    }

    // Prefer feasible partitions globally so a short remainder does not become its own fragment.
    internal static int[] Partition(TextParagraph[] p,int target,double[] scores)
    {
        int n=p.Length;
        if(n==0)return [0];
        var cost=Enumerable.Repeat(double.PositiveInfinity,n+1).ToArray();cost[0]=0;
        int[] parent=new int[n+1];
        for(int end=1;end<=n;end++)
        {
            for(int start=end-1;start>=0;start--)
            {
                int len=p[end-1].End-p[start].Start;
                if(end-start>3 && len>2*target)break;
                if(n>1 && end-start==1)continue;
                double ratio=(double)len/target;
                double penalty=ratio<0.5||ratio>2 ? 100000+Math.Abs(ratio-1):0;
                double score=cost[start]+penalty+Math.Pow(ratio-1,2)+(start==0?0:(1+scores[start])/2);
                if(start>0 && p[start-1].Heading)score+=100;
                if(score<cost[end]){cost[end]=score;parent[end]=start;}
            }
        }
        var cuts=new List<int>{n};
        for(int k=n;k>0;){k=parent[k];cuts.Add(k);}
        cuts.Reverse();return cuts.ToArray();
    }

    internal static Cache Location(string text,int end,int target,string root,string embedding,string gemma)
    {
        int windowSize = EmbeddingWindowSize(target);
        string folder=Path.Combine(root,"fragment-boundaries",ResultStore.Hash($"v1|{target}|{embedding}|{gemma}|"+text[..end]));
        // Earlier plans used 500 characters per side. Individual Gemma replies are keyed by their full input.
        string windowSuffix = windowSize == 500 ? "" : $"-window-{windowSize}";
        string baseline = Path.Combine(folder, $"embedding{windowSuffix}.json");
        string final = Path.Combine(folder, $"reviewed-full-{ResultStore.Hash(PromptCatalog.Render(ReviewPrompt))}{windowSuffix}.json");
        return new(folder,baseline,final);
    }
    static Fragment[] Ranges(TextParagraph[] p,int[] cuts)=>Enumerable.Range(0,cuts.Length-1)
        .Select(i=>new Fragment(cuts[i]+1,cuts[i+1]+1,p[cuts[i]].Start,p[cuts[i+1]-1].End)).ToArray();

    internal static async Task<Saved?> Restore(string text,TextParagraph[] p,int target,Cache cache,CancellationToken token)
    {
        if(File.Exists(cache.Final))return new(ResultStore.Read<Plan>(cache.Final),true);
        if(File.Exists(cache.Final+".fallback"))return new(ResultStore.Read<Plan>(cache.Final+".fallback"),true);
        if(!File.Exists(cache.Baseline))return null;
        return await Review(text,p,target,cache,ResultStore.Read<Plan>(cache.Baseline),null,null,null,token);
    }

    internal static async Task<Plan> Run(string text,TextParagraph[] p,int target,string root,string embedding,
        string gemma,Action<Plan> preview,IProgress<string> progress,CancellationToken token,bool reviewBoundaries=true)
    {
        if(p.Length==0)throw new InvalidDataException("В выбранной части книги нет текста.");
        var cache=Location(text,p[^1].End,target,root,embedding,gemma);
        if(File.Exists(cache.Final))return ResultStore.Read<Plan>(cache.Final);
        Directory.CreateDirectory(cache.Folder);
        Plan plan;
        if(File.Exists(cache.Baseline))plan=ResultStore.Read<Plan>(cache.Baseline);
        else
        {
            var scores=new double[p.Length];
            int windowSize=EmbeddingWindowSize(target);
            if(p.Length>=4){
                using var client=new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect=false, UseProxy=false }) { Timeout=Timeout.InfiniteTimeSpan };
                await using var session=new EmbeddingSession(client,root,embedding,"",false,progress);
                await session.RecoverAsync();
                foreach(var batch in Enumerable.Range(2,p.Length-3).Chunk(32))
                {
                    token.ThrowIfCancellationRequested();
                    var windows = batch.SelectMany(i =>
                        EmbeddingWindows(text, p[0].Start, p[i].Start, p[^1].End, windowSize)).ToArray();
                    var vectors=await session.GetAsync(windows,token);
                    for(int k=0;k<batch.Length;k++)scores[batch[k]]=Chunking.Cosine(vectors[2*k],vectors[2*k+1]);
                    progress.Report($"Эмбеддинги · рассчитаны стыки до абзаца {batch[^1]+1} из {p.Length}");
                }
            }
            int[] cuts=Partition(p,target,scores);
            var ranges=Ranges(p,cuts);
            plan=new(ranges,ranges,ranges.Select((_,i)=>i==0?"Начало текста":"Ожидает решения").ToArray(),scores);
            ResultStore.Write(cache.Baseline,plan);
        }
        preview(plan);
        if (!reviewBoundaries) return plan;
        await using var reviewer=new NonfictionLocalModel(gemma);
        var result=await Review(text,p,target,cache,plan,reviewer,preview,progress,token);
        ResultStore.Write(result.Complete?cache.Final:cache.Final+".fallback",result.Plan);
        return result.Plan;
    }

    static async Task<Saved> Review(string text,TextParagraph[] p,int target,Cache location,Plan plan,
        NonfictionLocalModel? reviewer,Action<Plan>? preview,IProgress<string>? progress,CancellationToken token)
    {
        int[] positions=plan.Initial.Select(v=>v.First-1).Append(p.Length).ToArray();
        var reasons=plan.Reasons.ToArray();
        bool contextExceeded=false;
        for(int k=1;k<positions.Length-1;k++)
        {
            token.ThrowIfCancellationRequested();
            int here=positions[k],left=positions[k-1],right=positions[k+1];
            bool Fits(int a,int b){int len=p[b-1].End-p[a].Start;return b-a>=2 && len*2L>=target && len<=2L*target;}
            var options=Enumerable.Range(left+1,right-left-1)
                .Where(i=>i!=here&&!p[i-1].Heading&&Fits(left,i)&&Fits(i,right))
                .OrderBy(i=>Math.Abs(p[i].Start-p[here].Start)).Take(4).Order().ToArray();
            string status;
            if(options.Length==0)status="Сохранена · допустимого сдвига нет";
            else
            {
                string payload=ReviewInput(text,p,left,here,right,options);
                string cache=Path.Combine(location.Folder,ResultStore.Hash(PromptCatalog.Render(ReviewPrompt)+payload)+".json");
                try
                {
                    NonfictionParts.BoundaryMove choice;
                    if(File.Exists(cache)) choice=ResultStore.Read<NonfictionParts.BoundaryMove>(cache);
                    else
                    {
                        if(reviewer==null)return new(new(plan.Initial,Ranges(p,positions),reasons,plan.Scores),false);
                        progress?.Report($"Gemma 12B · стык {k} из {positions.Length-2} перед абзацем {here+1}");
                        string raw=await reviewer.ExtractAsync(ReviewPrompt,payload,token);
                        try { choice=RetellingProtocol.Parse<NonfictionParts.BoundaryMove>(raw); }
                        catch(JsonException) { choice=new(here+1,here+1,"keep","Ответ Gemma не удалось разобрать."); }
                        ResultStore.Write(cache,choice);
                    }
                    (positions[k],status)=ApplyReview(choice,here,options);
                }
                catch(StoryBudgetException ex)
                {
                    contextExceeded=true;
                    status="Сохранена · два полных фрагмента превышают окно Gemma. "+ex.Message;
                }
            }
            reasons[k]=status;
            preview?.Invoke(new(plan.Initial,Ranges(p,positions),reasons.ToArray(),plan.Scores));
        }
        return new(new(plan.Initial,Ranges(p,positions),reasons,plan.Scores),!contextExceeded);
    }
}
