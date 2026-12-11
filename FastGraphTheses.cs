using System.Text.Encodings.Web;
using BookForm.Providers;
using System.Text.Json;
using static BookForm.GraphThesisWorkflow;
using static BookForm.ExperimentRetellingPlan;
using Evidence=BookForm.ExperimentEntities.Mention;
using Passage=BookForm.ExperimentRetellingText.Passage;
using Row=BookForm.ExperimentRetellingText.Row;

namespace BookForm;

internal sealed partial class FastGraphTheses(Options options,string folder,Func<string,CancellationToken,Task<string>> resolve,
    Func<string,int,IThesisModel> open)
{
    internal const string Policy="fast-graph-theses-v1";
    internal sealed record Card(int Source,string Claim,string Concept,string Condition,string Example,int ExampleSource,int Needs,string Relation);
    private sealed record Reply(Card[] Cards);
    private sealed record Source(int Id,int Start,int End);
    private sealed record Packet(int Number,Source[] Sources);
    private sealed record SavedCard(string Id,int Packet,string Text,string Concept,string Condition,Evidence Evidence,
        string Example,Evidence? ExampleEvidence,string? Needs,string Relation);
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNameCaseInsensitive=true};
    string Registry=>Path.Combine(folder,"entities.json");
    string Cards=>Path.Combine(folder,"cards.json");
    string Slice(Source s)=>options.Text[s.Start..s.End];
    Evidence Cite(Source s)=>new(s.Start,s.End,Slice(s));
    static string Meaning(SavedCard c)=>string.IsNullOrWhiteSpace(c.Condition)||c.Text.Contains(c.Condition,StringComparison.OrdinalIgnoreCase)
        ?c.Text:c.Text+" "+c.Condition;
    static bool Remote(string model)=>BookForm.Providers.CloudModelClient.IsCloud(model)||
        model.StartsWith(BookForm.Providers.GigaChatClient.Prefix,StringComparison.Ordinal)||ThesisGateway.ForWriter(model)!=null;

    async Task<IThesisModel> Local(Stage stage,IProgress<Update> progress,CancellationToken ct)
    {
        if(options.Remote||Remote(options.Model))throw new InvalidOperationException("Быстрый граф работает в LM Studio.");
        string id=options.ProfileKey.Length>0?options.ProfileKey:await resolve(options.Model,ct);
        if(Remote(id))throw new InvalidOperationException("Для быстрого графа выберите локальную модель.");
        if(options.ProfileKey.Length==0)progress.Report(new(stage,"LM Studio · "+id,Writer:id));
        return open(id,4000);
    }

    internal static int PacketLimit(int target)=>(int)Math.Clamp((long)target*6,2000,13000);

    Packet[] Pack()
    {
        var scope=FragmentBoundaries.Scope(options.Text,options.Share);
        if(scope.Length==0)throw new InvalidDataException("Нет текста для тезисов.");
        int limit=PacketLimit(options.Target);
        var packets=new List<Packet>();
        var current=new List<Source>();int id=0;
        void Flush(){if(current.Count>0){packets.Add(new(packets.Count+1,current.ToArray()));current.Clear();}}
        foreach(var paragraph in scope)
        {
            if(paragraph.Heading && current.Count>0 && paragraph.Start-current[0].Start>limit/2)Flush();
            for(int start=paragraph.Start;start<paragraph.End;)
            {
                int end=Math.Min(start+limit,paragraph.End);
                if(end<paragraph.End){
                    int space=options.Text.LastIndexOf(' ',end-1,end-start);
                    if(space>start+limit/2)end=space+1;
                    else if(char.IsHighSurrogate(options.Text[end-1]))end--;
                }
                if(current.Count>0 && end-current[0].Start>limit)Flush();
                current.Add(new(++id,start,end));start=end;
            }
        }
        Flush();return packets.ToArray();
    }

    static async Task<T> Ask<T>(IThesisModel model,string operation,string prompt,object input,string path,T fallback,CancellationToken ct)
    {
        try
        {
            string raw=await model.Ask(operation,prompt,JsonSerializer.Serialize(input,Json),4000,path,ct);
            return RetellingProtocol.Parse<T>(raw);
        }
        catch(Exception error) when(error is JsonException or GenerationInterruptedException {Reason:"length" or "repetition"})
        {
            AppLog.Write("fast-graph.source-fallback",new{operation},error);
            return fallback;
        }
    }

    async Task<SavedCard[]> Analyze(Packet packet,IThesisModel model,CancellationToken ct,bool fragments=false)
    {
        string file=Path.Combine(folder,"packets",packet.Number+".json");
        if(File.Exists(file))return ResultStore.Read<SavedCard[]>(file);
        var reply=await Ask<Reply>(model,fragments?"fast-fragment-cards":"fast-graph-cards",
            fragments ? "Дай готовые к чтению тезисы фрагмента по порядку. Верни JSON {cards:[{source,claim,condition,concept,example,exampleSource}]}. source — номер абзаца. Сохрани условия, авторство и степень уверенности. Пример необязателен; укажи его абзац. Каждый тезис должен быть понятен самостоятельно." :
            "Выдели основные разные тезисы автора из всего пакета по порядку, обычно 3–8. source — номер абзаца-источника. claim — законченная мысль с авторством и модальностью, concept — короткое понятие. condition — существенная оговорка или пусто. example — конкретный пример или пусто, exampleSource — его абзац или 0. needs — порядковый номер другой карточки В ОТВЕТЕ (с 1), только если тезис явно опирается на неё; иначе 0. relation — посылка, условие, определение, возражение или оговорка. Не превращай корреляцию в причину.",
            packet.Sources.Select(s=>new{source=s.Id,text=Slice(s)}),folder,new Reply([]),ct);
        var byId=packet.Sources.ToDictionary(s=>s.Id);
        var cards=new List<SavedCard>();
        string Key(int n)=>$"p{packet.Number}-t{n}";
        int i=0;
        foreach(var c in reply.Cards??[])
        {
            i++;
            if(c==null||!byId.TryGetValue(c.Source,out var source)||string.IsNullOrWhiteSpace(c.Claim))continue;
            byId.TryGetValue(c.ExampleSource,out var example);
            cards.Add(new(Key(i),packet.Number,c.Claim.Trim(),c.Concept?.Trim()??"",c.Condition?.Trim()??"",Cite(source),
                c.Example?.Trim()??"",example==null?null:Cite(example),c.Needs>0&&c.Needs!=i?Key(c.Needs):null,c.Relation??""));
        }
        if(cards.Count==0)
        {
            // Retain a source-backed passage when the batch contains no addressable model rows.
            var s=packet.Sources.MaxBy(s=>s.End-s.Start)!;
            cards.Add(new(Key(1),packet.Number,Slice(s).Trim(),"","",Cite(s),"",null,null,""));
        }
        var sorted=cards.OrderBy(c=>c.Evidence.Start).ToArray();ResultStore.Write(file,sorted);return sorted;
    }

    async Task<Result> Entities(IProgress<Update> progress,CancellationToken ct)
    {
        var packets=Pack();await using var model=await Local(Stage.Entities,progress,ct);
        var all=new SavedCard[packets.Length][];int done=0;
        await Parallel.ForEachAsync(packets,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=await model.WorkersFor("fast-graph-cards", ct)},async(p,t)=>{
            all[p.Number-1]=await Analyze(p,model,t);
            progress.Report(new(Stage.Entities,"Извлечение тезисов и условий",Interlocked.Increment(ref done),packets.Length));
        });
        var cards=all.SelectMany(a=>a).ToArray();
        var entities=cards.GroupBy(c=>c.Concept.Length>0?c.Concept:c.Text,StringComparer.OrdinalIgnoreCase)
            .Select((g,i)=>new ExperimentEntities.Entity("e"+(i+1),g.Key,"понятие",3,[],g.Select(Meaning).Distinct().ToArray(),g.Select(c=>c.Evidence).Distinct().ToArray())).ToArray();
        var registry=new ExperimentEntities.Result(Policy,options.Model,options.Share,packets[^1].Sources[^1].End,entities)
        {Fragments=packets.Select(p=>new FragmentBoundaries.Fragment(p.Sources[0].Id,p.Sources[^1].Id+1,p.Sources[0].Start,p.Sources[^1].End)).ToArray()};
        ResultStore.Write(Cards,cards);ResultStore.Write(Registry,registry);
        return new(Stage.Entities,true,$"Сохранено тезисов: {cards.Length}. Пакетов: {packets.Length}.",Entities:registry);
    }

    Result Dependencies()
    {
        var reg=ResultStore.Read<ExperimentEntities.Result>(Registry);
        var cards=ResultStore.Read<SavedCard[]>(Cards);
        var concepts=reg.Entities.ToDictionary(e=>e.Name,e=>e.Id,StringComparer.OrdinalIgnoreCase);
        var ids=cards.Select(c=>c.Id).ToHashSet();
        // Some models return a source paragraph number instead of a card ordinal.
        // Resolve that spelling only inside the packet and only when the source has one card.
        var byStart=cards.ToLookup(c=>(c.Packet,c.Evidence.Start));
        var sourceIds=new Dictionary<string,string>();
        foreach(var packet in Pack())
        foreach(var source in packet.Sources)
        {
            var candidates=byStart[(packet.Number,source.Start)].Take(2).ToArray();
            if(candidates.Length==1)sourceIds[$"p{packet.Number}-t{source.Id}"]=candidates[0].Id;
        }
        var nodes=new List<ExperimentDependencyGraph.Node>();
        var edges=new List<ExperimentDependencyGraph.Edge>();var previous=new Dictionary<string,SavedCard>(StringComparer.OrdinalIgnoreCase);
        foreach(var c in cards)
        {
            string concept=concepts[c.Concept.Length>0?c.Concept:c.Text];
            nodes.Add(new(c.Id,"тезис",c.Text,"",c.Condition,[concept],c.Evidence));
            if(c.Example.Length>0 && c.ExampleEvidence!=null)
            {
                nodes.Add(new(c.Id+"-ex","пример",c.Example,"","",[concept],c.ExampleEvidence));
                edges.Add(new(c.Id+"-ex",c.Id,"пример","Иллюстрация тезиса",c.ExampleEvidence));
            }
            string? needs=c.Needs;
            if(needs!=null && !ids.Contains(needs))needs=sourceIds.GetValueOrDefault(needs);
            if(needs!=null && needs!=c.Id && c.Relation is "посылка" or "условие" or "определение" or "возражение" or "оговорка")
                edges.Add(new(c.Id,needs,c.Relation,"Указано при чтении фрагмента",c.Evidence));
            if(c.Concept.Length==0)continue;
            if(previous.TryGetValue(c.Concept,out var old)&&old.Packet!=c.Packet)
                edges.Add(new(c.Id,old.Id,"общее понятие",c.Concept,c.Evidence));
            previous[c.Concept]=c;
        }
        var graph=new ExperimentDependencyGraph.Graph(Policy,nodes.ToArray(),edges.ToArray(),0);
        ResultStore.Write(ExperimentDependencyGraph.ResultPath(folder,reg),graph);
        return new(Stage.Dependencies,true,$"Шагов: {nodes.Count}. Связей: {edges.Count}.",Graph:graph);
    }

    Result StructureStage(string graphFile)
    {
        var cards=ResultStore.Read<SavedCard[]>(Cards);
        var graph=ResultStore.Read<ExperimentDependencyGraph.Graph>(graphFile);
        var edges=graph.Edges.Where(e=>e.Kind!="общее понятие").ToLookup(e=>e.From);
        var packets=Pack();
        var sections=cards.GroupBy(c=>c.Packet).Select(batch=>{
            var packet=packets[batch.Key-1];
            var groups=batch.GroupBy(Meaning,StringComparer.OrdinalIgnoreCase).Select(group=>{
                var first=group.First();
                var links=group.SelectMany(c=>edges[c.Id]).Select(e=>new Link(e.From+"/"+e.Needs,e.Kind,e.From,e.Needs,e.Reason,e.Evidence)).ToArray();
                var items=new List<Item>{new(first.Id,"thesis",false,first.Text,"",first.Condition,"",null,group.Select(c=>c.Evidence).Distinct().ToArray(),links)};
                foreach(var c in group.Where(c=>c.Example.Length>0 && c.ExampleEvidence!=null))
                    items.Add(new(c.Id+"-ex","example",true,c.Example,"","","",null,[c.ExampleEvidence!],[]));
                return new Group(first.Id,items.ToArray());
            }).ToArray();
            return new Section(batch.Key,batch.First().Concept,packet.Sources[0].Start,packet.Sources[^1].End,groups);
        }).ToArray();
        var ids=sections.SelectMany(s=>s.Groups).SelectMany(g=>g.Items).Select(i=>i.Id).ToHashSet();
        sections=sections.Select(s=>s with{Groups=s.Groups.Select(g=>g with{Items=g.Items.Select(i=>i with{Links=i.Links.Where(l=>ids.Contains(l.Needs)).ToArray()}).ToArray()}).ToArray()}).ToArray();
        var structure=new Structure(sections[0].Start,sections[^1].End,sections);
        ResultStore.Write(StructurePath(graphFile),structure);
        return new(Stage.Structure,true,$"Разделов: {sections.Length}.",Structure:structure);
    }

    async Task<Result> WriteStage(Plan plan,string file,IProgress<Update> progress,CancellationToken ct)
    {
        await using var model=await Local(Stage.Writing,progress,ct);
        var parts=new Passage[plan.Sections.Length];int done=0;
        await Parallel.ForEachAsync(plan.Sections.Select((s,i)=>(s,i)),new ParallelOptions{MaxDegreeOfParallelism=await model.WorkersFor("fast-graph-write", ct),CancellationToken=ct},async (pair,t)=>{
            var (section,index)=pair;
            string path=Path.Combine(Path.GetDirectoryName(file)!,"writing",section.Number+".json");
            if(File.Exists(path))parts[index]=ResultStore.Read<Passage>(path);
            else
            {
                var items=section.Groups.SelectMany(g=>g.Items).ToArray();
                var rows=new List<Row>();
                foreach(var batch in items.Chunk(12))
                {
                    var reply=await Ask<ExperimentRetellingText.Reply>(model,"fast-graph-write",
                        "Напиши на русском по одному короткому и понятному абзацу на каждый id. Свяжи мысли по порядку. Сохрани примеры, авторство и условия, не усиливай причинность. Верни rows с id и text.",
                        batch.Select(i=>new{i.Id,i.Role,i.Meaning,i.Conditions}),folder,new ExperimentRetellingText.Reply([]),t);
                    foreach(var i in batch)
                    {
                        var prose=reply.Rows?.FirstOrDefault(r=>r?.Id==i.Id)?.Text?.Trim();
                        rows.Add(new(i.Id,string.IsNullOrWhiteSpace(prose)?(i.Meaning+" "+i.Conditions).Trim():prose));
                    }
                }
                parts[index]=new(section.Number,rows.ToArray());ResultStore.Write(path,parts[index]);
            }
            progress.Report(new(Stage.Writing,"Написание по пакетам",Interlocked.Increment(ref done),parts.Length));
        });
        var draft=new ExperimentRetellingText.Draft(parts);
        ResultStore.Write(ExperimentRetellingText.DraftPath(file),draft);
        return new(Stage.Writing,true,$"Написано частей: {parts.Length}.",Plan:plan,Draft:draft);
    }

    async Task<Result> ReviewStage(Plan plan,string file,IProgress<Update> progress,CancellationToken ct)
    {
        string accepted=ExperimentRetellingText.AcceptedPath(file);
        if(File.Exists(accepted) && ResultStore.Read<ExperimentRetellingText.Review>(accepted) is {Passed:true,ReviewPolicy:Policy} saved)
            return new(Stage.Review,true,"Открыта сохранённая проверка.",Plan:plan,Review:saved);
        var draft=ResultStore.Read<ExperimentRetellingText.Draft>(ExperimentRetellingText.DraftPath(file));
        var items=plan.Sections.SelectMany(s=>s.Groups).SelectMany(g=>g.Items).ToArray();
        var rows=draft.Parts.SelectMany(p=>p.Rows).ToDictionary(r=>r.Id);
        foreach(var item in items){
            ct.ThrowIfCancellationRequested();
            if(!rows.TryGetValue(item.Id,out var row)||string.IsNullOrWhiteSpace(row.Text)||item.Evidence.Length==0)throw new InvalidDataException("Нет текста или источника: "+item.Id);
            foreach(var src in item.Evidence)ValidateSource(src,options.Text,plan.SourceStart,plan.SourceEnd);
        }
        var sample=new[]{items[0],items[items.Length/2],items[^1]}.Concat(items.Where(i=>i.Conditions.Length>0).Take(3))
            .Concat(items.Where(i=>i.Role=="example").Take(1)).DistinctBy(i=>i.Id).ToArray();
        await using var model=await Local(Stage.Review,progress,ct);
        var corrections = await ParallelWork.Map(sample.Chunk(2).ToArray(), await model.WorkersFor("fast-graph-review", ct), async batch => {
            var audit=await Ask<ExperimentRetellingText.Audit>(model,"fast-graph-review",
                "Сравни тезис с источником. Проверь причинность, оговорки и авторство. Только смысловые искажения. Верни verdicts для каждого id: id, ok, reason.",
                batch.Select(i=>new{i.Id,draft=rows[i.Id].Text,original=i.Evidence[0].Quote}),folder,new ExperimentRetellingText.Audit([]),ct);
            return batch.Where(i=>audit.Verdicts?.FirstOrDefault(v=>v?.Id==i.Id)?.Ok!=true).ToArray();
        }, ct);
        var fixes = corrections.SelectMany(group => group).ToDictionary(i => i.Id, i => i.Evidence[0].Quote.Trim());
        var review=new ExperimentRetellingText.Review(draft.Parts.Select(p=>p with{Rows=p.Rows.Select(r=>fixes.TryGetValue(r.Id,out var exact)?r with{Text=exact}:r).ToArray()}).ToArray(),[]){ReviewPolicy=Policy};
        ResultStore.Write(ExperimentRetellingText.ReviewPath(file),review);
        ResultStore.Write(ExperimentRetellingText.AcceptedPath(file),review);
        return new(Stage.Review,true,$"Проверены источники всех {items.Length} блоков. Смысловая выборка: {sample.Length}, исправлено: {fixes.Count}.",Plan:plan,Review:review);
    }

    internal async Task<Result> Execute(Stage stage,string graph,IProgress<Update> progress,CancellationToken ct)
    {
        if(stage==Stage.Entities)return await Entities(progress,ct);
        if(stage==Stage.Dependencies)return Dependencies();
        if(stage==Stage.Structure)return StructureStage(graph);
        string file=PlanPath(graph,options.Illustrations);
        var plan=ResultStore.Read<Plan>(file);
        return stage==Stage.Writing?await WriteStage(plan,file,progress,ct):await ReviewStage(plan,file,progress,ct);
    }
}
