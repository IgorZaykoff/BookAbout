using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BookForm;

public sealed record ReaderPackage(string OriginalPath,string RetellingPath,string ManifestPath,string[] Warnings);
public sealed record ReaderTraceLink(string ThesisId,string[] SourceIds)
{
    public string? Role { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceEdited { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ClaimNote { get; init; }
    public bool StartsGroup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FragmentId { get; init; }
}
public sealed record ReaderTraceManifest(int Version,string BookId,int DetailLevel,int DetailPercent,string OriginalPath,string RetellingPath,ReaderTraceLink[] Links);
internal sealed record OriginalReaderMap(int Version,string BookId,string[] ParagraphIds,string[] Warnings);

public static partial class Fb2Export
{
    private static readonly object Gate=new();
    private static readonly XNamespace Fb="http://www.gribuser.ru/xml/fictionbook/2.0",Xlink="http://www.w3.org/1999/xlink";
    private const int Version=4;
    internal static void AppendParagraph(XElement section,RetellingParagraph paragraph,string? id=null){
        XNamespace ns=section.Name.Namespace;
        var element=new XElement(ns+(paragraph.FormatKind=="verse"&&!paragraph.Heading?"v":"p"),paragraph.FormatKind=="thesis"?new XElement(ns+"strong",paragraph.Text):(object)paragraph.Text);
        if(paragraph.FormatKind=="thesis-heading"){
            if(section.Elements(ns+"subtitle").Any())section.Add(new XElement(ns+"empty-line"));
            element=new XElement(ns+"subtitle",new XElement(ns+"strong",paragraph.Text));
        }else if(paragraph.FormatKind=="thesis-support"){
            int boundary=paragraph.Text.IndexOf(". ",StringComparison.Ordinal);
            if(boundary>=0)element=new XElement(ns+"p",new XElement(ns+"strong",paragraph.Text[..(boundary+1)]),paragraph.Text[(boundary+1)..]);
        }
        if(id!=null)element.SetAttributeValue("id",id);
        if(paragraph.Heading){var title=section.Element(ns+"title");if(title==null)section.Add(new XElement(ns+"title",element));else title.Add(element);}
        else if(paragraph.FormatKind=="verse"){
            var poem=section.Elements().LastOrDefault();if(poem?.Name!=ns+"poem"){poem=new XElement(ns+"poem",new XElement(ns+"stanza"));section.Add(poem);}
            poem.Element(ns+"stanza")!.Add(element);
        }else section.Add(element);
    }
    public static LibraryIndex ConvertLibrary(string root,LibraryIndex index,CancellationToken token=default){
        var warnings=index.Warnings.ToList();foreach(var variant in index.Variants.Where(v=>v.ResultFile.Length>0&&v.Characters>0)){
            token.ThrowIfCancellationRequested();try{var package=Ensure(root,variant);warnings.AddRange(package.Warnings.Select(w=>"FB2: "+w));}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or XmlException){warnings.Add("FB2: "+variant.Id+": "+e.Message);}
        }
        return index with{Warnings=warnings.Distinct().ToArray()};
    }
    private static XDocument Load(string path){using var stream=ResultStore.OpenRead(path);return Load(stream);}
    private static XDocument Load(Stream stream){using var reader=XmlReader.Create(stream,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=128*1024*1024});return XDocument.Load(reader,LoadOptions.PreserveWhitespace);}

    internal static byte[]? PortableOriginalWithCover(string original, string bookFolder)
    {
        var document = Load(original);
        if (BookCover.Embedded(document) != null) return null;
        string source = Path.Combine(bookFolder, "source.fb2");
        var cover = File.Exists(source) && !string.Equals(original, source, StringComparison.OrdinalIgnoreCase)
            ? BookCover.Embedded(Load(source)) : null;
        cover ??= BookCover.Read(bookFolder);
        return cover?.AddTo(document) == true
            ? System.Text.Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting)) : null;
    }
    private static bool Notes(XElement body)=>body.Attribute("name")?.Value.ToLowerInvariant() is "notes" or "comments" or "footnotes";
    private static string Normal(string value)=>Regex.Replace(value,@"\s+"," ").Trim();
    private static IEnumerable<XElement> Blocks(XElement element){
        if(element.Name.LocalName is "p" or "v" or "subtitle" or "text-author"||(element.Name.LocalName is "td" or "th"&&!element.Descendants().Any(e=>e.Name.LocalName is "p" or "v"))){if(Normal(element.Value).Length>0)yield return element;yield break;}
        foreach(var child in element.Elements())foreach(var block in Blocks(child))yield return block;
    }
    // Keep the imported FB2 (including images/notes) before its external path can disappear.
    public static void CaptureOriginal(string folder,BookDocument book){
        string path=Path.Combine(folder,"source.fb2");
        if(File.Exists(path))return;
        var converted = book.ConvertedFb2;
        if(converted == null && (!Path.GetExtension(book.Path).Equals(".fb2",StringComparison.OrdinalIgnoreCase)||!File.Exists(book.Path)))return;
        XDocument doc;
        if (converted != null)
        {
            using var stream = new MemoryStream(converted, writable: false);
            doc = Load(stream);
        }
        else doc = Load(book.Path);
        // Use the filename-derived title selected at import when the document has no title.
        if (converted != null && doc.Root is { } convertedRoot)
            convertedRoot.Element(convertedRoot.Name.Namespace + "description")?
                .Element(convertedRoot.Name.Namespace + "title-info")?
                .SetElementValue(convertedRoot.Name.Namespace + "book-title", book.Title);
        var root=doc.Root??throw new InvalidDataException("Пустой FB2.");var ns=root.Name.Namespace;
        var bodies=Fb2FrontMatter.Separate(root.Elements(ns+"body").Where(b=>!Notes(b)).ToArray(),root.Element(ns+"description")?.Element(ns+"title-info"),book.IncludesOpeningEpigraph);
        if(BookStructure.FromFb2(bodies.Bodies).Text!=book.Text)throw new InvalidDataException("Исходный FB2 изменился после импорта; сохранённый текст не заменён.");
        ResultStore.Text(path,doc.ToString(SaveOptions.DisableFormatting));
    }
    private static readonly object CoverGate = new();

    public static ReaderPackage Ensure(string root, LibraryVariant variant, RetellingResult? saved = null)
    {
        var package = EnsureText(root,variant,saved);
        string bookFolder = LibraryCatalog.Resolve(root,Path.Combine("books",variant.BookId));
        var cover = BookCover.Read(bookFolder);
        if (cover == null) return package;
        lock (CoverGate)
        {
            string output = Path.ChangeExtension(package.RetellingPath,"with-cover.fb2");
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) >= File.GetLastWriteTimeUtc(package.RetellingPath) &&
                File.GetLastWriteTimeUtc(output) >= File.GetLastWriteTimeUtc(BookCover.FileIn(bookFolder)))
                return package with { RetellingPath = output };
            var doc = Load(package.RetellingPath);
            if (!cover.AddTo(doc)) return package;
            ResultStore.Text(output,doc.ToString(SaveOptions.DisableFormatting));
            return package with { RetellingPath = output };
        }
    }

    private static ReaderPackage EnsureText(string root,LibraryVariant variant,RetellingResult? saved){
        if(!Regex.IsMatch(variant.BookId,"^[a-f0-9]{64}$")||!Regex.IsMatch(variant.Id,"^[a-f0-9]{64}$"))throw new InvalidDataException("Неверный идентификатор книги или пересказа.");
        if (variant.Method == ReaderEditions.Method) return ReaderEditions.Open(root,variant);
        if(LibraryCatalog.IsThesisAttempt(variant))return LibraryCatalog.OpenThesisAttempt(root,variant);
        if(variant.Mode==Nonfiction.Mode)return NonfictionExport.Ensure(root,variant,saved);
        lock(Gate){
            string bookFolder=LibraryCatalog.Resolve(root,Path.Combine("books",variant.BookId)),folder=Path.Combine(bookFolder,"reader",variant.Id);
            string original=Path.Combine(bookFolder,"reader","original.fb2"),retelling=Path.Combine(folder,"retelling.fb2"),manifest=Path.Combine(folder,"links.json"),stamp=Path.Combine(folder,"export.json");
            string identity=variant.SnapshotFile.Length>0?variant.SnapshotFile:ResultStore.Hash(JsonSerializer.Serialize(saved??LibraryCatalog.OpenResult(root,variant)));
            if (variant.Mode == ThesisEdition.Mode) identity += "|thesis-layout-1";
            if(File.Exists(stamp)&&File.Exists(original)&&File.Exists(retelling)&&File.Exists(manifest))try{
                using var old=JsonDocument.Parse(ResultStore.ReadText(stamp));if(old.RootElement.GetProperty("Version").GetInt32()==Version&&old.RootElement.GetProperty("Identity").GetString()==identity)
                    return new(original,retelling,manifest,old.RootElement.GetProperty("Warnings").Deserialize<string[]>()??[]);
            }catch(Exception e)when(e is IOException or JsonException or KeyNotFoundException or InvalidOperationException){AppLog.Write("fb2.stamp.invalid",error:e);}
            var book=ResultStore.Read<BookDocument>(Path.Combine(bookFolder,"book.json"));var result=saved??LibraryCatalog.OpenResult(root,variant);
            if(ResultStore.BookId(book)!=variant.BookId||result.BookId!=variant.BookId)throw new InvalidDataException("Пересказ и оригинал относятся к разным книгам.");
            var map=PrepareOriginal(bookFolder,book);var paragraphs=BookStructure.For(book).Paragraphs;var originalDoc=Load(original);var ns=originalDoc.Root!.Name.Namespace;
            var info=originalDoc.Root.Element(ns+"description")?.Element(ns+"title-info");
            var coverIds=info?.Element(ns+"coverpage")?.Elements(ns+"image").Select(i=>(string?)i.Attribute(Xlink+"href")).Where(s=>s?.StartsWith('#')==true).Select(s=>s![1..]).ToArray()??[];
            var cover=originalDoc.Root.Elements(ns+"binary").Where(b=>coverIds.Contains((string?)b.Attribute("id"))).Select(b=>new XElement(b)).ToArray();
            var warnings=map.Warnings.ToList();if(VolumeApproval.Note(result) is {Length:>0} volumeNote)warnings.Add(volumeNote);if(coverIds.Length>cover.Length)warnings.Add("В оригинале отсутствуют данные обложки.");
            bool quickAbout = result.Mode == QuickAbout.Mode;
            bool quickWithoutLinks = quickAbout && QuickAbout.HasSectionHeadings(result);
            if(quickAbout)warnings.Add(QuickAbout.ResultScope(result));
            var genres=info?.Elements(ns+"genre").Select(e=>new XElement(Fb+"genre",e.Value)).ToArray()??[];
            var titleInfo=new XElement(Fb+"title-info",genres.Length>0?genres:[new XElement(Fb+"genre","other")]);
            var authors=info?.Elements(ns+"author").ToArray()??[];
            if(authors.Length>0)foreach(var author in authors)titleInfo.Add(new XElement(author));else titleInfo.Add(new XElement(Fb+"author",new XElement(Fb+"nickname",book.Author.Length>0?book.Author:"Не указан")));
            string title=book.Title+" — "+RetellingProtocol.Label(result.Mode);
            if(result.Mode==ThesisEdition.Mode&&variant.Stages.FirstOrDefault(stage=>stage.Key=="writing") is {} writer)
                title+=" ("+writer.Model+")";
            titleInfo.Add(new XElement(Fb+"book-title",title),
                new XElement(Fb+"annotation",new XElement(Fb+"p",quickAbout?QuickAbout.ResultScope(result):
                    "Пересказ оригинальной книги. "+LibraryCatalog.MethodLabel(variant.Method)+". Состояние: "+variant.Status+". "+VolumeApproval.Note(result))));
            if(cover.Length>0)titleInfo.Add(new XElement(Fb+"coverpage",cover.Select(b=>new XElement(Fb+"image",new XAttribute(Xlink+"href","#"+(string)b.Attribute("id")!)))));
            titleInfo.Add(new XElement(Fb+"lang",info?.Element(ns+"lang")?.Value??"ru"));
            var description=new XElement(Fb+"description",titleInfo,new XElement(Fb+"document-info",new XElement(Fb+"author",new XElement(Fb+"nickname","BookAbout")),new XElement(Fb+"program-used","BookAbout"),new XElement(Fb+"date",new XAttribute("value",DateTime.UtcNow.ToString("yyyy-MM-dd")),DateTime.UtcNow.ToString("yyyy-MM-dd")),new XElement(Fb+"id",variant.Id),new XElement(Fb+"version","1.0")));
            // Build evidence indices once; large retellings may contain thousands of citations.
            var references=result.References.ToDictionary(r=>r.Id);var citations=result.Citations.ToDictionary(c=>$"s:{c.SentenceNumber}:{c.Start}:{c.End}");
            IEnumerable<KinshipCitation> Evidence(string[] ids){var seen=new HashSet<string>();var pending=new Stack<string>(ids);while(pending.TryPop(out var id)){if(!seen.Add(id))continue;if(citations.TryGetValue(id,out var citation))yield return citation;else if(references.TryGetValue(id,out var reference))foreach(string sourceId in reference.Sources)pending.Push(sourceId);}}
            IEnumerable<string> SourceIds(KinshipCitation citation){
                if(citation.BookId!=variant.BookId||citation.Start<0||citation.End>book.Text.Length||citation.End<=citation.Start)yield break;
                // Literary review evidence spans several paragraphs; offsets are authoritative.
                int low=0,high=paragraphs.Length;while(low<high){int mid=(low+high)/2;if(paragraphs[mid].End<=citation.Start)low=mid+1;else high=mid;}
                for(int i=low;i<paragraphs.Length&&paragraphs[i].Start<citation.End;i++)yield return map.ParagraphIds[i];
            }
            var body=new XElement(Fb+"body");var links=new List<ReaderTraceLink>();int number=0,unmapped=0;
            foreach(var part in result.Parts){var section=new XElement(Fb+"section",new XAttribute("id","part-"+(body.Elements().Count()+1)));
                if(!string.IsNullOrWhiteSpace(part.Title))section.Add(new XElement(Fb+"title",new XElement(Fb+"p",part.Title)));
                var layout = result.Mode == ThesisEdition.Mode ? ReaderThesisLayout.Legacy(part.Paragraphs)
                    : part.Paragraphs.Select(p => (Paragraph: p, Role: (string?)null, StartsGroup: false));
                foreach (var (paragraph, role, startsGroup) in layout)
                {
                    string id = "retelling-" + (++number).ToString("D6");
                    var text = quickWithoutLinks && paragraph.Heading ? paragraph with { Heading = false, FormatKind = "thesis-heading" }
                        : role == "thesis" ? paragraph with { FormatKind = "thesis" } : paragraph;
                    AppendParagraph(section, text, id);
                    var sources = Evidence(paragraph.Sources).OrderBy(c => c.Start).SelectMany(SourceIds).Distinct().ToArray();
                    if (!quickWithoutLinks && sources.Length == 0) unmapped++;
                    links.Add(new(id, sources) { Role = role, StartsGroup = startsGroup });
                }
                if(section.Descendants().Any(e=>e.Name==Fb+"p"||e.Name==Fb+"v"))body.Add(section);
            }
            if(number==0)throw new InvalidDataException("Пересказ пока не содержит текста.");
            if(unmapped>0)warnings.Add($"Абзацев без подтверждённой связи с оригиналом: {unmapped}. Ближайшая связь отмечается как приблизительная.");
            var output=new XDocument(new XElement(Fb+"FictionBook",new XAttribute(XNamespace.Xmlns+"l",Xlink),description,body,cover));
            ResultStore.Text(retelling,output.ToString(SaveOptions.DisableFormatting));
            ResultStore.Write(manifest,new ReaderTraceManifest(3,variant.BookId,0,int.TryParse(result.Mode,out var percent)?percent:0,original,retelling,links.ToArray()));
            ResultStore.Write(stamp,new{Version,Identity=identity,Warnings=warnings.ToArray()});
            return new(original,retelling,manifest,warnings.ToArray());
        }
    }
    internal static OriginalReaderMap PrepareOriginal(string folder,BookDocument book){
        string target=Path.Combine(folder,"reader","original.fb2"),mapPath=Path.Combine(folder,"reader","original-map.json");
        if(File.Exists(target)&&File.Exists(mapPath)){var saved=ResultStore.Read<OriginalReaderMap>(mapPath);if(saved.Version==Version&&saved.BookId==ResultStore.BookId(book))return saved;}
        var warnings=new List<string>();string source=Path.Combine(folder,"source.fb2");
        if(!File.Exists(source))try{CaptureOriginal(folder,book);}catch(Exception e)when(e is IOException or InvalidDataException or XmlException){warnings.Add(e.Message);}
        XDocument doc;XElement[] blocks;
        var structure=BookStructure.For(book);
        if(File.Exists(source)){
            doc=Load(source);var ns=doc.Root!.Name.Namespace;var used=doc.Descendants().Attributes("id").Select(a=>a.Value).ToHashSet(StringComparer.Ordinal);
            int n=0;foreach(var element in doc.Root.Elements(ns+"body").Where(b=>!Notes(b)).SelectMany(Blocks))if(element.Attribute("id")==null){string id;do{id="bookabout-source-"+(++n).ToString("D6");}while(!used.Add(id));element.SetAttributeValue("id",id);}
            var separated=Fb2FrontMatter.Separate(doc.Root.Elements(ns+"body").Where(b=>!Notes(b)).ToArray(),doc.Root.Element(ns+"description")?.Element(ns+"title-info"),book.IncludesOpeningEpigraph);
            blocks=separated.Bodies.SelectMany(Blocks).ToArray();
            if(blocks.Length!=structure.Paragraphs.Length||blocks.Where((e,i)=>Normal(e.Value)!=Normal(book.Text[structure.Paragraphs[i].Start..structure.Paragraphs[i].End])).Any())throw new InvalidDataException("Разметка оригинального FB2 не соответствует сохранённой книге.");
        }else{
            if(Path.GetExtension(book.Path).Equals(".fb2",StringComparison.OrdinalIgnoreCase))warnings.Add("Исходный FB2 недоступен: оригинал восстановлен из сохранённого текста; обложку восстановить невозможно.");
            var body=new XElement(Fb+"body");var section=new XElement(Fb+"section");body.Add(section);var list=new List<XElement>();
            var formats=(book.Formatting??[]).ToDictionary(p=>p.Start);
            for(int i=0;i<structure.Paragraphs.Length;i++){
                var p=structure.Paragraphs[i];var element=new XElement(Fb+"p",new XAttribute("id","bookabout-source-"+(i+1).ToString("D6")));
                string text=book.Text[p.Start..p.End].TrimEnd('\r','\n');
                if(formats.TryGetValue(p.Start,out var format)&&format.Runs.Length>0){foreach(var run in format.Runs){if(run.Start>=text.Length)continue;XNode node=new XText(text.Substring(run.Start,Math.Min(run.Length,text.Length-run.Start)));foreach(var (flag,tag) in new[]{(BookTextStyle.Bold,"strong"),(BookTextStyle.Italic,"emphasis"),(BookTextStyle.Strike,"strikethrough"),(BookTextStyle.Superscript,"sup"),(BookTextStyle.Subscript,"sub"),(BookTextStyle.Code,"code")})if(run.Style.HasFlag(flag))node=new XElement(Fb+tag,node);element.Add(node);}}
                else element.Add(text);
                if(p.Heading){if(section.Elements().Any()){section=new XElement(Fb+"section");body.Add(section);}section.Add(new XElement(Fb+"title",element));}else section.Add(element);list.Add(element);
            }
            blocks=list.ToArray();doc=new(new XElement(Fb+"FictionBook",new XElement(Fb+"description",new XElement(Fb+"title-info",new XElement(Fb+"genre","other"),new XElement(Fb+"author",new XElement(Fb+"nickname",book.Author.Length>0?book.Author:"Не указан")),new XElement(Fb+"book-title",book.Title),new XElement(Fb+"lang","ru")),new XElement(Fb+"document-info",new XElement(Fb+"author",new XElement(Fb+"nickname","BookAbout")),new XElement(Fb+"date",DateTime.UtcNow.ToString("yyyy-MM-dd")),new XElement(Fb+"id",ResultStore.BookId(book)),new XElement(Fb+"version","1.0"))),body));
        }
        var map=new OriginalReaderMap(Version,ResultStore.BookId(book),blocks.Select(b=>(string)b.Attribute("id")!).ToArray(),warnings.ToArray());
        ResultStore.Text(target,doc.ToString(SaveOptions.DisableFormatting));ResultStore.Write(mapPath,map);return map;
    }
    public static string EnsureOriginal(string root,LibraryBook entry){lock(Gate){string folder=LibraryCatalog.Resolve(root,entry.Folder);PrepareOriginal(folder,ResultStore.Read<BookDocument>(Path.Combine(folder,"book.json")));return Path.Combine(folder,"reader","original.fb2");}}
}
