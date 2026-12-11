// Распознаёт задачи, содержащие только заголовки книги. Сохранение структуры без генерации требует
// точного совпадения диапазона с заголовком.

namespace BookForm;

internal static class StructuralRetelling
{
    // Structural labels are source metadata, not prose to summarize. Never apply this
    // path to a fragment with narrative obligations, mixed prose or a cut heading.
    internal static RetellingParagraph[]? Headings(BookDocument book,SelectionEdit task){
        if(task.Required.Length!=0||task.Slices.Length==0)return null;
        var paragraphs=BookStructure.For(book).Paragraphs;
        var result=new List<RetellingParagraph>();
        foreach(var slice in task.Slices){
            if(slice.Start<0||slice.End>book.Text.Length||slice.End<=slice.Start)return null;
            var rows=paragraphs.Where(p=>p.End>slice.Start&&p.Start<slice.End).OrderBy(p=>p.Start).ToArray();
            if(rows.Length==0||rows.Any(p=>!p.Heading||p.Start<slice.Start||p.End>slice.End))return null;
            int cursor=slice.Start;
            foreach(var row in rows){
                if(!string.IsNullOrWhiteSpace(book.Text[cursor..row.Start]))return null;
                string text=book.Text[row.Start..row.End].Trim();
                if(text.Length>0)result.Add(new(text,[slice.Id]){IntegrityChecked=true});
                cursor=row.End;
            }
            if(!string.IsNullOrWhiteSpace(book.Text[cursor..slice.End]))return null;
        }
        return result.Count>0?result.ToArray():null;
    }
}
