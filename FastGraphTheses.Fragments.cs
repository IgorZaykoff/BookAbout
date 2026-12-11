using static BookForm.GraphThesisWorkflow;
using static BookForm.ExperimentRetellingPlan;
using static BookForm.ExperimentRetellingText;

namespace BookForm;

internal sealed partial class FastGraphTheses
{
    internal static FastGraphTheses ForFragments(Options options, Func<string,CancellationToken,Task<string>> resolve,
        Func<string,int,IThesisModel> open)
    {
        string key = options.ProfileKey.Length==0 || options.ProfileKey.EndsWith("/Economy",StringComparison.Ordinal)
            ? SignificanceSession.Hash(new { options.Model, options.Target, options.Share, options.Text })
            : SignificanceSession.Hash(new { options.Model, options.Target, options.Share, options.Text, options.ProfileKey });
        string path = Path.Combine(options.Root, "books", ResultStore.BookId(options.Book), "fragment-digest-v1", key);
        return new(options,path,resolve,open);
    }

    internal async Task<ReaderPackage> Fragments(IProgress<Update> progress, CancellationToken token)
    {
        using var guard = ThesisProcessing.Acquire(options.Root);
        var packets = Pack();
        var cards = new SavedCard[packets.Length][];
        var pending = new List<Packet>();
        foreach (var packet in packets)
        {
            token.ThrowIfCancellationRequested();
            string file = Path.Combine(folder,"packets",packet.Number+".json");
            if (File.Exists(file)) cards[packet.Number-1] = ResultStore.Read<SavedCard[]>(file);
            else pending.Add(packet);
        }
        int done = packets.Length-pending.Count;
        int covered = packets.Except(pending).Sum(p => p.Sources.Sum(s => s.End - s.Start));
        progress.Report(new(Stage.Entities, "Фрагменты из сохранённой работы", done, packets.Length));
        MelloMeter.Current?.Volume(input: packets.Sum(p => p.Sources.Sum(s => s.End - s.Start)), covered: covered);
        if (pending.Count > 0)
        {
            await using var model = await Local(Stage.Entities,progress,token);
            await Parallel.ForEachAsync(pending,new ParallelOptions {CancellationToken=token,
                MaxDegreeOfParallelism=await model.WorkersFor("fast-fragment-cards", token)},async (packet,ct) =>
            {
                cards[packet.Number-1] = await Analyze(packet,model,ct,fragments:true);
                MelloMeter.Current?.Volume(covered: Interlocked.Add(ref covered, packet.Sources.Sum(s => s.End - s.Start)));
                progress.Report(new(Stage.Entities,"Сохранено фрагментов",Interlocked.Increment(ref done),packets.Length));
            });
        }
        progress.Report(new(Stage.Review, "Собираю конспект и переходы к оригиналу", 0, 1));
        var sections = packets.Select(p =>
        {
            var groups = cards[p.Number-1].Select(c =>
            {
                var items = new List<Item> { new(c.Id,"thesis",false,Meaning(c),"",c.Condition,"",null,[c.Evidence],[]) };
                if (c.Example.Length>0 && c.ExampleEvidence!=null)
                    items.Add(new(c.Id+"-ex","example",true,c.Example,"","","",null,[c.ExampleEvidence],[]));
                return new Group(c.Id,items.ToArray());
            }).ToArray();
            return new Section(p.Number,$"Фрагмент {p.Number}",p.Sources[0].Start,p.Sources[^1].End,groups);
        }).ToArray();
        int examples = sections.SelectMany(s=>s.Groups).Sum(g=>g.Items.Length-1);
        var plan = new Plan(sections[0].Start,sections[^1].End,100,examples,examples,sections);
        var parts = sections.Select(s=>new Passage(s.Number,s.Groups.SelectMany(g=>g.Items)
            .Select(i=>new Row(i.Id,i.Meaning)).ToArray())).ToArray();
        token.ThrowIfCancellationRequested();
        var package = ExperimentReaderPackage.Create(Path.Combine(options.Root,"books",ResultStore.BookId(options.Book)),
            options.Book,options.Text,plan,new Review(parts,[]));
        MelloMeter.Current?.Volume(output: parts.Sum(p => p.Rows.Sum(r => r.Text.Length)));
        progress.Report(new(Stage.Review, "Конспект и ссылки собраны", 1, 1));
        return package;
    }
}
