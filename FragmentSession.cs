// Сохраняет и открывает сессию фрагментной обработки. Поиск предыдущей работы нужен при повторном
// открытии этапа.

namespace BookForm;

// Preferences identify the active workspace. Stage data stays in the original content-addressed files.
internal sealed record FragmentSession(int Share, int Target, string Embedding, string Reviewer, string? Writer=null)
{
    internal void Save(string preparationFolder) => ResultStore.Write(Path.Combine(preparationFolder, "stages.json"), this);

    internal sealed record View(FragmentSession Settings, FragmentBoundaries.Saved? Boundaries,
        FragmentDrafts.Work[] Work, NonfictionPartReading.Candidate?[] Drafts);

    internal async Task<View> Restore(string text,string root,string preparation,bool discover,CancellationToken token)
    {
        var all=BookStructure.FromText(text).Paragraphs;
        var settings=discover ? FindPrevious(text,all,root,token) : this;
        var p=FragmentBoundaries.Scope(all,text.Length,settings.Share);
        var empty=new View(settings,null,[],[]);
        if(p.Length==0 || string.IsNullOrWhiteSpace(settings.Embedding) || string.IsNullOrWhiteSpace(settings.Reviewer))return empty;
        var cache=FragmentBoundaries.Location(text,p[^1].End,settings.Target,root,settings.Embedding,settings.Reviewer);
        var boundaries=await FragmentBoundaries.Restore(text,p,settings.Target,cache,token);
        var view=empty with {Boundaries=boundaries};
        string drafts=Path.Combine(preparation,"fragment-drafts");
        if(boundaries is not {Complete:true} || !Directory.Exists(drafts))return view;
        var plan=boundaries.Plan;
        if(settings.Writer is {Length:>0} writer)
            return ReadDrafts(FragmentDrafts.Prepare(text,plan,drafts,writer));
        if (PromptCatalog.Revision(PromptRoute.Fragments).Length != 0) return view;
        // Before the per-book settings file existed the writer was represented by a policy directory.
        // Only accept a candidate whose file key matches the exact current input and whose sources validate.
        foreach(var folder in new DirectoryInfo(drafts).EnumerateDirectories().OrderByDescending(d=>d.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            var previous=ReadDrafts(FragmentDrafts.PrepareInFolder(text,plan,folder.FullName));
            if(previous.Drafts.Any(d=>d!=null))return previous;
        }
        return view;

        View ReadDrafts(FragmentDrafts.Work[] work)
        {
            var results=work.Select(item=>{token.ThrowIfCancellationRequested();return FragmentDrafts.Restore(item);}).ToArray();
            return view with {Work=work,Drafts=results};
        }
    }

    FragmentSession FindPrevious(string text,TextParagraph[] paragraphs,string root,CancellationToken token)
    {
        string directory=Path.Combine(root,"fragment-boundaries");
        if(text.Length==0 || Embedding.Length==0 || Reviewer.Length==0 || !Directory.Exists(directory))return this;
        foreach(var file in new DirectoryInfo(directory).EnumerateFiles("embedding*.json",SearchOption.AllDirectories)
            .OrderByDescending(f=>f.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            int width=500;
            if(file.Name!="embedding.json" && (!file.Name.StartsWith("embedding-window-",StringComparison.Ordinal) ||
                !int.TryParse(Path.GetFileNameWithoutExtension(file.Name)["embedding-window-".Length..],out width)))continue;
            var plan=ResultStore.Read<FragmentBoundaries.Plan>(file.FullName);
            if(plan.Initial is not {Length:>0})continue;
            int end=plan.Initial[^1].End;
            if(end<=0 || end>text.Length)continue;
            // Recover the former slider setting from the prefix ending on a whole paragraph.
            int share=Enumerable.Range(1,100).OrderBy(s=>Math.Abs((long)text.Length*s-100L*end))
                .FirstOrDefault(s=>FragmentBoundaries.Scope(paragraphs,text.Length,s).LastOrDefault()?.End==end);
            if(share==0)continue;
            int middle=(int)Math.Round(width/0.15);
            foreach(int target in new[]{Target}.Concat(Enumerable.Range(Math.Max(100,middle-4),9)).Distinct())
            {
                if(target>1000000 || FragmentBoundaries.EmbeddingWindowSize(target)!=width)continue;
                var cache=FragmentBoundaries.Location(text,end,target,root,Embedding,Reviewer);
                if(string.Equals(cache.Baseline,file.FullName,StringComparison.OrdinalIgnoreCase))
                    return this with {Share=share,Target=target};
            }
        }
        return this;
    }
}
