// Описывает модель данных научпопа и её связи с исходным материалом. Отпечаток набора нужен для
// восстановления результатов подходящей версии.

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BookForm;

public sealed record NonfictionSource(string Id,string Component,int Paragraph,int Sentence,int Start,int End,string Text,string Chapter,bool Heading,string Context)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool SourceTitle { get; init; }
}
public sealed partial record NonfictionClaim(string Id,string Text,string Kind,string Stance,string Conditions,string[] Concepts,string[] Evidence)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Voice { get; init; }
}
public sealed record NonfictionCoverage(string Source,string Role,string[] Claims,string Reason);
public sealed record NonfictionExtraction(NonfictionClaim[] Claims,NonfictionCoverage[] Coverage);
public sealed record NonfictionVerdict(string Id,string Verdict,string Reason);
public sealed record NonfictionExtractionAudit(NonfictionVerdict[] Claims,NonfictionVerdict[] Sources,string[] Issues);
// Every premise is required jointly. Independent arguments are separate records.
public sealed record NonfictionArgument(string Id,string[] Premises,string Conclusion,string Kind,string Reason,string Conditions,string[] Evidence)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }
}
public sealed record NonfictionArguments(NonfictionArgument[] Arguments);
public sealed record NonfictionArgumentAudit(NonfictionVerdict[] Arguments)
{
    public string[] Issues {get;init;}=[];
}
public sealed record NonfictionBlock(string Id,string Kind,string Text,string[] Claims,string[] Arguments,string[] Sources)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailRole { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Doubt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ClaimNote { get; init; }
}
public sealed record NonfictionDraft(NonfictionBlock[] Blocks);
public sealed record NonfictionWritingAudit(NonfictionVerdict[] Blocks,NonfictionVerdict[] Claims,NonfictionVerdict[] Arguments);
public sealed record NonfictionPassage(string Id,string Title,NonfictionBlock[] Blocks,NonfictionWritingAudit Audit)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Leads { get; init; }
}
public sealed record NonfictionDocument(string Policy,string BookId,string SourceHash,NonfictionSource[] Sources,NonfictionClaim[] Claims,
    NonfictionCoverage[] Coverage,NonfictionExtractionAudit[] ExtractionAudits,NonfictionArgument[] Arguments,
    NonfictionArgument[] RejectedArguments,NonfictionArgumentAudit[] ArgumentAudits,NonfictionPassage[] Passages,string[] Limitations,string VerificationHash)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LiteraryPolicy { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionEditorialSummary? Editorial { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InputsHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionGraphs? Graphs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionGraphRun? GraphRun { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonfictionPart[]? SemanticParts { get; init; }
}

public sealed record NonfictionEditorialSummary(int Packets,int AppliedEdits,int AppliedBridges,int ProposedRelations,int Discarded)
{
    public int SourceOnlyPackets { get;init; }
}

public static class NonfictionSourceIndex
{
    public static string Fingerprint(BookDocument book)=>SignificanceSession.Hash(new{TextIndex.Version,book.Text,book.Notes});
    public static (NonfictionSource[] Sources,string[] Limitations) Build(BookDocument book,string? savedOriginal=null)
    {
        var rows=new List<NonfictionSource>();var limits=new List<string>();var contexts=new Dictionary<int,string>();
        var titleStarts=new HashSet<(string,int)>();
        string path=savedOriginal!=null&&File.Exists(savedOriginal)?savedOriginal:book.Path;
        if(Path.GetExtension(path).Equals(".fb2",StringComparison.OrdinalIgnoreCase)&&File.Exists(path)){
            using var reader=System.Xml.XmlReader.Create(path,new(){DtdProcessing=System.Xml.DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=128*1024*1024});
            var xml=XDocument.Load(reader);var root=xml.Root!;var ns=root.Name.Namespace;
            bool Notes(XElement e)=>e.Attribute("name")?.Value.ToLowerInvariant() is "notes" or "comments" or "footnotes";
            var bodies=Fb2FrontMatter.Separate(root.Elements(ns+"body").Where(b=>!Notes(b)).ToArray(),root.Element(ns+"description")?.Element(ns+"title-info")).Bodies;
            // Images are outside text processing and do not prevent completion.
            var notes=root.Elements(ns+"body").Where(Notes).ToArray();
            var noteOffset=0;
            var noteTitles=new List<int>();
            var noteText=string.Join("\n\n",notes.Select(body=>{
                var lines=BookReader.TextBlocks(body).Select(e=>{
                    var value=Normal(e.Value);
                    if(e.Ancestors(ns+"title").Any())noteTitles.Add(noteOffset);
                    noteOffset+=value.Length+1;
                    return value;
                }).ToArray();
                noteOffset+=lines.Length==0?2:1;
                return string.Join("\n",lines);
            }));
            if(noteText==book.Notes)foreach(int start in noteTitles)titleStarts.Add(("notes",start));
            if(notes.SelectMany(b=>b.Descendants(ns+"table")).Any())limits.Add("В примечаниях есть таблицы: их структура требует отдельной проверки.");
            var blocks=bodies.SelectMany(Blocks).ToArray();var ps=TextIndex.For(book).Paragraphs;
            if(blocks.Length!=ps.Length||blocks.Where((b,i)=>i<ps.Length&&Normal(b.Value)!=Normal(book.Text[ps[i].Start..ps[i].End])).Any())
                limits.Add("Разметка исходного FB2 не совпадает с сохранённым текстом; связь таблиц со строками требует проверки.");
            else for(int i=0;i<blocks.Length;i++){
                if(blocks[i].Ancestors(ns+"title").Any())titleStarts.Add(("body",ps[i].Start));
                var table=blocks[i].Ancestors(ns+"table").FirstOrDefault();if(table==null)continue;
                var cell=blocks[i].AncestorsAndSelf().FirstOrDefault(e=>e.Name==ns+"td"||e.Name==ns+"th");
                var row=cell?.Parent;var tableRows=table.Elements(ns+"tr").ToArray();
                int ri=row==null?-1:Array.IndexOf(tableRows,row),ci=cell==null?-1:row!.Elements().ToList().IndexOf(cell);
                string headers=string.Join(" | ",tableRows.FirstOrDefault()?.Elements().Select(e=>Normal(e.Value))??[]);
                string current=string.Join(" | ",row?.Elements().Select(e=>Normal(e.Value))??[]);
                contexts[i+1]=$"Таблица. Строка {ri+1}, столбец {ci+1}. Первая строка (не обязательно заголовки): {headers}. Текущая строка: {current}.";
                if(table.Descendants().Attributes().Any(a=>a.Name.LocalName is "rowspan" or "colspan"&&a.Value!="1"))
                    limits.Add("Есть таблица с объединёнными ячейками: требуется проверка соответствия заголовков и значений.");
            }
        }else if(Path.GetExtension(book.Path).Equals(".fb2",StringComparison.OrdinalIgnoreCase))limits.Add("Исходный FB2 недоступен: структура таблиц не проверена.");
        Add(book,"body",contexts);
        if(!string.IsNullOrWhiteSpace(book.Notes))Add(new("notes.txt","Примечания",book.Author,book.Notes,""),"notes",new());
        return (rows.ToArray(),limits.Distinct().ToArray());
        void Add(BookDocument component,string name,Dictionary<int,string> context){
            var index=TextIndex.For(component);
            foreach(var s in index.Sentences){var p=index.Paragraphs[s.ParagraphNumber-1];
                // Long scientific sentences remain addressable through explicit subranges.
                int start=s.Start;
                while(start<s.End){int end=Math.Min(s.End,start+2400);if(end<s.End){int space=component.Text.LastIndexOf(' ',end-1,end-start);if(space>start)end=space+1;if(char.IsHighSurrogate(component.Text[end-1]))end--;}
                    rows.Add(new($"{name}:{start}:{end}",name,s.ParagraphNumber,s.Number,start,end,component.Text[start..end],p.Chapter,p.Heading,context.GetValueOrDefault(p.Number,""))
                        {SourceTitle=titleStarts.Contains((name,p.Start))});start=end;
                }
            }
        }
    }
    static string Normal(string s)=>Regex.Replace(s,@"\s+"," ").Trim();
    static IEnumerable<XElement> Blocks(XElement e){
        if(e.Name.LocalName is "p" or "v" or "subtitle" or "text-author"||(e.Name.LocalName is "td" or "th"&&!e.Descendants().Any(c=>c.Name.LocalName is "p" or "v"))){if(Normal(e.Value).Length>0)yield return e;yield break;}
        foreach(var c in e.Elements())foreach(var b in Blocks(c))yield return b;
    }
    public static void Validate(BookDocument book,IEnumerable<NonfictionSource> sources){
        var seen=new HashSet<string>();foreach(var s in sources){string text=s.Component switch{"body"=>book.Text,"notes"=>book.Notes,_=>throw new InvalidDataException("Неизвестный компонент оригинала.")};
            if(!seen.Add(s.Id)||s.Start<0||s.End<=s.Start||s.End>text.Length||text[s.Start..s.End]!=s.Text||s.Id!=$"{s.Component}:{s.Start}:{s.End}")throw new InvalidDataException("Повреждён адрес научпопа: "+s.Id);
        }
    }
}
