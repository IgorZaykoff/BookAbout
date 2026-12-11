// Оркестрирует подготовку научпопа из материалов книги. Частичные результаты этапов используются при
// продолжении после остановки.

using System.Diagnostics;
using System.Text.Json;

namespace BookForm;

public static class NonfictionPipeline
{
    sealed record EditorCheckpoint(NonfictionEditor.Reply Reply, string? SourceOnlyReason);

    // Older callers also pass through the local-only boundary.
    public static Task<RetellingResult> Run(string root, BookDocument book, IKinshipModel model, string identity,
        CancellationToken token, IProgress<string>? progress=null, IProgress<ProcessingProgress>? measured=null,
        LibraryStage[]? stages=null, Action<RetellingResult>? updated=null) =>
        RunLocal(root, book, model, identity, token, progress, measured, stages, updated);

    public static async Task<RetellingResult> RunLocal(string root, BookDocument book, IKinshipModel? model, string identity,
        CancellationToken token, IProgress<string>? progress=null, IProgress<ProcessingProgress>? measured=null,
        LibraryStage[]? stages=null, Action<RetellingResult>? updated=null,string? embedding=null)
    {
        if (!NonfictionLocalModel.Allows(model))
            throw new InvalidOperationException("Научпоп поддерживает только чтение по источнику и локальный редактор LM Studio.");
        string selected = model is NonfictionLocalModel local ? local.Identity : NonfictionLocalModel.SourceIdentity;
        if (identity != selected) throw new ArgumentException("Профиль не соответствует выбранному варианту научпопа.", nameof(identity));
        token.ThrowIfCancellationRequested();
        string bookFolder = ResultStore.SaveBook(root,book);
        string sourceFolder = Nonfiction.Folder(root,book,NonfictionLocalModel.SourceIdentity);
        string sourceVariant = Path.Combine(sourceFolder,Nonfiction.Mode);
        string fingerprint = NonfictionSourceIndex.Fingerprint(book);
        string imported = Environment.GetEnvironmentVariable("BOOKABOUT_NONFICTION_IMPORT") ?? Path.Combine(bookFolder,"nonfiction-imports","audited-links.json");
        string SourceInputs() => NonfictionCacheInputs.Source(bookFolder,fingerprint,book.Path,imported,token);
        var source = await SourceVersion();
        if (model == null) { updated?.Invoke(source); return source; }

        string folder = Nonfiction.Folder(root,book,identity), variant = Path.Combine(folder,Nonfiction.Mode);
        string path = Path.Combine(variant,"result.json");
        using var gate = await RequestExecutor.Lock(path,token);
        var document = source.Nonfiction!;
        string editorialInputs = NonfictionCacheInputs.Editor(identity,document);
        if(!string.IsNullOrWhiteSpace(embedding))editorialInputs=ResultStore.Hash(editorialInputs+"|"+embedding);
        var saved = Stored(path,editorialInputs);
        if (saved != null) { updated?.Invoke(saved); return saved; }
        progress?.Report("Вариант по источнику сохранён. Началась локальная редактура по частям главы.");
        using var accounting = RetellingAccounting.Begin(variant);
        WriteInfo(folder,identity,"LM Studio");
        var packets = NonfictionEdition.Plan(document);
        var byId = document.Sources.ToDictionary(s=>s.Id);
        var claims=Nonfiction.ReadingClaims(document);
        var semantic=string.IsNullOrWhiteSpace(embedding)?null:await SourceNeighbours.Build(
            claims.Select((c,i)=>new SourceNeighbours.Passage(i,0,c.Text.Length,c.Text)).ToArray(),root,embedding,token);
        var relatedIndex = new NonfictionRelatedClaims(claims,semantic);
        int done = 0, calls = 0, sourceOnlyPackets = 0, reusedPackets = 0;

        using var editTimer = RetellingAccounting.Span("nonfiction-local-edit-total");
        var pages = await ParallelWork.Map(packets,model.Parallelism,async packet =>
        {
            token.ThrowIfCancellationRequested();
            var input = NonfictionEditor.Request(packet,byId,relatedIndex.For(packet));
            string key = SignificanceSession.Hash(new { Nonfiction.Policy, identity, input });
            string checkpoint = Path.Combine(variant,"editor",key+".json");
            EditorCheckpoint? entry = null;
            if (File.Exists(checkpoint))
            {
                try
                {
                    entry = ResultStore.Read<EditorCheckpoint>(checkpoint);
                    NonfictionEditor.Review(packet,input,entry.Reply);
                    Interlocked.Increment(ref reusedPackets);
                }
                catch (Exception e) when(e is JsonException or InvalidDataException) { entry=null; }
            }
            if (entry == null)
            {
                string wire=SignificanceSession.Serialize(input);
                var budget=await model.GetBudgetAsync(token);
                int count=await model.CountAsync(NonfictionEditor.Prompt,wire,token);
                if (count>budget.AvailableInput) entry=new(new([],[],[]),"Объём пакета превышает доступный контекст.");
                else
                {
                    Interlocked.Increment(ref calls);
                    string raw=await model.ExtractAsync(NonfictionEditor.Prompt,wire,token);
                    entry=Decode(packet,input,raw);
                }
                ResultStore.Write(checkpoint,entry);
            }
            if (entry.SourceOnlyReason!=null) Interlocked.Increment(ref sourceOnlyPackets);
            var page = NonfictionEditor.Review(packet,input,entry.Reply);
            progress?.Report($"Локальная редактура {Interlocked.Increment(ref done)}/{packets.Length}.");
            return page;
        },token);
        var seen = Nonfiction.ReadingArguments(document).Select(a=>(string.Join("|",a.Premises),a.Conclusion,a.Kind)).ToHashSet();
        var additional = pages.SelectMany(p=>p.Relations).Where(a=>seen.Add((string.Join("|",a.Premises),a.Conclusion,a.Kind))).ToArray();
        document = document with { Arguments=[..document.Arguments,..additional],
            ArgumentAudits=[..document.ArgumentAudits, Audit(additional,"Локальная гипотеза о связи. Проверены точная цитата и оба адреса.")],
            Editorial=new(packets.Length,pages.Sum(p=>p.Edits.Length),pages.Sum(p=>p.Bridges.Length),additional.Length,pages.Sum(p=>p.Discarded)) { SourceOnlyPackets=sourceOnlyPackets } };
        if (source.Nonfiction!.InputsHash != SourceInputs())
            throw new IOException("Во время локальной редактуры изменились исходные материалы. Готовые редакторские пакеты сохранены для повторного запуска.");
        var result = Save(variant,Compose(document with { InputsHash=editorialInputs },packets,pages),book.Text.Length,token);
        editTimer.Success=true;
        ResultStore.Write(Path.Combine(variant,"local-run.json"),new { ApiUsd=0, ModelCalls=calls, Packets=pages.Length, CachedPackets=reusedPackets, SourceOnlyPackets=sourceOnlyPackets });
        updated?.Invoke(result);
        return result;

        async Task<RetellingResult> SourceVersion()
        {
            string resultPath = Path.Combine(sourceVariant,"result.json");
            using var sourceGate = await RequestExecutor.Lock(resultPath,token);
            for (int attempt=0; ; attempt++)
            {
                string inputs = SourceInputs();
                var existing = Stored(resultPath,inputs);
                if (existing != null) return existing;
                var built = BuildSource(inputs);
                if (built != null) return built;
                if (attempt >= 1) throw new IOException("Материалы книги меняются во время чтения. Повторите запуск после сохранения исходных файлов.");
            }
        }

        RetellingResult? BuildSource(string inputs)
        {
            using var localAccounting = RetellingAccounting.Begin(sourceVariant);
            WriteInfo(sourceFolder,NonfictionLocalModel.SourceIdentity,"На компьютере");
            var timer = Stopwatch.StartNew();
            progress?.Report("Индексирую оригинал и читаю сохранённые проверенные тезисы.");
            var (sources,limits) = NonfictionSourceIndex.Build(book,Path.Combine(bookFolder,"source.fb2"));
            NonfictionSourceIndex.Validate(book,sources);
            var prior = NonfictionCheckpointImport.Read(bookFolder,fingerprint,sources,token);
            double indexTime=timer.Elapsed.TotalSeconds;
            timer.Restart();
            var document = Extract(ResultStore.BookId(book),fingerprint,sources,limits,prior,token) with { InputsHash=inputs };
            double extractTime=timer.Elapsed.TotalSeconds;
            timer.Restart();
            progress?.Report($"Ищу связи по оригиналу. Тезисов в реестре — {document.Claims.Length}.");
            var savedEdges = NonfictionSavedLinks.Read(bookFolder,document,token,imported);
            document = Connect(document,token,savedEdges);
            double graphTime=timer.Elapsed.TotalSeconds;
            timer.Restart();
            var complete = Compose(document,NonfictionEdition.Plan(document),null);
            double writingTime=timer.Elapsed.TotalSeconds;
            if (inputs != SourceInputs()) return null;
            var result = Save(sourceVariant,complete,book.Text.Length,token);
            ResultStore.Write(Path.Combine(sourceVariant,"local-run.json"),new { ApiUsd=0, ModelCalls=0, ImportedClaims=prior.Sum(p=>p.Saved.Extraction.Claims.Length),
                IndexSeconds=indexTime, ExtractionSeconds=extractTime, GraphSeconds=graphTime, WritingSeconds=writingTime });
            return result;
        }

        RetellingResult? Stored(string path, string inputs)
        {
            if (!File.Exists(path)) return null;
            var r = ResultStore.Read<RetellingResult>(path);
            if (r.Fingerprint != fingerprint || r.Nonfiction?.Policy != Nonfiction.Policy || r.Nonfiction.InputsHash != inputs) return null;
            return Nonfiction.Ready(r) ? r : null;
        }
        void WriteInfo(string folder,string profile,string provider) => ResultStore.Write(Path.Combine(folder,"run-info.json"),
            new { Version=Nonfiction.Version, BookId=ResultStore.BookId(book), Fingerprint=NonfictionSourceIndex.Fingerprint(book),
                provider, model=profile, Stages=profile==identity && stages is {Length:>0} ? stages : new[]{new LibraryStage("nonfiction","Научпоп",provider,profile)} });
    }

    static EditorCheckpoint Decode(NonfictionEdition.Packet packet,NonfictionEditor.Input input,string raw)
    {
        try
        {
            var reply=RetellingProtocol.Parse<NonfictionEditor.Reply>(raw);
            NonfictionEditor.Review(packet,input,reply);
            return new(reply,null);
        }
        catch (Exception e) when(e is JsonException or InvalidDataException)
        {
            return new(new([],[],[]),"Редактор вернул неполные данные. В части сохранены формулировки оригинала.");
        }
    }

    internal static NonfictionDocument Extract(string bookId, string fingerprint, NonfictionSource[] sources, string[] limitations,
        IReadOnlyList<NonfictionCheckpointImport.Segment> prior, CancellationToken token)
    {
        var claims = new List<NonfictionClaim>(); var coverage = new List<NonfictionCoverage>(); var audits = new List<NonfictionExtractionAudit>();
        void Add(NonfictionExtraction x, NonfictionExtractionAudit a) { claims.AddRange(x.Claims); coverage.AddRange(x.Coverage); audits.Add(a); }
        int cursor=0;
        foreach (var segment in prior)
        {
            token.ThrowIfCancellationRequested();
            Fill(segment.Start);
            Add(segment.Saved.Extraction,segment.Saved.Audit);
            cursor = segment.Start + segment.Length;
        }
        Fill(sources.Length);
        if (claims.Count==0) limitations=[..limitations,"В тексте отсутствуют содержательные тезисы."];
        return new(Nonfiction.Policy,bookId,fingerprint,sources,claims.ToArray(),coverage.ToArray(),audits.ToArray(),[],[],[],[],limitations,"");

        void Fill(int end)
        {
            if (end<=cursor) return;
            var part = NonfictionLocalExtraction.Build(sources[cursor..end],token);
            Add(part.Extraction,part.Audit);
            cursor=end;
        }
    }

    internal static NonfictionDocument Connect(NonfictionDocument document, CancellationToken token, NonfictionArgument[]? saved=null)
    {
        var edges=(saved??[]).Concat(NonfictionSourceGraph.Build(document.Sources,document.Claims,token))
            .DistinctBy(e=>(string.Join("|",e.Premises.Order()),e.Conclusion,e.Kind)).ToArray();
        return document with {Arguments=edges,ArgumentAudits=[Audit(edges,"Проверены адреса утверждений и указатель связи в оригинале.")]};
    }

    static NonfictionArgumentAudit Audit(NonfictionArgument[] edges, string reason) =>
        new(edges.Select(e=>new NonfictionVerdict(e.Id,"supported",reason)).ToArray());

    internal static NonfictionDocument Compose(NonfictionDocument document, NonfictionEdition.Packet[] packets, NonfictionEditor.Page[]? edits)
    {
        var byId=document.Sources.ToDictionary(s=>s.Id);
        var lookup=Nonfiction.ReadingArguments(document).ToLookup(e=>e.Conclusion);
        var passages=packets.Select((p,i)=>NonfictionEdition.Compose(p,byId,p.Claims.SelectMany(c=>lookup[c.Id]).ToArray(),edits?[i])).ToArray();
        document=document with { Passages=passages,VerificationHash="" };
        return document with { VerificationHash=Nonfiction.Stamp(document) };
    }

    static RetellingResult Save(string variant,NonfictionDocument document,int sourceLength,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var r=Nonfiction.Project(document,sourceLength);
        if (r.Complete && !Nonfiction.Ready(r)) throw new InvalidDataException("Нарушена привязка тезисов, связей или изложения к оригиналу.");
        ResultStore.Text(Path.Combine(variant,"retelling.txt"),r.Text);
        ResultStore.Write(Path.Combine(variant,"result.json"),r);
        return r;
    }
}
