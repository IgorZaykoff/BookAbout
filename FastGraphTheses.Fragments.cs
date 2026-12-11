// Готовит быстрый конспект непосредственно по фрагментам. Оговорки и уточнения сохраняют привязку к
// материалу, из которого получен тезис.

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
        string path = Path.Combine(options.Root, "books", ResultStore.BookId(options.Book), "fragment-digest-v1", key + PromptCatalog.Revision(PromptRoute.Digest));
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
            await PrepareNeighbours(packets,token);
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
        var preflight = new SourcePreflight(options.Text);
        var sections = packets.Select(p =>
        {
            var groups = cards[p.Number-1].Select(c =>
            {
                var citation=preflight.Resolve(c.Evidence,p.Sources[0].Start,p.Sources[^1].End,c.Id);
                // A copied "this is only a legend" needs its original antecedent.
                // AttachQualifications restores that pair from the book after rendering.
                bool deictic=ReadingEvidence.DependsOnPremise(c.Condition)||ReadingEvidence.AnswersOriginalQuestion(c.Condition,citation.Quote);
                string meaning=deictic?ReadingEvidence.Complete(c.Text):Meaning(c);
                preflight.InspectClaim(c.Id,meaning,citation.Quote);
                var items = new List<Item> { new(c.Id,"thesis",false,meaning,"",deictic?"":c.Condition,"",null,[citation],[]) };
                if (c.Example.Length>0 && c.ExampleEvidence!=null)
                {
                    var example=preflight.Resolve(c.ExampleEvidence,p.Sources[0].Start,p.Sources[^1].End,c.Id+"-ex");
                    preflight.InspectClaim(c.Id+"-ex",c.Example,example.Quote);
                    items.Add(new(c.Id+"-ex","example",true,c.Example,"","","",null,[example],[]));
                }
                return new Group(c.Id,items.ToArray());
            }).ToList();
            AttachQualifications(p,groups);
            return new Section(p.Number,$"Фрагмент {p.Number}",p.Sources[0].Start,p.Sources[^1].End,
                groups.OrderBy(g=>g.Items[0].Evidence[0].Start).ToArray());
        }).ToArray();
        preflight.Save(Path.Combine(folder,"edition-source-preflight.json"));
        int examples = sections.SelectMany(s=>s.Groups).SelectMany(g=>g.Items).Count(i=>i.Additional);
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

    // When a source immediately retracts or qualifies a statement, keep both pieces together.
    // The reader gets the exact two passage addresses, including across a packet boundary.
    // Привязывает условия и оговорки к основному утверждению. При сокращении научпопа такая информация
    // может существенно менять смысл тезиса.
    private void AttachQualifications(Packet packet,List<Group> groups)
    {
        string original=options.Text;
        ExperimentEntities.Mention? previous=null;
        foreach(var s in packet.Sources)
        {
            int cursor=s.Start;
            foreach(string sentence in ReadingEvidence.Sentences(Slice(s)))
            {
                int at=original.IndexOf(sentence,cursor,s.End-cursor,StringComparison.Ordinal);
                if(at<0)continue;
                var current=new ExperimentEntities.Mention(at,at+sentence.Length,sentence);
                cursor=current.End;
                bool answer=ReadingEvidence.ConditionalAnswer(sentence) &&
                    (previous?.Quote.EndsWith('?')==true || original.AsSpan(0,at).TrimEnd().EndsWith("?"));
                if((ReadingEvidence.Qualification.IsMatch(sentence.TrimStart('(')) || answer) && sentence.Length<=550)
                {
                    var premise=previous;
                    if(premise==null && s.Start>0)
                    {
                        var prior=ReadingEvidence.Sentences(original[Math.Max(0,s.Start-1200)..s.Start]).LastOrDefault();
                        if(prior!=null && prior.Length<=550 && (s.Start<1200 || prior.Length<original[Math.Max(0,s.Start-1200)..s.Start].Trim().Length))
                        {
                            int pos=original.LastIndexOf(prior,s.Start-1,Math.Min(s.Start,1200),StringComparison.Ordinal);
                            if(pos>=0)premise=new(pos,pos+prior.Length,prior);
                        }
                    }
                    string id=$"qualification-{at}";
                    int target=premise==null?-1:groups.FindLastIndex(g=>g.Items.Any(item=>
                        ReadingEvidence.Represented(item.Meaning,premise.Quote)));
                    bool already=groups.Any(g=>g.Items.Any(i=>ReadingEvidence.Represented(i.Meaning,sentence)) &&
                        ((!ReadingEvidence.DependsOnPremise(sentence) && !answer)||premise==null||g.Items.Any(i=>ReadingEvidence.Represented(i.Meaning,premise.Quote))));
                    if(already){previous=current;continue;}
                    var caveat=new Item(id+"-q","caveat",false,sentence,"","","",null,[current],[]);
                    if(target>=0)
                    {
                        var g=groups[target];
                        groups[target]=g with{Items=[..g.Items,caveat]};
                    }
                    else if(premise!=null && premise.Quote.Length<=550)
                        groups.Add(new(id,[new(id,"thesis",false,premise.Quote,"","","",null,[premise],[]),caveat]));
                    else groups.Add(new(id,[caveat with {Role="thesis"}]));
                }
                previous=current;
            }
        }
    }
}
