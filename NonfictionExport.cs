using System.Xml.Linq;
namespace BookForm;

public static class NonfictionExport
{
    internal static string? ClaimNote(string? voice, string? condition, string? doubt)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(voice)) lines.Add("Источник позиции — " + voice);
        if (!string.IsNullOrWhiteSpace(condition)) lines.Add("Условие — " + condition);
        if (!string.IsNullOrWhiteSpace(doubt)) lines.Add("Оговорка — " + doubt);
        return lines.Count == 0 ? null : string.Join("\n",lines);
    }

    static readonly object Gate=new();
    static readonly XNamespace Fb="http://www.gribuser.ru/xml/fictionbook/2.0",Link="http://www.w3.org/1999/xlink";
    static XDocument Document(string title,string author,string id,XElement body)=>new(new XElement(Fb+"FictionBook",new XAttribute(XNamespace.Xmlns+"l",Link),
        new XElement(Fb+"description",new XElement(Fb+"title-info",new XElement(Fb+"genre","sci_popular"),new XElement(Fb+"author",new XElement(Fb+"nickname",author.Length>0?author:"Не указан")),new XElement(Fb+"book-title",title),new XElement(Fb+"lang","ru")),
            new XElement(Fb+"document-info",new XElement(Fb+"author",new XElement(Fb+"nickname","BookAbout")),new XElement(Fb+"date",DateTime.UtcNow.ToString("yyyy-MM-dd")),new XElement(Fb+"id",id),new XElement(Fb+"version","1.0"))),body));
    internal static ReaderPackage Ensure(string root,LibraryVariant variant,RetellingResult? result=null){lock(Gate){
        result??=LibraryCatalog.OpenResult(root,variant);var data=result.Nonfiction??throw new InvalidDataException("Отсутствует структура научпопа.");
        string bookFolder=LibraryCatalog.Resolve(root,Path.Combine("books",variant.BookId));var book=ResultStore.Read<BookDocument>(Path.Combine(bookFolder,"book.json"));
        if(result.Mode!=Nonfiction.Mode||result.BookId!=variant.BookId||data.BookId!=variant.BookId||data.BookId!=ResultStore.BookId(book)||data.SourceHash!=NonfictionSourceIndex.Fingerprint(book))throw new InvalidDataException("Оригинал научпопа изменился.");
        NonfictionSourceIndex.Validate(book,data.Sources);
        string folder=LibraryCatalog.Resolve(root,Path.Combine("books",variant.BookId,"reader",variant.Id));Directory.CreateDirectory(folder);
        string original=Path.Combine(folder,"nonfiction-original.fb2"),retelling=Path.Combine(folder,"retelling.fb2"),manifest=Path.Combine(folder,"links.json");
        var map=Fb2Export.PrepareOriginal(bookFolder,book);
        var originalDocument=XDocument.Load(Path.Combine(bookFolder,"reader","original.fb2"));
        var sourceIds=new Dictionary<string,string>();
        foreach(var source in data.Sources.Where(s=>s.Component=="body"))
            sourceIds.Add(source.Id,map.ParagraphIds[source.Paragraph-1]);
        var noteGroups=data.Sources.Where(s=>s.Component=="notes").GroupBy(s=>s.Paragraph).ToArray();
        var noteSection=new XElement(Fb+"section",new XElement(Fb+"title",new XElement(Fb+"p","Примечания")));
        foreach(var group in noteGroups)
        {
            var rows=group.ToArray();
            var paragraph=originalDocument.Descendants(Fb+"body").Where(b=>(string?)b.Attribute("name") is "notes" or "comments" or "footnotes")
                .Descendants(Fb+"p").FirstOrDefault(p=>rows.All(s=>p.Value.Contains(s.Text,StringComparison.Ordinal)));
            paragraph=paragraph==null?new XElement(Fb+"p",string.Concat(rows.Select(s=>s.Text))):new XElement(paragraph);
            foreach(var attribute in paragraph.DescendantsAndSelf().Attributes("id").ToArray())attribute.Remove();
            string id="nf-note-"+group.Key;
            while(originalDocument.Descendants().Attributes("id").Any(a=>a.Value==id))id+="x";
            paragraph.SetAttributeValue("id",id);
            noteSection.Add(paragraph);
            foreach(var source in rows)sourceIds.Add(source.Id,id);
        }
        if(noteGroups.Length>0)originalDocument.Root!.Elements(Fb+"body").First(b=>(string?)b.Attribute("name") is not ("notes" or "comments" or "footnotes")).Add(noteSection);
        var body=new XElement(Fb+"body");var target=new XElement(Fb+"section",new XElement(Fb+"title",new XElement(Fb+"p","Тезисы и объяснения")));body.Add(target);
        var links=new List<ReaderTraceLink>();int number=0;
        var renderer = new NonfictionRenderer(data);
        string? owner = null;
        var claims = data.Claims.ToDictionary(c=>c.Id);
        foreach (var passage in data.Passages)
        foreach (var (block,group) in ReaderThesisLayout.Blocks(passage))
        {
            var paragraph = renderer.Paragraph(block);
            string id = "nf-reading-" + (++number);
            string role = block.DetailRole ?? block.Kind;
            bool startsGroup = owner != null && group != owner;
            owner = group;
            target.Add(new XElement(Fb+"p", new XAttribute("id",id),
                role == "thesis" ? new XElement(Fb+"strong",paragraph.Text) : (object)paragraph.Text));
            links.Add(new(id, paragraph.Sources.Select(s => sourceIds[s]).Distinct().ToArray())
                { Role = role, StartsGroup = startsGroup, FragmentId = passage.Id,
                    ClaimNote = block.ClaimNote ?? block.Claims.Where(claims.ContainsKey)
                        .Select(id=>claims[id]).Select(claim=>ClaimNote(claim.Voice,claim.Conditions,block.Doubt))
                        .FirstOrDefault(note=>note != null) ?? ClaimNote(null,null,block.Doubt) });
        }
        ResultStore.Text(original,originalDocument.ToString(SaveOptions.DisableFormatting));
        ResultStore.Text(retelling,Document(book.Title+" — тезисы и объяснения",book.Author,variant.Id,body).ToString(SaveOptions.DisableFormatting));
        ResultStore.Write(manifest,new ReaderTraceManifest(3,variant.BookId,0,0,original,retelling,links.ToArray()));
        return new(original,retelling,manifest,data.Limitations);
    }}
    internal static ReaderPackage Workspace(string bookFolder, BookDocument book, string edited,
        (NonfictionPassage Passage, NonfictionSource[] Sources)[] fragments, bool linkAcrossFragments = false, string? retellingTitle = null, bool preserveBlockOrder = false)
    {
        lock (Gate)
        {
            var map = Fb2Export.PrepareOriginal(bookFolder,book);
            var sourceDocument = XDocument.Load(Path.Combine(bookFolder,"reader","original.fb2"));
            var elements = sourceDocument.Descendants().ToArray();
            var positions = elements.Select((element,index) => (element,index))
                .Where(item => item.element.Attribute("id") != null)
                .ToLookup(item => (string)item.element.Attribute("id")!);
            var sourceParagraphs = BookStructure.For(book).Paragraphs;
            var workingParagraphs = BookStructure.FromText(edited).Paragraphs;
            var originalBody = new XElement(Fb+"body");
            var targetBody = new XElement(Fb+"body");
            var links = new List<ReaderTraceLink>();
            var sharedSources = linkAcrossFragments ? fragments.SelectMany(f => f.Sources).ToDictionary(source => source.Id) : null;
            int targetNumber = 0;
            int previousElement = -1, previousParagraph = -1;
            foreach (var (passage,sources) in fragments)
            {
                var sourceSection = new XElement(Fb+"section");
                var targetSection = new XElement(Fb+"section");
                originalBody.Add(sourceSection);
                targetBody.Add(targetSection);
                string SourceId(int paragraph) => $"workspace-source-{paragraph}";
                foreach (var group in sources.GroupBy(row => row.Paragraph).OrderBy(g => g.Key))
                {
                    int number = group.Key;
                    int index = number - 1;
                    var paragraph = workingParagraphs[index];
                    string text = edited[paragraph.Start..paragraph.End].TrimEnd('\r','\n');
                    var original = index < sourceParagraphs.Length ? sourceParagraphs[index] : null;
                    var match = original != null && text == book.Text[original.Start..original.End].TrimEnd('\r','\n')
                        ? positions[map.ParagraphIds[index]].FirstOrDefault() : default;
                    if (match.element != null && (previousParagraph == number-1 || number == 1))
                    {
                        int start = number==1 ? 0 : previousElement+1;
                        if (number==1 || previousElement>=0)
                        {
                            for (int at = start; at < match.index; at++)
                                if (elements[at].Name == Fb+"image" && elements[at].Parent?.Name == Fb+"section")
                                    sourceSection.Add(new XElement(elements[at]));
                        }
                    }
                    XElement rendered = match.element?.Name == Fb+"p" ? new XElement(match.element) : new XElement(Fb+"p",text);
                    rendered.SetAttributeValue("id",SourceId(number));
                    sourceSection.Add(rendered);
                    previousElement = match.element == null ? -1 : match.index;
                    previousParagraph = number;
                }
                var byId = sharedSources ?? sources.ToDictionary(row => row.Id);
                string? previousGroup = null;
                var reading = preserveBlockOrder
                    ? passage.Blocks.Select(block => (Block: block, Group: block.Claims.FirstOrDefault() ?? passage.Id))
                    : ReaderThesisLayout.Blocks(passage);
                foreach (var (block,group) in reading)
                {
                    string id = $"workspace-result-{++targetNumber}";
                    string role = block.DetailRole ?? block.Kind;
                    targetSection.Add(new XElement(Fb+"p",new XAttribute("id",id),
                        role=="thesis" ? new XElement(Fb+"strong",block.Text) : (object)block.Text));
                    links.Add(new(id,block.Sources.Select(source => SourceId(byId[source].Paragraph)).Distinct().ToArray())
                        {Role=role, StartsGroup=links.Count>0 && group!=previousGroup, FragmentId=passage.Id,
                         ClaimNote=block.ClaimNote ?? ClaimNote(null,null,block.Doubt)});
                    previousGroup = group;
                }
            }

            string key = retellingTitle == null ? SignificanceSession.Hash(new { edited, fragments })
                : SignificanceSession.Hash(new { edited, fragments, retellingTitle, preserveBlockOrder });
            string folder = Path.Combine(bookFolder,"reader","workspace",key);
            string left = Path.Combine(folder,"original.fb2"), right = Path.Combine(folder,"retelling.fb2"),
                manifest = Path.Combine(folder,"links.json");
            var originalDocument = Document(book.Title,book.Author,key+"-source",originalBody);
            originalDocument.Root!.Add(sourceDocument.Root!.Elements(Fb+"body").Where(body =>
                (string?)body.Attribute("name") is "notes" or "comments" or "footnotes").Select(body => new XElement(body)));
            originalDocument.Root.Add(sourceDocument.Root.Elements(Fb+"binary").Select(binary => new XElement(binary)));
            ResultStore.Text(left,originalDocument.ToString(SaveOptions.DisableFormatting));
            ResultStore.Text(right,Document(retellingTitle ?? book.Title+" — пересказ",book.Author,key,targetBody).ToString(SaveOptions.DisableFormatting));
            ResultStore.Write(manifest,new ReaderTraceManifest(3,map.BookId,0,0,left,right,links.ToArray()));
            return new(left,right,manifest,map.Warnings);
        }
    }
    public static void AppendSources(XElement section,NonfictionDocument d,string prefix,ISet<string>? used=null){
        XNamespace ns=section.Name.Namespace;var sources=d.Sources.ToDictionary(s=>s.Id);var blocks=d.Passages.SelectMany(p=>p.Blocks).ToArray();
        var paragraphs=section.Descendants(ns+"p").Where(p=>!p.Ancestors(ns+"title").Any()).Take(blocks.Length).ToArray();
        var renderer=new NonfictionRenderer(d);var rendered=blocks.Select(renderer.Paragraph).ToArray();var cited=rendered.SelectMany(p=>p.Sources).Distinct().ToArray();
        used??=section.DescendantsAndSelf().Attributes("id").Select(a=>a.Value).ToHashSet();int number=0;var ids=new Dictionary<string,string>();
        foreach(string id in cited){string anchor;do{anchor=prefix+"-"+(++number);}while(!used.Add(anchor));ids[id]=anchor;}
        for (int i = 0; i < Math.Min(paragraphs.Length, blocks.Length); i++)
        {
            var paragraph = paragraphs[i];
            string suffix = NonfictionRenderer.DoubtSuffix(blocks[i]);
            var lastText = paragraph.DescendantNodes().OfType<XText>().LastOrDefault();
            bool endsInDoubt = suffix.Length > 0 && lastText?.Value.EndsWith(suffix, StringComparison.Ordinal) == true;
            if (endsInDoubt) lastText!.Value = lastText.Value[..^suffix.Length];
            foreach (string source in rendered[i].Sources)
                paragraph.Add(" ", new XElement(ns+"a", new XAttribute(Link+"href","#"+ids[source]),
                    "["+Nonfiction.SourceLabel(sources[source])+"]"));
            if (endsInDoubt) paragraph.Add(suffix);
        }
        var appendix=new XElement(ns+"section",new XElement(ns+"title",new XElement(ns+"p","Точные источники тезисов")));
        foreach(string id in cited){var s=sources[id];appendix.Add(new XElement(ns+"p",new XAttribute("id",ids[id]),Nonfiction.SourceLabel(s)+": ",s.Text));if(s.Context.Length>0)appendix.Add(new XElement(ns+"p","Контекст таблицы: "+s.Context));}
        section.Add(appendix);
    }
}



