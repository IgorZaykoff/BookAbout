// Отображает исходный текст с оформлением абзацев в RichTextBox. Позиции, используемые навигацией и
// выделением, относятся к тому же документу.

using System.Text;
using System.Xml.Linq;

namespace BookForm;

// Display only. Images never enter model prompts or alter the immutable source offsets.
internal static class BookRichText
{
    internal static void Render(RichTextBox view,BookDocument book,bool notes=false)
    {
        var component=notes?new BookDocument("notes.txt","Примечания",book.Author,book.Notes,""):book;
        view.Rtf=BookFormatting.ToRtf(component,0,component.Text.Length);
        string path=book.Path;
        string saved=Path.Combine(ResultStore.DefaultRoot,"books",ResultStore.BookId(book),"source.fb2");
        if(File.Exists(saved))path=saved;
        if(!File.Exists(path)||!Path.GetExtension(path).Equals(".fb2",StringComparison.OrdinalIgnoreCase))return;
        using var reader=System.Xml.XmlReader.Create(path,new(){DtdProcessing=System.Xml.DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=128*1024*1024});
        var xml=XDocument.Load(reader);var root=xml.Root!;var ns=root.Name.Namespace;
        bool IsNotes(XElement b)=>(string?)b.Attribute("name") is "notes" or "comments" or "footnotes";
        var bodies=root.Elements(ns+"body").Where(b=>IsNotes(b)==notes).ToArray();
        var paragraphs=BookStructure.For(component).Paragraphs;
        var blocks=bodies.SelectMany(b=>b.Descendants().Where(e=>e.Name.LocalName is "p" or "v" or "subtitle" or "text-author" or "th" or "td")).ToArray();
        if(!bodies.Any(b=>b.Descendants(ns+"image").Any()) && (notes||!root.Descendants(ns+"coverpage").Any()))return;
        string displayed=view.Text;
        var ends=new List<int>();int seek=0;
        foreach(var p in paragraphs)
        {
            string text=component.Text[p.Start..p.End].TrimEnd('\r','\n');
            int at=displayed.IndexOf(text,seek,StringComparison.Ordinal);
            ends.Add(at<0?view.TextLength:at+text.Length);if(at>=0)seek=at+text.Length;
        }
        var images=bodies.SelectMany(b=>b.Descendants(ns+"image")).Select(image=>
        {
            int preceding=Array.FindLastIndex(blocks,b=>XNode.DocumentOrderComparer.Compare(b,image)<0);
            return (Image:image,At:preceding>=0&&preceding<ends.Count?ends[preceding]:0);
        }).ToList();
        if(!notes)images.InsertRange(0,root.Descendants(ns+"coverpage").Descendants(ns+"image").Select(e=>(e,0)));
        var binaries=root.Elements(ns+"binary").Where(b=>b.Attribute("id")!=null).ToDictionary(b=>(string)b.Attribute("id")!,b=>b.Value);
        foreach(var (image,at) in images.OrderByDescending(x=>x.At))
        {
            string? id=image.Attributes().FirstOrDefault(a=>a.Name.LocalName=="href")?.Value.TrimStart('#');
            if(id==null||!binaries.TryGetValue(id,out var encoded))continue;
            using var stream=new MemoryStream(Convert.FromBase64String(encoded));
            using var bitmap=System.Drawing.Image.FromStream(stream);
            using var png=new MemoryStream();bitmap.Save(png,System.Drawing.Imaging.ImageFormat.Png);
            int width=Math.Min(bitmap.Width,Math.Max(100,view.ClientSize.Width-40));
            int height=(int)Math.Round(bitmap.Height*(double)width/bitmap.Width);
            string pict=@"{\rtf1\ansi\pard\qc {\pict\pngblip\picwgoal"+(width*15)+@"\pichgoal"+(height*15)+" "+Convert.ToHexString(png.ToArray())+@"}\par}";
            view.Select(Math.Clamp(at,0,view.TextLength),0);view.SelectedRtf=pict;
        }
        view.Select(0,0);
    }
}
