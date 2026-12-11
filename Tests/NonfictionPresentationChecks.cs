// Проверяет форму публикации научпопа для чтения. Тезис и подтверждающий его текст должны
// распознаваться после сборки редакции.

using BookForm;
using System.Text.Json;
using System.Xml.Linq;
using RetellsMello.Fb2Reader.TwoPages;

static class NonfictionPresentationChecks
{
    internal static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("nonfiction_literary_reader_preserves_images_formatting_and_hidden_links",async()=>
        {
            XNamespace ns="http://www.gribuser.ru/xml/fictionbook/2.0",link="http://www.w3.org/1999/xlink";
            using var bitmap=new System.Drawing.Bitmap(4,4);using var png=new MemoryStream();bitmap.Save(png,System.Drawing.Imaging.ImageFormat.Png);
            string path=Path.Combine(root,"illustrated.fb2");
            const string originalParagraph = "Давление измеряют в паскалях, а энергию — в джоулях, и эти единицы нужны для записи результатов наблюдений, сравнения измерений и описания физических величин в единой системе единиц.";
            var xml=new XDocument(new XElement(ns+"FictionBook",new XAttribute(XNamespace.Xmlns+"l",link),
                new XElement(ns+"description",new XElement(ns+"title-info",new XElement(ns+"book-title","Опыт"))),
                new XElement(ns+"body",new XElement(ns+"section",new XElement(ns+"title",new XElement(ns+"p","Давление")),
                    new XElement(ns+"p",new XElement(ns+"strong",originalParagraph)),
                    new XElement(ns+"image",new XAttribute(link+"href","#pic")))),
                new XElement(ns+"binary",new XAttribute("id","pic"),new XAttribute("content-type","image/png"),Convert.ToBase64String(png.ToArray()))));
            xml.Save(path);var book=BookReader.Read(path);string data=Path.Combine(root,"data");
            var writer=new NonfictionGraphChecks.SemanticFixture((prompt,input)=>
            {
                if(prompt==NonfictionPartAudit.DoubtPrompt)return new NonfictionPartAudit.DoubtReport([]);
                var fragment=input.TryGetProperty("fragment",out var nested)?nested:input;
                var rows=fragment.GetProperty("core").EnumerateArray().ToArray();
                int heading=rows.Single(r=>r.GetProperty("heading").GetBoolean()).GetProperty("id").GetInt32();
                int body=rows.Single(r=>!r.GetProperty("heading").GetBoolean()).GetProperty("id").GetInt32();
                return new NonfictionPartReading.Reading("Единица давления",
                    [new("По мнению автора, давление измеряют в паскалях.","definition","Автор","author","",[body]),
                     new("Энергию измеряют в джоулях.","definition","Автор","author","",[body])],
                    [new("transition","Как измерить давление?","Автор",[heading],1,"Подводка"),
                     new("example","Паскаль служит единицей давления.","Автор",[body],1,"Пример")],[]);
            });
            var prep=NonfictionGraphChecks.Preparation(writer) with {Literary=true,Writer=writer,WriterIdentity="fixture"};
            var original=await NonfictionGraphPipeline.RunAll(data,book,NonfictionGraphPipeline.Original,0,null,default,prep);
            assert(Nonfiction.Ready(original),"Semantic fixture is not ready.");
            int calls=0;
            Task<string> Generate(string model,string system,string input,int output,int attempts,string trace,CancellationToken ct)
            {
                calls++;var payload=JsonSerializer.Deserialize<JsonElement>(input);
                var rows=payload.GetProperty("blocks").EnumerateArray().Select(b=>new NonfictionLiteraryPass.Row(
                    b.GetProperty("id").GetString()!,b.GetProperty("text").GetString()!.Replace("По мнению автора, давление","Давление",StringComparison.Ordinal))).ToArray();
                return Task.FromResult(JsonSerializer.Serialize(new NonfictionLiteraryPass.Reply(rows),NonfictionGraphModels.Json));
            }
            var edited=await NonfictionLiteraryPass.Run(data,book,NonfictionGraphPipeline.Original,.2m,Generate,default,prep,original,null,null);
            assert(Nonfiction.Ready(edited)&&edited.Nonfiction!.LiteraryPolicy==NonfictionLiteraryPass.Policy&&
                !edited.Text.Contains("по мнению",StringComparison.OrdinalIgnoreCase)&&!edited.Text.Contains("Тезис")&&
                !edited.Text.Contains("[§")&&edited.Nonfiction.Passages.SelectMany(p=>p.Blocks).All(b=>
                    b.Sources.SequenceEqual(original.Nonfiction!.Passages.SelectMany(p=>p.Blocks).Single(old=>old.Id==b.Id).Sources)),
                "Literary edit lost links or retained detached/labelled text.");
            await NonfictionLiteraryPass.Run(data,book,NonfictionGraphPipeline.Original,.2m,Generate,default,prep,original,null,null);
            assert(calls==1,"Literary replay paid for the same passage again.");
            var catalog=LibraryCatalog.LoadIndex(data);var variant=catalog.Variants.First(v=>v.Mode==Nonfiction.Mode&&v.Status=="Готов");
            var package=Fb2Export.Ensure(data,variant,edited);
            var left=XDocument.Load(package.OriginalPath);var right=XDocument.Load(package.RetellingPath);
            assert(left.Descendants(ns+"image").Any()&&left.Descendants(ns+"binary").Single().Value==Convert.ToBase64String(png.ToArray())&&
                left.Descendants(ns+"strong").Any(),"Reader discarded the original image, binary or formatting.");
            assert(!right.Descendants(ns+"a").Any()&&!right.Root!.Value.Contains("Точные источники"),"Visible source references leaked into reading text.");
            var trace=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
            var ids=left.Descendants().Attributes("id").Select(a=>a.Value).ToHashSet();
            assert(trace.Links.All(l=>l.SourceIds.Length>0&&l.SourceIds.All(ids.Contains)),"Reader links no longer resolve.");
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread=new Thread(()=>
            {
                try
                {
                    using var rich=new RichTextBox{Width=600};BookRichText.Render(rich,book);
                    assert(rich.Rtf!.Contains("\\pict")&&rich.Text.Contains("Давление"),"Rich text window lost an illustration.");
                    var window=new MainWindow(false);
                    assert(window.OpenTracePackage(package.OriginalPath,package.RetellingPath,package.ManifestPath,false),window.LastOpenError??"Reader failed.");
                    int originalCharacters = "Давление".Length + originalParagraph.Length;
                    var originalCounts = (System.Windows.Controls.TextBlock)window.FindName("OriginalCounts");
                    var retellingCounts = (System.Windows.Controls.TextBlock)window.FindName("RetellingCounts");
                    assert(originalCounts.Text == $"{originalCharacters:N0} симв. · 27 слов · 2 абз." &&
                        retellingCounts.Text.EndsWith(" · 5 абз.", StringComparison.Ordinal) &&
                        ((System.Windows.Controls.Border)window.FindName("OriginalHeader")).Visibility == System.Windows.Visibility.Visible &&
                        ((System.Windows.Controls.Border)window.FindName("RetellingHeader")).Visibility == System.Windows.Visibility.Visible,
                        "Reading headers lost their separate totals or counted an illustration as text.");
                    var viewer=(System.Windows.Controls.FlowDocumentPageViewer)window.FindName("RightReader");
                    var doc=(System.Windows.Documents.FlowDocument)viewer.Document;
                    var ps=doc.Blocks.OfType<System.Windows.Documents.Paragraph>().ToArray();
                    string Text(System.Windows.Documents.Paragraph p)=>new System.Windows.Documents.TextRange(p.ContentStart,p.ContentEnd).Text;
                    var thesis=ps.Single(p=>Text(p).Contains("Давление измеряют"));
                    var lead=ps.Single(p=>Text(p).Contains("Как измерить"));
                    assert(((System.Windows.Media.SolidColorBrush)thesis.Foreground).Color==System.Windows.Media.Colors.Black&&
                        thesis.FontSize-lead.FontSize==2,"Thesis is not black and two points larger.");
                    var separator=ps.Single(p=>p.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().Any());
                    assert(separator.TextAlignment==System.Windows.TextAlignment.Center&&
                        separator.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().Single().Child is System.Windows.Controls.Border {Width:80,Height:1},
                        "Thesis blocks are not separated by a short centered line.");
                    assert(Array.IndexOf(ps,lead)<Array.IndexOf(ps,thesis),"Lead follows its thesis.");
                    assert(window.NavigateToAnchor(ReaderSide.Right,trace.Links.First(l=>l.Role=="thesis").ThesisId),"Sync anchor lost.");
                    assert(((System.Windows.Media.SolidColorBrush)thesis.Foreground).Color==System.Windows.Media.Colors.Black,"Sync changed thesis font color.");
                    var leftViewer=(System.Windows.Controls.FlowDocumentPageViewer)window.FindName("LeftReader");
                    var leftDocument=(System.Windows.Documents.FlowDocument)leftViewer.Document;
                    assert(leftDocument.Blocks.OfType<System.Windows.Documents.BlockUIContainer>().Any(),"Reader does not display original illustrations.");
                    var sourceParagraph=leftDocument.Blocks.OfType<System.Windows.Documents.Paragraph>().Single(p=>Text(p).Contains("а энергию"));
                    assert(((System.Windows.Media.SolidColorBrush)sourceParagraph.Background).Color==
                        ((System.Windows.Media.SolidColorBrush)thesis.Background).Color,"Source and thesis use different background highlights.");
                    window.Close();done.SetResult();
                }
                catch(Exception e){done.SetException(e);}
            });
            thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });
    }
}
