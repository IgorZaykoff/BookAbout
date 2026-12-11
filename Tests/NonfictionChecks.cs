// Проверяет извлечение материала научпопа с сохранением условий и оговорок. Последующие этапы получают
// утверждение вместе с исходным обоснованием.

using BookForm;
using System.Text.Json;
using System.Xml.Linq;

static class NonfictionChecks
{
    static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true};
    static BookDocument Book()=>new("science.txt","Опыт и его границы","Учебный пример",
        "В опыте участвовали 12 растений.\nУ окна было светлее и теплее.\nЧерез две недели средний прирост у окна составил 4 см, в глубине комнаты — 2 см.\nПоэтому влияние света отдельно от температуры установить нельзя.",
        "Результат относится только к описанной выборке.");
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert){
        void Reject(Action action){try{action();throw new Exception("Invalid data accepted");}catch(InvalidDataException){}}
        RetellingResult? completed=null;
        await NonfictionGraphChecks.Run(root,test,assert);
        await NonfictionWorkChecks.Run(root,test,assert);
        await NonfictionLocalTransportChecks.Run(test,assert);
        await NonfictionSourceGraphChecks.Run(test,assert);
        await NonfictionSavedLinkChecks.Run(root,test,assert);
        await NonfictionInputCacheChecks.Run(root,test,assert);
        await NonfictionReaderViewChecks.Run(root,test,assert);
        await test("nonfiction_local_extraction_preserves_scopes_and_qualifications",()=>{NonfictionLocalExtractionChecks.Run(assert);return Task.CompletedTask;});
        await NonfictionLocalPipelineChecks.Run(root,test,assert);
        await test("nonfiction_source_roundtrip_body_notes_unicode_and_disjoint_refs",()=>{
            var book=Book() with{Text="Проф. Иванов: 3.14 см 😀.\nСледующее наблюдение."};var (rows,limits)=NonfictionSourceIndex.Build(book);
            NonfictionSourceIndex.Validate(book,rows);assert(rows.Any(r=>r.Component=="notes")&&limits.Length==0,"Notes lost");
            foreach(var component in new[]{"body","notes"})assert(string.Concat(rows.Where(r=>r.Component==component).Select(r=>r.Text))==(component=="body"?book.Text:book.Notes),"Original changed");
            Reject(()=>NonfictionSourceIndex.Validate(book,[rows[0] with{Text="подмена"}]));return Task.CompletedTask;
        });
        await test("nonfiction_complete_pipeline_library_export_and_zero_call_replay",async()=>{
            var book=Book();string data=Path.Combine(root,"full");completed=await NonfictionPipeline.RunLocal(data,book,null,NonfictionLocalModel.SourceIdentity,default);
            assert(Nonfiction.Ready(completed)&&completed.Nonfiction!.Sources.Length==completed.Nonfiction.Coverage.Length,"Not ready or source ledger incomplete");
            assert(!completed.Text.Contains("Тезис Т")&&!completed.Text.Contains("[§")&&completed.Parts.SelectMany(p=>p.Paragraphs).All(p=>p.Sources.Length>0),"Reading labels leaked or hidden source links were lost");
            var library=LibraryCatalog.LoadIndex(data);var variant=library.Variants.Single(v=>v.Mode==Nonfiction.Mode);assert(variant.Status=="Готов"&&variant.Method=="retelling-nonfiction","Library route lost");
            var package=Fb2Export.Ensure(data,variant);CheckLinks(package.RetellingPath);var manifest=ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);assert(manifest.Links.All(l=>l.SourceIds.Length>0),"Source links missing");
            var export=Fb2Export.ExportBook(data,library.Books.Single(),[variant],Path.Combine(root,"exports"));CheckLinks(export);
            Reject(()=>Fb2Export.Ensure(data,variant with{Id="../outside"}));
            var restored=await NonfictionPipeline.RunLocal(data,book,null,NonfictionLocalModel.SourceIdentity,default);assert(Nonfiction.Ready(restored)&&restored.Text==completed.Text,"Replay changed result");
            var changed=completed with{Parts=[completed.Parts[0] with{Paragraphs=[completed.Parts[0].Paragraphs[0] with{Text="Вымысел"}]}]};assert(!Nonfiction.Ready(changed),"Edited prose retained readiness");
            var doc=completed.Nonfiction!;assert(!Nonfiction.Ready(completed with{Nonfiction=doc with{Claims=[doc.Claims[0] with{Text="Вымысел"}]}}),"Edited graph retained readiness");
            void CheckLinks(string path){var xml=XDocument.Load(path);var ids=xml.Descendants().Attributes("id").Select(a=>a.Value).ToArray();assert(ids.Distinct().Count()==ids.Length,"Duplicate anchors");var links=xml.Descendants().Attributes().Where(a=>a.Name.LocalName=="href"&&a.Value.StartsWith('#'));assert(links.All(a=>ids.Contains(a.Value[1..])),"Broken local references");}
        });
        await test("nonfiction_fb2_ignores_images_and_preserves_table_validation",()=>{
            string path=Path.Combine(root,"table.fb2");XNamespace ns="http://www.gribuser.ru/xml/fictionbook/2.0";
            var xml=new XDocument(new XElement(ns+"FictionBook",new XElement(ns+"description",new XElement(ns+"title-info",new XElement(ns+"book-title","Табличный опыт"))),new XElement(ns+"body",new XElement(ns+"section",
                new XElement(ns+"p","Наблюдение за ростом."),new XElement(ns+"table",new XElement(ns+"tr",new XElement(ns+"th","Группа"),new XElement(ns+"th","Прирост, см")),new XElement(ns+"tr",new XElement(ns+"td","У окна"),new XElement(ns+"td","4")))))));
            xml.Save(path);var book=BookReader.Read(path);var indexed=NonfictionSourceIndex.Build(book);
            assert(indexed.Limitations.Length==0&&indexed.Sources.Any(s=>s.Text.Trim()=="4"&&s.Context.Contains("Прирост, см")&&s.Context.Contains("У окна")),"Table header/value context lost");
            xml.Descendants(ns+"section").First().Add(new XElement(ns+"image"));xml.Save(path);book=BookReader.Read(path);
            var withImages=NonfictionSourceIndex.Build(book);
            assert(withImages.Limitations.Length==0&&withImages.Sources.SequenceEqual(indexed.Sources),"Ignored image changed text coverage or blocked completion");
            xml.Root!.Add(new XElement(ns+"body",new XAttribute("name","notes"),new XElement(ns+"section",new XElement(ns+"image"))));xml.Save(path);
            assert(NonfictionSourceIndex.Build(BookReader.Read(path)).Limitations.Length==0,"Image in notes blocked completion");
            xml.Descendants(ns+"td").First().SetAttributeValue("colspan","2");xml.Save(path);
            assert(NonfictionSourceIndex.Build(BookReader.Read(path)).Limitations.Any(s=>s.Contains("объединёнными")),"Merged table silently treated as a plain row");
            return Task.CompletedTask;
        });
        await test("nonfiction_rejects_foreign_ids_incomplete_coverage_and_false_rhetoric",()=>{
            var source=NonfictionSourceIndex.Build(Book()).Sources;var c=new NonfictionClaim("c","Утверждение","observation","author","",[],[source[0].Id]);
            var extraction=new NonfictionExtraction([c],[new(source[0].Id,"claims",["c"],"")]);
            NonfictionValidation.Extraction(extraction,[source[0]],source);
            Reject(()=>NonfictionValidation.Extraction(extraction with{Claims=[c with{Evidence=["foreign"]}]},[source[0]],source));
            Reject(()=>NonfictionValidation.Extraction(extraction,[source[0],source[1]],source));
            var block=new NonfictionBlock("b","thesis","Тезис",["c"],[],[source[0].Id]);
            Reject(()=>NonfictionValidation.WritingAudit(new([new("b","rhetorical","Это риторика")],[new("c","present","Есть")],[]),new([block]),[c],[]));
            Reject(()=>NonfictionValidation.Verdicts([new("c","supported","Есть"),new("c","supported","Есть")],["c"],["supported"]));return Task.CompletedTask;
        });
        await test("nonfiction_conflicting_coverage_is_an_unresolved_finding",()=>{
            var targets=NonfictionSourceIndex.Build(Book()).Sources.Take(2).ToArray();
            var claim=new NonfictionClaim("c","Утверждение","observation","author","",[],[targets[0].Id]);
            var extraction=new NonfictionExtraction([claim],[new(targets[0].Id,"claims",["c"],""),new(targets[1].Id,"rhetoric",[],"Вопрос")]);
            var audit=new NonfictionExtractionAudit([new("c","supported","Есть опора")],
                [new(targets[0].Id,"nonsemantic","Пустая фраза"),new(targets[1].Id,"covered","Повтор тезиса")],[]);
            var findings=NonfictionValidation.ResolveCoverageConflicts(audit,extraction,targets);
            NonfictionValidation.ExtractionAudit(findings,extraction,targets);
            assert(!NonfictionValidation.Passed(findings)&&findings.Sources.All(row=>row.Verdict=="uncertain")&&
                targets.All(t=>findings.Issues.Any(issue=>issue.Contains(t.Id))),"Unresolved coverage was accepted or lost its address");
            Reject(()=>NonfictionValidation.ResolveCoverageConflicts(audit with{Sources=[audit.Sources[0]]},extraction,targets));
            return Task.CompletedTask;
        });
        await test("nonfiction_stale_edition_and_policy_are_not_ready",()=>{
            var r=completed!;assert(!Nonfiction.Ready(r with{Fingerprint="other"})&&!Nonfiction.Ready(r with{IntegrityPolicy="old"}),"Stale source/policy accepted");
            assert(RetellingProtocol.OutputModes.Contains(Nonfiction.Mode)&&!RetellingProtocol.Modes.Contains(Nonfiction.Mode),"Nonfiction leaked into numeric literary modes");
            foreach(var prompt in new[]{NonfictionProtocol.Extract,NonfictionProtocol.ExtractAudit,NonfictionProtocol.Link,NonfictionProtocol.LinkAudit,NonfictionProtocol.Write,NonfictionProtocol.WriteAudit})assert(StageModels.Classify(prompt).StartsWith("nf-"),"Protocol routing missing");return Task.CompletedTask;
        });
        await test("nonfiction_reader_selects_exact_note_and_body_ranges",()=>{
            var tcs=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{try{
                using var reader=new NonfictionReaderForm(Book(),completed!.Nonfiction!);reader.Show();Application.DoEvents();
                foreach(var s in completed.Nonfiction!.Sources){reader.SelectSource(s.Id);assert(reader.SelectedOriginal==s.Text&&reader.SelectedSourceId==s.Id,$"Wrong exact source selection for {s.Id}: {JsonSerializer.Serialize(reader.SelectedOriginal)} vs {JsonSerializer.Serialize(s.Text)}");}
                var note=completed.Nonfiction!.Sources.First(s=>s.Component=="notes");reader.NavigateFromSource(note.Id);assert(reader.SelectedOriginal==note.Text,"Reverse lookup changed the selected original");
                reader.ShowSources(completed.Nonfiction!.Sources.Select(s=>s.Id).ToArray());Application.DoEvents();
                using var bitmap=new System.Drawing.Bitmap(reader.Width,reader.Height);reader.DrawToBitmap(bitmap,new System.Drawing.Rectangle(System.Drawing.Point.Empty,reader.Size));bitmap.Save(Path.Combine(root,"nonfiction-reader.png"));
                reader.Close();tcs.SetResult();
            }catch(Exception e){tcs.SetException(e);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return tcs.Task;
        });
        await test("nonfiction_main_ui_works_without_character_or_event_graphs",()=>{
            var tcs=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");try{
                Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",Path.Combine(root,"ui-data"));using var form=new BookSettingsForm(false);
                const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,flags)!.GetValue(form)!;
                typeof(BookSettingsForm).GetField("<LoadedBook>k__BackingField",flags)!.SetValue(form,Book());
                Field<ComboBox>("retellingMode").SelectedIndex=RetellingProtocol.OutputModes.ToList().IndexOf(Nonfiction.Mode);
                var timer=System.Diagnostics.Stopwatch.StartNew();while(!form.ViewRestoration.IsCompleted&&timer.Elapsed<TimeSpan.FromSeconds(5)){Application.DoEvents();Thread.Sleep(10);}form.ViewRestoration.GetAwaiter().GetResult();
                assert(!form.ReadyForRetelling&&Field<Button>("createRetelling").Enabled&&!Field<ComboBox>("retellingMethod").Enabled,"Nonfiction still requires literary graphs");
                typeof(BookSettingsForm).GetMethod("ShowRetelling",flags)!.Invoke(form,[completed]);
                assert(Field<Button>("readNonfiction").Enabled&&Field<Label>("retellingSummary").Text.Contains("Научпоп"),"Reader entry or nonfiction status missing");
                Field<TabControl>("indexTabs").SelectedTab=Field<TabPage>("retellingTab");form.Show();Application.DoEvents();using var bitmap=new System.Drawing.Bitmap(form.Width,form.Height);form.DrawToBitmap(bitmap,new System.Drawing.Rectangle(System.Drawing.Point.Empty,form.Size));bitmap.Save(Path.Combine(root,"nonfiction-main.png"));form.Close();tcs.SetResult();
            }catch(Exception e){tcs.SetException(e);}finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return Task.Run(async()=>{try{await tcs.Task;}finally{thread.Join();}});
        });
        await test("nonfiction_ui_reports_invalid_data_instead_of_silently_faulting",()=>{
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");try{
                string data=Path.Combine(root,"invalid-ui");Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);
                using var form=new BookSettingsForm(false);const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,flags)!.GetValue(form)!;
                var book=Book();typeof(BookSettingsForm).GetField("<LoadedBook>k__BackingField",flags)!.SetValue(form,book);
                Field<ComboBox>("retellingMode").SelectedIndex=RetellingProtocol.OutputModes.ToList().IndexOf(Nonfiction.Mode);
                Field<ComboBox>("nonfictionWorkStages").SelectedIndex=(int)NonfictionWorkStage.Draft;
                form.Shown += async (_, _) =>
                {
                    try
                    {
                        await form.ViewRestoration;
                        string identity=(string)typeof(BookSettingsForm).GetProperty("NonfictionIdentity",flags)!.GetValue(form)!;
                        string working=Path.Combine(NonfictionWork.Workspace(data,book,identity),"working");
                        Directory.CreateDirectory(working);File.WriteAllText(Path.Combine(working,"part-plan.json"),"null");
                        await form.RunBookPipeline();
                        assert(!form.PipelineSucceeded&&!Field<bool>("retellingRunning")&&Field<TextBox>("chunkStatus").Text.Contains("Пустой сохранённый результат"),"InvalidDataException escaped or its cause was hidden: "+Field<TextBox>("chunkStatus").Text);
                        assert(Field<string>("processingCompletionSummary").Contains("Пустой сохранённый результат"),"Stopped status discarded the failure");
                        done.TrySetResult();
                    }
                    catch(Exception e){done.TrySetException(e);}
                    finally { form.Close(); }
                };
                Application.Run(form);
            }catch(Exception e){done.SetException(e);}finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}});thread.SetApartmentState(ApartmentState.STA);thread.Start();return Task.Run(async()=>{try{await done.Task;}finally{thread.Join();}});
        });
    }
}
