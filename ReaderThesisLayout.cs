// Определяет порядок тезисов и дополнительного материала в ридере. Размещение относительно тезиса
// важно для понятной связи с поясняющим фрагментом.

namespace BookForm;

internal static class ReaderThesisLayout
{
    internal static int Rank(string role) => role switch
    {
        "transition" or "definition" or "context" => 0,
        "thesis" => 1,
        "example" => 3,
        "evidence" or "explanation" or "mechanism" => 4,
        "objection" or "answer" => 5,
        "condition" or "caveat" => 6,
        _ => 4
    };
    internal static bool BeforeThesis(string role) => Rank(role) < Rank("thesis");
    internal static IEnumerable<(NonfictionBlock Block,string Group)> Blocks(NonfictionPassage passage)
    {
        var blocks=passage.Blocks;
        var theses=blocks.Where(b=>b.Kind=="thesis").Select(b=>b.Claims[0]).ToArray();
        string Group(int i)
        {
            if(blocks[i].Claims.FirstOrDefault() is {} claim)return claim;
            var previous=blocks.Take(i).LastOrDefault(b=>b.Kind=="thesis")?.Claims[0];
            var next=blocks.Skip(i+1).FirstOrDefault(b=>b.Kind=="thesis")?.Claims[0];
            return (BeforeThesis(blocks[i].DetailRole??blocks[i].Kind)?next??previous:previous??next)??passage.Id;
        }
        var rows=blocks.Select((b,i)=>(Block:b,Group:Group(i))).ToArray();
        foreach(var group in rows.GroupBy(r=>r.Group).OrderBy(g=>Array.IndexOf(theses,g.Key)))
            foreach(var row in group.OrderBy(r=>Rank(r.Block.DetailRole??r.Block.Kind)))yield return row;
    }
    internal static NonfictionDocument Arrange(NonfictionDocument document)
    {
        var arranged=document with {Passages=document.Passages.Select(p=>p with {Blocks=Blocks(p).Select(r=>r.Block).ToArray()}).ToArray()};
        return arranged with {VerificationHash=Nonfiction.Stamp(arranged)};
    }

    internal static IEnumerable<(RetellingParagraph Paragraph, string? Role, bool StartsGroup)> Legacy(
        RetellingParagraph[] paragraphs)
    {
        var group = new List<(RetellingParagraph Paragraph, string Role)>();
        bool start = false;
        foreach (var paragraph in paragraphs)
        {
            string role = paragraph.FormatKind == "thesis-heading" ? "thesis" : Role(paragraph.Text);
            if (role == "thesis" && group.Count > 0)
            {
                foreach (var item in Ordered()) yield return item;
                group.Clear();
                start = true;
            }
            group.Add((paragraph, role));
        }
        foreach (var item in Ordered()) yield return item;

        IEnumerable<(RetellingParagraph, string?, bool)> Ordered()
        {
            foreach (var item in group.OrderBy(item => Rank(item.Role)))
            {
                yield return (item.Paragraph, item.Role, start);
                start = false;
            }
        }

        static string Role(string text) =>
            text.StartsWith("Подводка. ", StringComparison.Ordinal) ? "transition" :
            text.StartsWith("Пример. ", StringComparison.Ordinal) ? "example" :
            text.StartsWith("Оговорка. ", StringComparison.Ordinal) ? "caveat" : "evidence";
    }
}
