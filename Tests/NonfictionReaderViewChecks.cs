// Открывает представление научпопа и проверяет переходы между текстом и доказательствами. Выбранному
// элементу должен соответствовать его источник.

using BookForm;
using System.Reflection;

static class NonfictionReaderViewChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("nonfiction_short_and_full_views_navigate_back_to_exact_source",async()=>{
            string text=string.Join("\n",Enumerable.Range(1,24).Select(i=>
                $"В наборе {{А\\Б}} измерение номер {i} сохраняет значение {42+i} в шкале 📚 с точностью до одного деления."));
            var book=new BookDocument("offline-ui.txt","Шкалы измерений","Проверка",text,"");
            var result=await NonfictionPipeline.RunLocal(Path.Combine(root,"short-reader"),book,null,NonfictionLocalModel.SourceIdentity,default);
            var document=result.Nonfiction!;
            var renderer=new NonfictionRenderer(document);
            var route=NonfictionReadingRoute.Blocks(document).ToArray();
            var shortIds=route.SelectMany(b=>renderer.Paragraph(b).Sources).ToHashSet();
            var omitted=document.Sources.First(s=>!shortIds.Contains(s.Id)&&document.Claims.Any(c=>c.Evidence.Contains(s.Id)));
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>{
                try {
                    using var reader=new NonfictionReaderForm(book,document);
                    reader.ShowInTaskbar=false;reader.Opacity=0;reader.Show();Application.DoEvents();
                    T Field<T>(string name)=>(T)typeof(NonfictionReaderForm).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(reader)!;
                    var tabs=Field<TabControl>("tabs");
                    var compact=Field<RichTextBox>("shortReading");
                    assert(tabs.SelectedTab?.Text=="Короткое чтение","Short reading did not open first");
                    var paragraph=renderer.Paragraph(route.Last());
                    _=compact.Handle;
                    int start=compact.Text.IndexOf(paragraph.Text,StringComparison.Ordinal);
                    assert(start>=0,"Unicode, braces or paragraph spacing changed the text");
                    compact.Select(start+2,1);Application.DoEvents();
                    assert(paragraph.Sources.Contains(reader.SelectedSourceId),"Short passage selected unrelated evidence");
                    reader.NavigateFromSource(omitted.Id);
                    assert(tabs.SelectedTab?.Text=="Связное изложение"&&reader.SelectedOriginal==omitted.Text,$"Full passage or exact original inaccessible: {tabs.SelectedTab?.Text}, {System.Text.Json.JsonSerializer.Serialize(reader.SelectedOriginal)} vs {System.Text.Json.JsonSerializer.Serialize(omitted.Text)}");
                    done.SetResult();
                } catch(Exception ex){done.SetException(ex);}
            });
            thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task;
        });
    }
}
