// Экспортированные FB2 повторно открываются ридером. Проверяются обложка, стили, расположение тезисов
// и переходы к материалу исходной книги.

using BookForm;
using System.Reflection;
using System.Xml.Linq;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using RetellsMello.Fb2Reader.TwoPages;
using RetellsMello.Fb2Reader.OnePage;

static class Fb2ReaderChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        string data=Path.Combine(root,"reader-data");Directory.CreateDirectory(data);
        XNamespace fb="http://www.gribuser.ru/xml/fictionbook/2.0",link="http://www.w3.org/1999/xlink";
        const string cover="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jB1sAAAAASUVORK5CYII=";
        string source=Path.Combine(data,"original.fb2");
        var section=new XElement(fb+"section",new XElement(fb+"title",new XElement(fb+"p",new XAttribute("id","chapter"),"Глава первая")));
        for(int i=0;i<80;i++)section.Add(new XElement(fb+"p",new XAttribute("id","p"+i),new XElement(fb+"strong",i is 20 or 60?"Одинаковый абзац. ":$"Событие {i}. "),string.Concat(Enumerable.Repeat("Анна вышла к реке, увидела лодку и вспомнила вчерашний разговор. ",12))));
        section.Add(new XElement(fb+"table",new XElement(fb+"tr",new XElement(fb+"td",new XAttribute("id","cell"),"Строка таблицы"))));
        var xml=new XDocument(new XElement(fb+"FictionBook",new XAttribute(XNamespace.Xmlns+"l",link),new XElement(fb+"description",new XElement(fb+"title-info",new XElement(fb+"genre","prose"),new XElement(fb+"author",new XElement(fb+"nickname","Автор")),new XElement(fb+"book-title","Оригинал и пересказ"),new XElement(fb+"coverpage",new XElement(fb+"image",new XAttribute(link+"href","#cover"))),new XElement(fb+"lang","ru"))),new XElement(fb+"body",new XElement(fb+"title",new XElement(fb+"p",new XAttribute("id","body-title"),"Часть первая")),section),new XElement(fb+"body",new XAttribute("name","notes"),new XElement(fb+"section",new XAttribute("id","note"),new XElement(fb+"p","Сноска оригинала"))),new XElement(fb+"binary",new XAttribute("id","cover"),new XAttribute("content-type","image/png"),cover)));
        ResultStore.Text(source,xml.ToString());string originalHash=ResultStore.Hash(File.ReadAllText(source));
        var book=BookReader.Read(source);string folder=ResultStore.SaveBook(data,book),bookId=ResultStore.BookId(book);
        var index=TextIndex.For(book);int[] positions=[0,20,40,60,79];
        var citations=positions.Select((n,i)=>{string prefix=n is 20 or 60?"Одинаковый абзац.":$"Событие {n}.";var matches=index.Paragraphs.Where(p=>book.Text[p.Start..p.End].StartsWith(prefix)).ToArray();var p=n==60?matches.Last():matches.First();return new KinshipCitation(bookId,1,p.Number,i+1,1,p.Start,p.End,book.Text[p.Start..p.End]);}).ToArray();
        var paragraphs=citations.Select((c,i)=>new RetellingParagraph($"Пересказ события {positions[i]}. "+string.Concat(Enumerable.Repeat("Анна вспомнила разговор и приняла решение. ",24)),[$"s:{c.SentenceNumber}:{c.Start}:{c.End}"])).ToArray();
        int target=string.Join("\n\n",paragraphs.Select(p=>p.Text)).Length;
        var result=new RetellingResult(RetellingProtocol.Version,bookId,"fixture","25",book.Text.Length,target,1,1,true,[new("part","Пересказ первой главы",target,paragraphs,[],true){IntegrityVerified=true}],[],citations,[]){Integrity=new(true,true,paragraphs.Length,paragraphs.Length,[],[],[])};
        string run=Path.Combine(folder,"chunks","fixture","retelling","reader-check"),resultPath=Path.Combine(run,"25","result.json");
        LibraryVariant? variant=null;ReaderPackage? package=null;
        await test("reader_automatic_fb2_export_preserves_cover_markup_and_source",()=>{
            ResultStore.Write(Path.Combine(run,"run-info.json"),new{result.Version,result.Fingerprint,provider="fixture",model="no-network"});ResultStore.Write(resultPath,result);
            var library=LibraryCatalog.LoadIndex(data);variant=library.Variants.Single(v=>v.ResultFile==Path.GetRelativePath(data,resultPath));
            string exported=Path.Combine(folder,"reader",variant.Id,"retelling.fb2");assert(File.Exists(exported),"Publication did not automatically export FB2");
            package=Fb2Export.Ensure(data,variant);var output=XDocument.Load(package.RetellingPath);var orig=XDocument.Load(package.OriginalPath);
            assert(output.Descendants(fb+"binary").Single().Value==cover,"Original cover changed");
            assert(output.Descendants(fb+"body").Single().Descendants(fb+"p").Where(p=>p.Attribute("id")!=null).Select(p=>p.Value).SequenceEqual(paragraphs.Select(p=>p.Text)),"Retelling text changed");
            assert(orig.Descendants(fb+"strong").Count()==80&&orig.Descendants(fb+"body").Any(b=>(string?)b.Attribute("name")=="notes"),"Original markup or notes lost");
            assert(ResultStore.Hash(File.ReadAllText(source))==originalHash,"Source file modified");
            var manifest=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);assert(manifest.Links[1].SourceIds.Single()=="p20"&&manifest.Links[3].SourceIds.Single()=="p60","Repeated text linked to wrong occurrence");
            File.Delete(source);assert(File.Exists(Path.Combine(folder,"source.fb2")),"Imported FB2 not retained");return Task.CompletedTask;
        });
        await test("reader_thesis_layout_places_linked_lead_before_title_and_uses_flat_background", async () =>
        {
            var rows = new[]
            {
                paragraphs[0] with { Text = "Первый тезис.", FormatKind = "thesis-heading" },
                paragraphs[1] with { Text = "Аргумент. Объяснение.", FormatKind = "thesis-support" },
                paragraphs[2] with { Text = "Подводка. Постановка вопроса.", FormatKind = "thesis-support" },
                paragraphs[3] with { Text = "Пример. Иллюстрация.", FormatKind = "thesis-support" },
                paragraphs[4] with { Text = "Второй тезис.", FormatKind = "thesis-heading" }
            };
            var edition = result with { Mode = ThesisEdition.Mode, Parts = [result.Parts[0] with { Paragraphs = rows }] };
            var entry = variant! with { Id = ResultStore.Hash("thesis-layout"), Mode = ThesisEdition.Mode, SnapshotFile = "" };
            var files = Fb2Export.Ensure(data, entry, edition);
            var anchors = ResultStore.Read<ReaderTraceManifest>(files.ManifestPath).Links;
            assert(anchors.Select(a => a.Role).SequenceEqual(["transition", "thesis", "example", "evidence", "thesis"]) &&
                anchors.Select(a => a.SourceIds.Single()).SequenceEqual(["p40", "p0", "p60", "p20", "p79"]) &&
                anchors[^1].StartsGroup, "The layout detached a source or omitted the separation between theses.");

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var view = new MainWindow();
                    assert(view.OpenTracePackage(files.OriginalPath, files.RetellingPath, files.ManifestPath, false),
                        view.LastOpenError ?? "Reader could not open thesis edition.");
                    var right = (System.Windows.Controls.FlowDocumentPageViewer)view.FindName("RightReader");
                    var document = (System.Windows.Documents.FlowDocument)right.Document;
                    var ps = document.Blocks.OfType<System.Windows.Documents.Paragraph>().ToArray();
                    var lead = ps.Single(p => new System.Windows.Documents.TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Постановка вопроса."));
                    var title = ps.Single(p => new System.Windows.Documents.TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Первый тезис."));
                    var second = ps.Single(p => new System.Windows.Documents.TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Второй тезис."));
                    assert(title.FontSize - lead.FontSize == 2 && lead.Foreground.ToString() != title.Foreground.ToString() &&
                        lead.KeepWithNext && second.Margin.Top > title.Margin.Top &&
                        ((System.Windows.Controls.Image)view.FindName("PageTexture")).Visibility == System.Windows.Visibility.Collapsed,
                        "Lead typography, spacing, or solid background was lost.");
                    view.NavigateToAnchor(ReaderSide.Right, anchors[0].ThesisId);
                    assert(view.LastSynchronizationTarget == "p40", "Lead click would jump to the thesis source instead of its own.");
                    view.Close();
                    done.SetResult();
                }
                catch (Exception e) { done.SetException(e); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });
        await test("reader_multi_paragraph_review_evidence",()=>{
            var start=citations[1];var end=citations[2];var span=start with{End=end.End,Quote=book.Text[start.Start..end.End],Kind="literary"};
            var multi=result with{Citations=[span],Parts=[new("p","",500,[new("Обзор нескольких абзацев",[$"s:{span.SentenceNumber}:{span.Start}:{span.End}"])],[],true)]};
            var entry=variant! with{Id=ResultStore.Hash("range-review"),SnapshotFile=""};var exported=Fb2Export.Ensure(data,entry,multi);var linked=ResultStore.Read<ReaderTraceManifest>(exported.ManifestPath).Links.Single().SourceIds;
            assert(linked.Length==21&&linked.First()=="p20"&&linked.Last()=="p40","Evidence range collapsed or discarded");return Task.CompletedTask;
        });
        await test("book_export_combines_selected_results_and_linked_original_contents", () => {
            LibraryVariant SaveVariant(RetellingResult value)
            {
                string path = Path.Combine(data, "fixture-" + value.Mode + ".json");
                ResultStore.Write(path, value);
                return variant! with {
                    Id = ResultStore.Hash(value.Mode), Mode = value.Mode, Characters = value.Text.Length,
                    ResultFile = Path.GetRelativePath(data, path), SnapshotFile = ""
                };
            }
            var about = SaveVariant(result with {
                Mode = "about", Version = LiteraryAbout.Version, IntegrityPolicy = LiteraryAbout.IntegrityPolicy,
                Parts = [result.Parts[0] with { Paragraphs = [new("Рассказ о книге.", [])] }]
            });
            var longResult = SaveVariant(result with { Mode = "75", Parts = [..result.Parts, ..result.Parts], Target = target * 2 + 2, Completed = 2, Total = 2 });
            var entry = LibraryCatalog.LoadIndex(data).Books.Single(b => b.Id == bookId);
            string outputFolder = Path.Combine(root, "book-export");
            string exported = Fb2Export.ExportBook(data, entry, [longResult, variant!, about], outputFolder);
            var output = XDocument.Load(exported);
            var body = output.Root!.Elements(fb + "body").First();
            var sections = body.Elements(fb + "section").ToArray();
            assert(sections.Select(s => s.Element(fb + "title")!.Value).SequenceEqual(
                ["Оглавление", RetellingProtocol.Label("about"), "Пересказ — 25% оригинала", "Пересказ — 75% оригинала", "Оригинал"]),
                "Export lost the requested order");
            var contents = sections[0].Descendants(fb + "a").ToArray();
            var anchors = output.Descendants().Attributes("id").Select(a => a.Value).ToArray();
            assert(contents.Select(a => a.Value).SequenceEqual(
                [RetellingProtocol.Label("about"), "Пересказ — 25% оригинала", "Пересказ — 75% оригинала", "Оригинал", "Часть первая", "Глава первая"])
                && contents.All(a => anchors.Contains(((string)a.Attribute(link + "href")!)[1..]))
                && anchors.Distinct().Count() == anchors.Length, "Contents lost headings or unique anchors");
            var original = sections[^1];
            assert(original.Descendants(fb + "strong").Count() == 80 && original.Descendants(fb + "table").Any()
                && output.Descendants(fb + "binary").Single().Value == cover
                && output.Root.Elements(fb + "body").Any(b => (string?)b.Attribute("name") == "notes"),
                "Export lost cover, original formatting or notes");
            assert(Fb2Parser.Parse(exported).Chapters.Any(c => c.Title == "Глава первая"), "Export could not be opened by the reader");
            string onlyOriginal = Fb2Export.ExportBook(data, entry, [], outputFolder);
            assert(onlyOriginal != exported && XDocument.Load(onlyOriginal).Root!.Elements(fb + "body").First().Elements(fb + "section").Count() == 2
                && XDocument.Load(exported).Root!.Elements(fb + "body").First().Elements(fb + "section").Count() == 5,
                "Unselected results were included or existing export was overwritten");
            return Task.CompletedTask;
        });
        await test("reader_library_open_and_bidirectional_navigation",async()=>{
            assert(package!=null&&variant!=null,"Export prerequisite failed");var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? prior=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);
            var thread=new Thread(()=>{
                using var form=new BookSettingsForm(false);form.ShowInTaskbar=false;form.Location=new(-20000,-20000);form.StartPosition=FormStartPosition.Manual;
                form.Shown+=async(_,_)=>{try{
                    await form.RefreshLibraryAsync();
                    var flags=BindingFlags.Instance|BindingFlags.NonPublic;
                    T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,flags)!.GetValue(form)!;
                    var books=Field<DataGridView>("libraryBooks");books.CurrentCell=books.Rows.Cast<DataGridViewRow>().Single(r=>(r.Tag as LibraryBook)?.Id==bookId).Cells[0];
                    var variants=Field<DataGridView>("libraryVariants");variants.CurrentCell=variants.Rows.Cast<DataGridViewRow>().Single(r=>(r.Tag as LibraryVariant)?.Id==variant!.Id).Cells[0];
                    // Same handler used by the variant double click and Read button.
                    await (Task)typeof(BookSettingsForm).GetMethod("OpenLibraryTextAsync",flags)!.Invoke(form,null)!;
                    var windows=Field<List<MainWindow>>("readerWindows");assert(windows.Count==1,"Library did not open reader: "+Field<Label>("libraryStatus").Text);
                    var view=windows.Single();view.Left=0;view.Top=0;view.Width=1400;view.Height=950;Pump();
                    assert(view.LastOpenError==null,"Reader failed: "+view.LastOpenError);
                    assert(view.NavigateToAnchor(ReaderSide.Right,"retelling-000004"),"Right anchor missing");Pump();
                    assert(view.LastSynchronizationTarget=="p60"&&view.CurrentPage(ReaderSide.Left)>1,"Retelling did not navigate to exact original occurrence: "+view.LastSynchronizationTarget);
                    assert(view.NavigateToAnchor(ReaderSide.Left,"p20"),"Left anchor missing");Pump();assert(view.LastSynchronizationTarget=="retelling-000002","Reverse synchronization lost after layout: "+view.LastSynchronizationTarget);
                    view.NavigateToAnchor(ReaderSide.Left,"p61");Pump();assert(view.LastSynchronizationTarget=="retelling-000004"&&view.SynchronizationStatus.Contains("пропущен"),"Omitted source not marked approximate");
                    int before=view.CurrentPage(ReaderSide.Left);view.TurnPage(ReaderSide.Left,true);Pump();assert(view.CurrentPage(ReaderSide.Left)==before+1,"Synchronization bounced the source page");
                    view.NavigateToAnchor(ReaderSide.Right,"retelling-000001");Pump();int right=view.CurrentPage(ReaderSide.Right);view.TurnPage(ReaderSide.Right,true);Pump();assert(view.CurrentPage(ReaderSide.Right)==right+1,"Right page turn bounced");
                    assert(view.NavigateToAnchor(ReaderSide.Left,"body-title")&&view.NavigateToAnchor(ReaderSide.Left,"chapter")&&view.NavigateToAnchor(ReaderSide.Left,"cell"),"Heading/table anchors missing");
                    view.NavigateToAnchor(ReaderSide.Right,"retelling-000004");Pump();
                    var bitmap=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);bitmap.Render(view);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using(var stream=File.Create(Path.Combine(root,"reader-preview.png")))encoder.Save(stream);
                    view.Close();assert(windows.Count==0,"Closed window retained");
                    await (Task)typeof(BookSettingsForm).GetMethod("OpenLibraryReaderBookAsync",flags)!.Invoke(form,null)!;assert(windows.Count==1,"Book double-click handler did not open reader");windows.Single().Close();
                    done.SetResult();
                }catch(Exception e){done.SetException(e);}finally{form.Close();}};Application.Run(form);
            });thread.SetApartmentState(ApartmentState.STA);thread.Start();try{await done.Task.WaitAsync(TimeSpan.FromSeconds(60));}finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",prior);}
        });
        await test("reader_unmapped_and_unavailable_original_are_explicit",()=>{
            var plainStructure=BookStructure.FromText("Первый абзац.\nВторой абзац.");var plain=new BookDocument(Path.Combine(data,"missing.fb2"),"Без оригинала","Автор",plainStructure.Text,"",plainStructure.Paragraphs,plainStructure.Boundaries);string plainFolder=ResultStore.SaveBook(data,plain);
            var unlinked=result with{BookId=ResultStore.BookId(plain),Citations=[],Parts=[new("p","",5,[new("Сохранённый пересказ без ссылок.",[])],[],false)]};string path=Path.Combine(data,"unlinked.json");ResultStore.Write(path,unlinked);
            var entry=variant! with{Id=ResultStore.Hash("unlinked"),BookId=unlinked.BookId,ResultFile=Path.GetRelativePath(data,path),SnapshotFile=""};var exported=Fb2Export.Ensure(data,entry);assert(exported.Warnings.Any(w=>w.Contains("обложку"))&&exported.Warnings.Any(w=>w.Contains("без подтверждённой")),"Missing cover/evidence not disclosed");assert(ResultStore.Read<ReaderTraceManifest>(exported.ManifestPath).Links.Single().SourceIds.Length==0,"Invented source link");
            assert(Fb2Parser.Parse(exported.RetellingPath).Title.Length>0,"Generated retelling is not readable FB2");return Task.CompletedTask;
        });
    }
    public static async Task VerifyLibrary(string root,string data,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        var paths=Directory.GetFiles(Path.Combine(data,"books"),"links.json",SearchOption.AllDirectories).Where(p=>Path.GetDirectoryName(Path.GetDirectoryName(p))!.EndsWith("reader")).ToArray();
        var originals=new Dictionary<string,HashSet<string>>();var manifests=new List<ReaderTraceManifest>();
        await test("reader_existing_library_all_fb2_and_links",()=>{
            foreach(string path in paths){var manifest=ResultStore.Read<ReaderTraceManifest>(path);manifests.Add(manifest);
                HashSet<string> Ids(Fb2Book book)=>book.Chapters.SelectMany(c=>c.TitleIds.Concat(c.Paragraphs.Select(p=>p.Id??"")).Concat(c.Paragraphs.Where(p=>p.Table!=null).SelectMany(p=>p.Table!.Rows.SelectMany(r=>r.Cells).SelectMany(c=>c.Ids??[])))).Where(s=>s.Length>0).ToHashSet();
                if(!originals.TryGetValue(manifest.OriginalPath,out var sourceIds))originals[manifest.OriginalPath]=sourceIds=Ids(Fb2Parser.Parse(manifest.OriginalPath));
                var retelling=Fb2Parser.Parse(manifest.RetellingPath);var targetIds=Ids(retelling);
                assert(manifest.Links.All(l=>targetIds.Contains(l.ThesisId)&&l.SourceIds.All(sourceIds.Contains)),"Broken FB2 links: "+path);
                var source=XDocument.Load(manifest.OriginalPath);var target=XDocument.Load(manifest.RetellingPath);XNamespace ns=source.Root!.Name.Namespace;
                foreach(var image in source.Descendants(ns+"coverpage").Elements(ns+"image")){string id=((string?)image.Attribute(XName.Get("href","http://www.w3.org/1999/xlink")))?[1..]??"";assert(target.Root!.Elements(ns+"binary").Any(b=>(string?)b.Attribute("id")==id&&b.Value==source.Root.Elements(ns+"binary").Single(o=>(string?)o.Attribute("id")==id).Value),"Cover lost: "+path);}
            }
            assert(paths.Length>0,"No exported packages");Console.WriteLine($"Validated {paths.Length} retellings, {originals.Count} original books.");return Task.CompletedTask;
        });
        await test("reader_existing_largest_book_window",async()=>{
            var manifest=manifests.Where(m=>m.Links.Any(l=>l.SourceIds.Length>0)).MaxBy(m=>new FileInfo(m.OriginalPath).Length)!;string path=paths.Single(p=>ResultStore.Read<ReaderTraceManifest>(p).RetellingPath==manifest.RetellingPath);
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{MainWindow? view=null;try{
                view=new(false){Width=1400,Height=950,ShowInTaskbar=false};view.Show();assert(view.OpenTracePackage(manifest.OriginalPath,manifest.RetellingPath,path,false),view.LastOpenError??"Cannot open package");Pump();
                var links=manifest.Links.Where(l=>l.SourceIds.Length>0).ToArray();var anchor=links[links.Length/2];assert(view.NavigateToAnchor(ReaderSide.Right,anchor.ThesisId),"No retelling anchor");Pump();assert(anchor.SourceIds.Contains(view.LastSynchronizationTarget),"Wrong original destination");

                var image=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);image.Render(view);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using(var stream=File.Create(Path.Combine(root,"reader-real-book.png")))encoder.Save(stream);done.SetResult();
            }catch(Exception e){done.SetException(e);}finally{view?.Close();}});thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task.WaitAsync(TimeSpan.FromSeconds(90));
        });
    }
    internal static async Task CheckRoundTrip(ReaderPackage package)
    {
        var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            MainWindow? view=null;
            try
            {
                view=new(false){Width=1100,Height=800,Left=-16000,Top=-16000,ShowInTaskbar=false,ShowActivated=false};
                view.Show();
                if(!view.OpenTracePackage(package.OriginalPath,package.RetellingPath,package.ManifestPath,false))
                    throw new InvalidDataException(view.LastOpenError);
                Pump();
                var links=RetellingProtocol.Parse<ReaderTraceManifest>(ResultStore.ReadText(package.ManifestPath)).Links
                    .Where(link => link.SourceIds.Length > 0).ToArray();
                foreach(var link in new[]{links[0],links[links.Length/2],links[^1]})
                {
                    if(!view.NavigateToAnchor(ReaderSide.Right,link.ThesisId) || view.LastSynchronizationTarget is not {} source || !link.SourceIds.Contains(source))
                        throw new InvalidDataException("Переход к оригиналу: "+link.ThesisId);
                    if(!view.NavigateToAnchor(ReaderSide.Left,source) || !links.Any(l=>l.ThesisId==view.LastSynchronizationTarget && l.SourceIds.Contains(source)))
                        throw new InvalidDataException("Обратный переход: "+source);
                }
                completed.SetResult();
            }
            catch(Exception e){completed.TrySetException(e);}
            finally{view?.Close();}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    static void Pump(){var frame=new DispatcherFrame();var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(180)};timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);}
}
