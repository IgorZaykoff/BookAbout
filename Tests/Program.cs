// Диспетчер сценариев Windows. Первый аргумент задаёт изолированную папку, следующие — группу или
// целевой сценарий. Код завершения и журнал фиксируют результат прогона.

using BookForm;
using System.Text.Json;

if (args.FirstOrDefault()?.StartsWith("--", StringComparison.Ordinal) == true)
{
    Console.Error.WriteLine("Использование: Checks <папка результатов> [--режим ...]");
    Environment.ExitCode = 2;
    return;
}
string root=Path.GetFullPath(args.FirstOrDefault()??Path.Combine(Path.GetTempPath(),"BookAbout-coherence-"+Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);AppLog.Folder=Path.Combine(root,"logs");
// Автономные группы собирают независимые результаты. При точечном фильтре важно отличать отсутствие
// выполненных сценариев от реально пройденного теста.
var reports=new List<object>();
if(args.Contains("--stage-edit-only"))
    Environment.SetEnvironmentVariable("BOOKABOUT_SETTINGS_ROOT", Path.Combine(root,"settings"));
if(args.Contains("--source-preflight")) { await SourcePreflightChecks.Run(root); return; }
if(args.Contains("--prompt-checks")) { await PromptBookChecks.Offline(root); return; }
if(Array.IndexOf(args,"--prompt-live") is int promptLive && promptLive >= 0)
{ await PromptBookChecks.Live(root,args[promptLive+1],args[promptLive+2],args[(promptLive+3)..]); return; }
if (Array.IndexOf(args, "--thesis-package") is int thesisPackage && thesisPackage >= 0)
{
    await ThesisPackageChecks.Run(root, args[thesisPackage + 1], args[thesisPackage + 2], args[thesisPackage + 3]);
    return;
}
if (args.Contains("--cover-checks")) { await BookCoverChecks.Run(root); return; }
if (args.Contains("--cover-live")) { await BookCoverChecks.Live(root); return; }
if (Array.IndexOf(args,"--apply-cover") is int art && art >= 0)
{
    await BookCoverChecks.Apply(args[art+1],args[art+2],args[art+3],args[art+4],args[art+5],root);
    return;
}
if (Array.IndexOf(args,"--mello-transfer") is int transfer && transfer >= 0)
{
    await MelloTransferChecks.Saved(root,args[transfer+1]);
    return;
}
if (Array.IndexOf(args,"--mello-transfer-live") is int liveTransfer && liveTransfer >= 0)
{
    await MelloTransferChecks.Live(root,args[liveTransfer+1]);
    return;
}
if (Array.IndexOf(args,"--local-runtime-live") is int liveRuntime && liveRuntime >= 0)
{
    await LocalRuntimeChecks.Live(root, args[liveRuntime + 1]);
    return;
}
if (args.Contains("--local-runtime-checks"))
{
    Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", Path.Combine(root, "data"));
    await Test("local_model_settings_roundtrip_through_desktop", LocalRuntimeChecks.Settings);
    await Test("embedding_workers_restore_batch_and_source_order", () => LocalRuntimeChecks.Embeddings(Path.Combine(root, "ordered-embeddings")));
    await StageModelChecks.Run(root, Test, Assert);
    await NonfictionLocalTransportChecks.Run(Test, Assert);
    await EmbeddingRecoveryChecks.Run(root, Test, Assert);
    ResultStore.Write(Path.Combine(root,"verification.json"), reports);
    Environment.ExitCode = reports.Any(r => JsonSerializer.Serialize(r).Contains("\"Passed\":false")) ? 1 : 0;
    return;
}
if(args.Contains("--mello-workspace-progress")){await MelloWorkspaceChecks.Run(root,null,progressOnly:true);return;}
if(args.Contains("--mello-stage-models")){await MelloWorkspaceChecks.Run(root,null,modelControlsOnly:true);return;}
if(Array.IndexOf(args,"--mello-workspace") is int mello && mello>=0){await MelloWorkspaceChecks.Run(root,args.ElementAtOrDefault(mello+1));return;}
if(Array.IndexOf(args,"--publish-tested-graph") is int publishGraph && publishGraph>=0)
{await FastGraphComparison.Publish(root,args[publishGraph+1],args[publishGraph+2],args[publishGraph+3]);return;}
if(Array.IndexOf(args,"--paired-local-graph") is int paired && paired>=0)
{await FastGraphComparison.Paired(root,args[paired+1],args[paired+2],args[paired+3]);return;}
if(Array.IndexOf(args,"--local-fragment-digest") is int digest && digest>=0){await FastGraphChecks.LocalDigest(root,args[digest+1]);return;}
if(args.Contains("--fast-graph-checks")){await FastGraphChecks.Run(root);return;}
if(Array.IndexOf(args,"--compare-fast-graph") is int comparison && comparison>=0)
{await FastGraphComparison.Run(root,args[comparison+1],args[comparison+2]);return;}
if(args.Contains("--work-model-local")){await WorkModelProfileChecks.LocalProbe(root);return;}
if(args.Contains("--work-model-profiles")){await WorkModelProfileChecks.Run(root);return;}
if(Array.IndexOf(args,"--compact-plan-comparison") is int compact && compact>=0)
{await CompactPlanComparison.Run(root,args[compact+1],args[compact+2]);return;}
if(Array.IndexOf(args,"--scene-retelling") is int scene && scene>=0)
{
    await SceneRetellingChecks.Run(root,args.ElementAtOrDefault(scene+1),args.ElementAtOrDefault(scene+2)??"50");return;
}
if (args.Contains("--thesis-workflows-local"))
{
    int option = Array.IndexOf(args, "--minimum-reduction");
    int minimum = option < 0 ? 20 : int.Parse(args[option + 1], System.Globalization.CultureInfo.InvariantCulture);
    int targetOption = Array.IndexOf(args, "--local-target");
    int target = targetOption < 0 ? 160 : int.Parse(args[targetOption + 1], System.Globalization.CultureInfo.InvariantCulture);
    Environment.ExitCode = await ThesisWorkflowChecks.RunLocal(root, minimum, target,
        args.Contains("--local-fragments-only"), args.Contains("--local-graph-only")) ? 0 : 1;
    return;
}
if (args.Contains("--graph-structure-filter"))
{
    await ThesisWorkflowChecks.CheckGraphStructureForeignMembers(Path.Combine(root, "foreign-structure"));
    return;
}
if (args.Contains("--thesis-workflows"))
{
    await ThesisWorkflowChecks.Run(root);
    return;
}
if(Array.IndexOf(args,"--thesis-attempts-smoke") is int attempts && attempts>=0)
{
    await ThesisAttemptChecks.Run(root,args[attempts+1]);Console.WriteLine("История попыток, восстановление и ридер проверены.");return;
}
if (args.Contains("--improvements-only"))
{
    await ImprovementAuditChecks.Run(root, Test, Assert);
    Environment.ExitCode = reports.Any(r => JsonSerializer.Serialize(r).Contains("\"Passed\":false")) ? 1 : 0;
    return;
}
if(args.Contains("--fragment-workspace")){await FragmentWorkspaceChecks.Run(root,args.Contains("--local-draft"));Console.WriteLine("Подготовка, границы и черновик проверены.");return;}
if(Array.IndexOf(args,"--first-rejection") is int first && first>=0)
{
    await FirstRejection.Run(root,args[first+1],args[first+2],args[first+3],args.ElementAtOrDefault(first+4));return;
}
if(Array.IndexOf(args,"--unchecked-book") is int raw && raw>=0)
{
    string data=args[raw+1],bookId=args[raw+2];
    var sourceBook=ResultStore.Read<BookDocument>(Path.Combine(data,"books",bookId,"book.json"));
    string folder=NonfictionWork.Workspace(data,sourceBook,NonfictionGraphPipeline.Original);
    using var plan=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"working","part-plan.json")));
    var sources=NonfictionSourceIndex.Build(sourceBook,Path.Combine(data,"books",bookId,"source.fb2")).Sources;
    var byId=sources.ToDictionary(s=>s.Id);
    var parts=plan.RootElement.GetProperty("Parts").Deserialize<NonfictionPart[]>(ResultStore.Json)!
        .Select(p=>new NonfictionParts.Input(p,p.Sources.Select(id=>byId[id]).ToArray(),p.Context.Select(id=>byId[id]).ToArray())).ToArray();
    await using var writer=new NonfictionLocalModel(args[raw+3]);
    var result=await NonfictionUnchecked.Run(folder,sourceBook,plan.RootElement.GetProperty("Inputs").GetString()!,sources,parts,writer,writer.Identity,default,null);
    if(string.IsNullOrWhiteSpace(result.Text))throw new InvalidDataException(NonfictionUnchecked.Status(result));
    var variant=new LibraryVariant(ResultStore.Hash(bookId+NonfictionUnchecked.Policy),bookId,"original",Nonfiction.Mode,[],
        folder,"","",result.Version,sourceBook.Text.Length,ResultReadiness.Status(result),DateTime.UtcNow);
    var package=NonfictionExport.Ensure(data,variant,result);
    File.Copy(package.RetellingPath,Path.Combine(root,"unchecked.fb2"),true);
    File.WriteAllText(Path.Combine(root,"unchecked.txt"),result.Text);
    Console.WriteLine($"{parts.Length} частей; {result.Text.Length} символов.");
    return;
}
if(Array.IndexOf(args,"--verify-block-saved") is int probe && probe>=0){BlockDraftPilot.VerifySaved(args[probe+1],args[probe+2]);return;}
if(Array.IndexOf(args,"--block-finish-pilot") is int finish && finish>=0){await BlockDraftPilot.Finish(root,args[finish+1],args[finish+2]);return;}
if(Array.IndexOf(args,"--block-draft-pilot") is int pilot && pilot>=0){var prior=args.ElementAtOrDefault(pilot+4);await BlockDraftPilot.Run(root,args[pilot+1],args[pilot+2],args[pilot+3],prior?.StartsWith("--")==false?prior:null,args.Contains("--replay-only"),args.Contains("--holdout-next")?16:args.Contains("--ordinary-holdout")?8:0);return;}
if(args.Contains("--nonfiction-reader-preview")){
    int i=Array.IndexOf(args,"--nonfiction-reader-preview");string sourceRoot=args[i+1],bookId=args[i+2];
    var catalog=LibraryCatalog.LoadIndex(sourceRoot);
    var variant=catalog.Variants.Where(v=>v.BookId==bookId&&v.Mode==Nonfiction.Mode&&v.Version==Nonfiction.PartsVersion&&v.Status=="Готов"&&v.ResultFile.EndsWith("result.json",StringComparison.OrdinalIgnoreCase)).OrderByDescending(v=>v.UpdatedUtc).First();
    var result=LibraryCatalog.OpenResult(sourceRoot,variant);
    var package=Fb2Export.Ensure(sourceRoot,variant,result);
    string combined=Fb2Export.ExportBook(sourceRoot,catalog.Books.Single(b=>b.Id==bookId),[variant],root);
    var originalXml=System.Xml.Linq.XDocument.Load(package.OriginalPath);
    var combinedXml=System.Xml.Linq.XDocument.Load(combined);
    var report=new {Ready=Nonfiction.Ready(result),Theses=result.Nonfiction!.Claims.Length,OriginalImages=originalXml.Descendants().Count(e=>e.Name.LocalName=="image"),
        CombinedImages=combinedXml.Descendants().Count(e=>e.Name.LocalName=="image"),OriginalBinaries=originalXml.Descendants().Count(e=>e.Name.LocalName=="binary"),
        VisibleLabels=result.Text.Contains("Тезис Т"),VisibleReferences=result.Text.Contains("[§"),Package=package,Combined=combined};
    ResultStore.Write(Path.Combine(root,"reader-preview.json"),report);Console.WriteLine(JsonSerializer.Serialize(report));return;
}
if(args.Contains("--nonfiction-presentation-only")){await NonfictionPresentationChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"presentation-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--nonfiction-budget-preview")){
    int i=Array.IndexOf(args,"--nonfiction-budget-preview");
    string folder=args[i+1];var previewBook=ResultStore.Read<BookDocument>(args[i+2]);
    var quote=NonfictionBudgetQuote.Read(folder,previewBook,args.Contains("--with-literary"));
    ResultStore.Write(Path.Combine(root,"budget-preview.json"),quote);
    Console.WriteLine(quote.Description);
    var path=NonfictionWork.Snapshot(folder,NonfictionWorkStage.Review);
    if(File.Exists(path)&&LibraryCatalog.ReadResult(path).Nonfiction is {} doc)Console.WriteLine(NonfictionRunStatus.Describe(doc));
    return;
}
if(args.Contains("--nonfiction-resume-probe")){int i=Array.IndexOf(args,"--nonfiction-resume-probe");await NonfictionResumeProbe.Run(root,args[i+1],args[i+2]);return;}
if(args.Contains("--nonfiction-work-only")){await NonfictionWorkChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"nonfiction-work-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--book-conversion")){await BookConversionChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"conversion-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--providers-only")){await ProviderChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"providers-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--nonfiction-only")){await NonfictionChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"nonfiction-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--repair-disputed")){int i=Array.IndexOf(args,"--repair-disputed");await DisputedGraphRepair.Run(root,args[i+1],args[i+2],args[i+3],args.Contains("--prepare-only"));return;}
if(args.Contains("--full-graph-local")){int i=Array.IndexOf(args,"--full-graph-local");await FullGraphLocalCheck.Run(root,args[i+1],args[i+2],args.Contains("--replay-only"));return;}
if(args.Contains("--full-graph-preservation")){int i=Array.IndexOf(args,"--full-graph-preservation");await FullGraphPreservation.Run(root,args[i+1],args[i+2]);return;}
if(args.Contains("--graph-regression-only")){await GraphSafetyChecks.Run(root,Test,Assert);await StageModelChecks.Run(root,Test,Assert);await PipelineOptimizationChecks.Run(root,Test,Assert);await StorySpeedChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"graph-regression.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--story-speed-only")){await StorySpeedChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"story-speed-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--graph-safety-only")){await GraphSafetyChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"graph-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--graph-safety-replay")){int i=Array.IndexOf(args,"--graph-safety-replay");await GraphSafetyChecks.Replay(root,args[i+1],args[i+2],args.Contains("--live-local"),args.Contains("--reuse-extractions")?args[Array.IndexOf(args,"--reuse-extractions")+1]:null,args.Contains("--apply-checked")?args[Array.IndexOf(args,"--apply-checked")+1]:null);return;}
if(args.Contains("--quick-about-only")){await QuickAboutChecks.Verify(root,Test,Assert);ResultStore.Write(Path.Combine(root,"quick-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(Array.IndexOf(args,"--quick-about-live-local") is int quickLocal&&quickLocal>=0){await QuickAboutChecks.LiveLocal(root,args[quickLocal+1]);return;}
if(args.Contains("--quick-about-live")){int i=Array.IndexOf(args,"--quick-about-live");await QuickAboutChecks.Live(root,args[i+1],args[i+2]);return;}
if(args.Contains("--publish-approved-finishing")){int i=Array.IndexOf(args,"--publish-approved-finishing");FragmentFinishingChecks.PublishApproved(root,args[i+1],args[i+2],args[i+3],args[i+4]);return;}
if(args.Contains("--finishing-only")){await FragmentFinishingChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"finishing-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--finishing-live")){int i=Array.IndexOf(args,"--finishing-live");await FragmentFinishingChecks.Live(root,args[i+1],args[i+2],args.Contains("--execute"),args.Contains("--only-book")?args[Array.IndexOf(args,"--only-book")+1]:null);return;}
if(args.Contains("--fragment-fidelity-live")){int i=Array.IndexOf(args,"--fragment-fidelity-live");await FragmentFidelityLiveCheck.Run(root,args[i+1],args[i+2],args[i+3],args[i+4],args[i+5]);return;}
if(args.Contains("--fragment-only")){await BookForm.Tests.FragmentChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"fragment-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--plan-coverage-only")){await PlanCoverageChecks.Run(root,Test,Assert);await PlanVolumeChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"plan-coverage-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--structural-only")){
    await Test("source_headings_preserve_text_links_and_reject_narrative",()=>{
        string text="Действие третье\nГерой вошёл.\n";int split=text.IndexOf('\n')+1;
        var book=new BookDocument("fixture.fb2","Заголовок","Автор",text,"",[new(0,split,"Акт",true,false),new(split,text.Length,"Акт",false,false)],[]);
        var task=new SelectionEdit("heading",[new("source",0,split,[])],[],16);
        var p=StructuralRetelling.Headings(book,task);
        Assert(p is {Length:1}&&p[0].Text==text[..split].Trim()&&p[0].Sources.SequenceEqual(new[]{"source"})&&p[0].IntegrityChecked,"Heading or source link lost");
        Assert(StructuralRetelling.Headings(book,task with{Required=["event"]})==null,"Required narrative bypassed");
        Assert(StructuralRetelling.Headings(book,task with{Slices=[new("source",0,text.Length,[])]})==null,"Mixed narrative bypassed");
        Assert(StructuralRetelling.Headings(book,task with{Slices=[new("source",1,split,[])]})==null,"Cut heading accepted");
        return Task.CompletedTask;
    });
    ResultStore.Write(Path.Combine(root,"structural-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;
}
if(args.Contains("--power-only")){
    await Test("power_hold_is_idempotent_and_released",()=>{
        var flags=new List<uint>();using(var power=new ProcessingPower(f=>{flags.Add(f);return 0x80000000;})){
            power.SetBusy(true);power.SetBusy(true);power.SetBusy(false);power.SetBusy(false);power.SetBusy(true);
        }
        Assert(flags.SequenceEqual(new uint[]{0x80000001,0x80000000,0x80000001,0x80000000}),"Power hold duplicated or leaked");return Task.CompletedTask;
    });
    await Test("power_failed_acquire_is_retried",()=>{
        int calls=0;using(var power=new ProcessingPower(_=>++calls==1?0u:0x80000000u)){power.SetBusy(true);power.SetBusy(true);}
        Assert(calls==3,"Failed acquisition was retained or successful acquisition not released");return Task.CompletedTask;
    });
    ResultStore.Write(Path.Combine(root,"power-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;
}
if(args.Contains("--accounting-only")){await AccountingChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"accounting-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--stage-edit-only")){await StageEditChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"stage-edit-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--rating-recovery-only")){await RatingRecoveryChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"rating-recovery-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--pipeline-ui-only")){await ProcessingHistoryChecks.Run(Test,Assert);await StageModelChecks.Run(root,Test,Assert);await WorkflowChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"pipeline-ui-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--workflow-only")){await WorkflowChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"workflow-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--training-live")){int i=Array.IndexOf(args,"--training-live");await AcceptanceChecks.Run(root,args[i+1],args[i+2],args[i+3],true,args.Length>i+4?args[i+4]:"about",args.Length>i+5?args[i+5]:null,args.Length>i+6?args[i+6]:"significance");return;}
if(args.Contains("--evidence-budget")){await EvidenceRecoveryChecks.Measure(root,args[Array.IndexOf(args,"--evidence-budget")+1]);return;}
if(args.Contains("--evidence-only")){int atEvidence=Array.IndexOf(args,"--evidence-only");await EvidenceRecoveryChecks.Run(root,Test,Assert,args.Length>atEvidence+1?args[atEvidence+1]:null);ResultStore.Write(Path.Combine(root,"evidence-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--understanding-live")){await UnderstandingLiveCheck.Run(root,args[Array.IndexOf(args,"--understanding-live")+1]);return;}
if(args.Contains("--context-hierarchy-only")){await ContextHierarchyChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"context-hierarchy-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--understanding-only")){await EventUnderstandingChecks.RunFixture(root,Test,Assert);ResultStore.Write(Path.Combine(root,"understanding-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--acceptance-live")){int acceptanceAt=Array.IndexOf(args,"--acceptance-live");await AcceptanceChecks.Run(root,args[acceptanceAt+1],args[acceptanceAt+2],args[acceptanceAt+3]);return;}
if(args.Contains("--library-benchmark")){
    string source=Path.GetFullPath(args[Array.IndexOf(args,"--library-benchmark")+1]);
    var clock=System.Diagnostics.Stopwatch.StartNew();var scanned=LibraryCatalog.Scan(source);long scanMs=clock.ElapsedMilliseconds;
    clock.Restart();var indexed=LibraryCatalog.LoadIndex(source);long indexMs=clock.ElapsedMilliseconds;
    bool same=scanned.Books.Select(b=>b.Id).Order().SequenceEqual(indexed.Books.Select(b=>b.Id).Order())&&scanned.Variants.Select(v=>v.Id).Order().SequenceEqual(indexed.Variants.Select(v=>v.Id).Order());
    ResultStore.Write(Path.Combine(root,"library-benchmark.json"),new{ScanMs=scanMs,IndexMs=indexMs,Books=indexed.Books.Length,Variants=indexed.Variants.Length,SameEntries=same,Warnings=indexed.Warnings});
    Console.WriteLine($"Library: scan {scanMs} ms; index {indexMs} ms; same entries: {same}");Environment.ExitCode=same?0:1;return;
}
if(args.Contains("--storage-benchmark")){
    string source=Path.GetFullPath(args[Array.IndexOf(args,"--storage-benchmark")+1]);
    var watch=System.Diagnostics.Stopwatch.StartNew();var measuredGraph=ResultStore.Read<EventGraph>(source);long legacyReadMs=watch.ElapsedMilliseconds;
    string target=Path.Combine(root,"normalized","events.json");watch.Restart();ResultStore.Write(target,measuredGraph);long writeMs=watch.ElapsedMilliseconds;
    watch.Restart();var restored=ResultStore.Read<EventGraph>(target);long normalizedReadMs=watch.ElapsedMilliseconds;
    bool same=JsonSerializer.Serialize(measuredGraph)==JsonSerializer.Serialize(restored);
    long tableBytes=new FileInfo(Path.Combine(root,"normalized","evidence.jsonl")).Length;
    var report=new{SourceBytes=new FileInfo(source).Length,NormalizedBytes=new FileInfo(target).Length,TableBytes=tableBytes,LegacyReadMs=legacyReadMs,NormalizedReadMs=normalizedReadMs,WriteMs=writeMs,SameGraph=same,Events=measuredGraph.Events.Length};
    ResultStore.Write(Path.Combine(root,"storage-benchmark.json"),report);Console.WriteLine(JsonSerializer.Serialize(report));Environment.ExitCode=same?0:1;return;
}
if(args.Contains("--export-library")){
    string source=Path.GetFullPath(args[Array.IndexOf(args,"--export-library")+1]);var index=Fb2Export.ConvertLibrary(source,LibraryCatalog.LoadIndex(source));
    ResultStore.Write(Path.Combine(root,"fb2-export.json"),new{Books=index.Books.Length,Retellings=index.Variants.Count(v=>v.ResultFile.Length>0&&v.Characters>0),index.Warnings});Console.WriteLine(JsonSerializer.Serialize(new{Books=index.Books.Length,Retellings=index.Variants.Count(v=>v.ResultFile.Length>0&&v.Characters>0),index.Warnings}));return;
}
if(args.Contains("--reader-library")){await Fb2ReaderChecks.VerifyLibrary(root,args[Array.IndexOf(args,"--reader-library")+1],Test,Assert);ResultStore.Write(Path.Combine(root,"reader-library-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--reader-only")){await Fb2ReaderChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"reader-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
await StageModelChecks.Run(root,Test,Assert);
if(args.Contains("--stage-models-only")){ResultStore.Write(Path.Combine(root,"stage-models-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
await ArchitectureChecks.Run(root,Test,Assert);
if(args.Contains("--architecture-only")){ResultStore.Write(Path.Combine(root,"architecture-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--executor-regression")){await PipelineOptimizationChecks.Run(root,Test,Assert);await JsonRecoveryChecks.Run(root,Test,Assert);await ProviderChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"executor-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
await ImprovementChecks.Run(root,Test,Assert);
if(args.Contains("--plan-volume-only")){await PlanVolumeChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"plan-volume-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--material-review-only")){await MaterialReviewChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"material-review-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--json-recovery-only")){await JsonRecoveryChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"json-recovery-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--restore-ui-only")){await RestoreResponsivenessChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"restore-ui-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--task0-only")){await Task0Checks();ResultStore.Write(Path.Combine(root,"task0-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--storage-concurrency-only")){await StorageConcurrencyChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"storage-concurrency-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--real-book-check")){await RealBookChecks.Run(root,args[Array.IndexOf(args,"--real-book-check")+1],args.Contains("--ui-only"));return;}
if(args.Contains("--optimization-benchmark")){await OptimizationBenchmarks.Run(root);return;}
if(args.Contains("--optimization-only")){await OptimizationChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"optimization-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--progress-only")){await ProcessingProgressChecks.Run(root,Test,Assert);await OutlineCompressionChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"progress-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--event-ui-only")){await EventViewPagingChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"event-ui-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--ui-workflow-only")){await WorkflowChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"ui-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--library-only")){await LibraryChecks.Run(root,Test,Assert);ResultStore.Write(Path.Combine(root,"library-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
await Fb2ReaderChecks.Run(root,Test,Assert);
await CheckParallel();
await PlanVolumeChecks.Run(root,Test,Assert);
await Task0Checks();
await OptimizationChecks.Run(root,Test,Assert);
await StorySpeedChecks.Run(root,Test,Assert);
async Task CheckParallel(){
    await Test("parallel_work_bounded_ordered_and_drained",async()=>{
        var gates=Enumerable.Range(0,8).Select(_=>new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        int active=0,peak=0,started=0;object sync=new();
        var first=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task=ParallelWork.Map(Enumerable.Range(0,8).ToArray(),4,async i=>{
            lock(sync){active++;peak=Math.Max(peak,active);if(++started==4)first.SetResult();}
            try{return await gates[i].Task;}finally{lock(sync)active--;}
        },default);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert(started==4,"Unbounded dispatch");
        for(int i=7;i>=0;i--)gates[i].SetResult(i);
        Assert((await task).SequenceEqual(Enumerable.Range(0,8))&&peak==4&&active==0,"Order/concurrency violated");
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int calls=0;
        var failed=ParallelWork.Map(new[]{0,1,2,3},2,async i=>{Interlocked.Increment(ref calls);if(i==0){await release.Task;return i;}throw new IOException("fixture");},default);
        Assert(!failed.IsCompleted&&calls==2,"Failure did not drain in-flight work or started extra jobs");release.SetResult();
        try{await failed;throw new Exception("Failure hidden");}catch(IOException){}
        Assert(calls==2,"Started work after failure");
        using var cancellation=new CancellationTokenSource();cancellation.Cancel();
        try{await ParallelWork.Map(new[]{1},4,_=>Task.FromResult(1),cancellation.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
        using var http=new HttpClient();using var gpt=new KinshipModel(http,"GPT API","test","");using var ollama=new KinshipModel(http,"Ollama","test","");
        Assert(gpt.Parallelism==4&&ollama.Parallelism==1,"Provider policy changed");
    });
}
void Assert(bool value,string why){if(!value)throw new Exception(why);}
async Task Task0Checks(){
    await StorageConcurrencyChecks.Run(root,Test,Assert);
    await StorageRecoveryChecks.Run(root,Test,Assert);
    await EmbeddingRecoveryChecks.Run(root,Test,Assert);
    await PipelineOptimizationChecks.Run(root,Test,Assert);
    await ImportFormattingChecks.Run(root,Test,Assert);
    await RestoreResponsivenessChecks.Run(root,Test,Assert);
}
async Task Test(string name,Func<Task> action){if(Array.IndexOf(args,"--test-name") is var filter && filter>=0 && args[filter+1]!=name)return;try{await action();reports.Add(new{name,Passed=true});Console.WriteLine("PASS "+name);}catch(Exception e){reports.Add(new{name,Passed=false,Error=e.ToString()});Console.WriteLine("FAIL "+name+" "+e);}}
if(args.Contains("--live-catalogs")){await ProviderChecks.LiveCatalogs(root);return;}
if(args.Contains("--json-repair-budget")){await JsonRecoveryChecks.MeasureSavedRequest(root,args[Array.IndexOf(args,"--json-repair-budget")+1]);return;}
if(args.Contains("--ollama-smoke")){await OllamaSmoke.Run(root);return;}
if(args.Contains("--ollama-retelling-start")){await OllamaSmoke.StartRetelling(root,args[Array.IndexOf(args,"--ollama-retelling-start")+1]);return;}
if(args.Contains("--ollama-retelling-replay")){await OllamaSmoke.StartRetelling(root,args[Array.IndexOf(args,"--ollama-retelling-replay")+1],replay:true);return;}
NarrativeChoice Choice(string id,string text,string[] covered,string[] needs,string[] problems)=>new(new(id,1,text,["s1"]),covered,needs,problems,true);
await Test("content_before_length",()=>{
    var result=RetellingVariantGate.Choose([[Choice("short","Он уехал.",[],[],["Причина потеряна"]),Choice("long","Из-за угрозы наводнения герой уехал, чтобы предупредить соседей.",["cause"],[],[])]],9,[]);
    Assert(result.Paragraphs.Single().VariantId=="long"&&result.Paragraphs.Single().IntegrityChecked,"Shorter incomplete text selected");return Task.CompletedTask;
});
await Test("dependencies_and_equal_length_states",()=>{
    var result=RetellingVariantGate.Choose([[Choice("a","Причина А.",["a"],[],[]),Choice("b","Причина Б.",["b"],[],[])],[Choice("end","Поэтому он уехал.",["end"],["b"],[])]],29,[]);
    Assert(result.Paragraphs[0].VariantId=="b"&&result.Paragraphs.All(p=>p.IntegrityChecked),"Coverage state lost on equal length");
    var invalid=RetellingVariantGate.Choose([[Choice("end","Поэтому он уехал.",["end"],["missing"],[])]],18,[]);
    Assert(!invalid.Paragraphs[0].IntegrityChecked&&invalid.IntegrityIssues.Length>0,"Missing premise silently accepted");return Task.CompletedTask;
});
await Test("audit_requires_actual_candidate_evidence",()=>{
    var requirement=new NarrativeObligation("r1","fact","Предупреждение получено.",[],[],0,"");
    var candidate=new NarrativeCandidate("v",1,"Он получил предупреждение — и ушёл.",["s1"]);
    var good=new VariantVerdict("v",[new("r1","present","Он получил предупреждение, и ушёл")],[],[]);
    Assert(RetellingVariantGate.Evaluate(candidate,good,[requirement],["r1"],["s1"]).Problems.Length==0,"Punctuation rejected");
    Assert(RetellingVariantGate.Evaluate(candidate,good with{Coverage=[new("r1","present","Он спас лодку")]},[requirement],["r1"],["s1"]).Problems.Length>0,"Fabricated evidence accepted");return Task.CompletedTask;
});

string[] fragments=["Анна увидела, что река поднялась. Она предупредила Бориса об опасности.\n","Получив предупреждение Анны, Борис отвёл детей на холм. Поэтому дети избежали затопления.\n","Позднее Анна и Борис вернулись к разрушенному дому. Они ещё не знали, удастся ли его восстановить.\n"];
string text=string.Concat(fragments);var structure=BookStructure.FromText(text);var book=new BookDocument("synthetic.txt","После дождя","Тест",text,"",structure.Paragraphs,structure.Boundaries);
int at=0;var chunks=fragments.Select((f,i)=>{int start=at;at+=f.Length;return new TextChunk(i+1,start,at,at,"test",null,f,[]);}).ToArray();
var work=StoryText.Plan(book,chunks);var people=new KinshipGraph(KinshipAnalysis.Version,ResultStore.BookId(book),"test","Fixture","fake",KinshipAnalysis.ChunkHash(chunks),3,3,true,[new("p1","Анна","female",[]),new("p2","Борис","male",[])],[],[]){ImportanceFinal=true};
var nodes=work.Select((w,i)=>new BookEvent("e"+(i+1),"Эпизод "+(i+1),w.Lines[0].Text,"actual","",[],[new("current","",EventEvidence.Get(book,chunks,w,[w.Lines[0].Sentence],"test"))])).ToArray();
var link=new EventLink("l1","e1","e2","cause","explicit","Предупреждение позволило увести детей.",EventEvidence.Get(book,chunks,work[1],work[1].Lines.Select(l=>l.Sentence).ToArray(),"test"));
var graph=new EventGraph(EventProtocol.Version,people.BookId,EventAnalysis.Fingerprint(people),people.ChunkHash,3,3,true,nodes,[link],nodes,[link],[],[],[],[]);
await EventUnderstandingChecks.Run(root,book,chunks,people,graph,Test,Assert);
if(args.Contains("--events-only")){await RemainingStageSpeedChecks.Run(root,book,chunks,people,graph,Test,Assert);ResultStore.Write(Path.Combine(root,"events-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--literary-only")){await LiteraryChecks.Run(root,Test,Assert,book,chunks,people,graph);await RemainingStageSpeedChecks.Run(root,book,chunks,people,graph,Test,Assert);ResultStore.Write(Path.Combine(root,"literary-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
if(args.Contains("--about-only")){await AboutChecks.Run(root,Test,Assert,book,chunks,people,graph);ResultStore.Write(Path.Combine(root,"about-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
async Task<RetellingResult> Run(string name,string mode,Fake fake,CancellationToken token=default,Action<RetellingResult>? update=null)=>await RetellingAnalysis.Run(book,chunks,Path.Combine(root,name),people,graph,"Fixture","fake",mode,fake,null,update,token);
await Test("later_revealed_cause_and_cycles",()=>{
    var cards=work.Select((w,i)=>new RetellingCard(w.Key,w,"", "",[new("f"+i,w.Lines[0].Text,i==2?75:25,"plot",["e"+(i+1)],w.Lines.Select(l=>l.Sentence).ToArray())],[])).ToArray();
    var late=new EventLink("late","e3","e1","cause","explicit","Причина раскрывается позднее.",nodes[2].Mentions[0].Evidence);
    var cyclic=graph with{Links=[late,new("back","e1","e3","motivation","ambiguous","Возможная обратная связь.",late.Evidence)]};
    var plan=RetellingPlanning.Build(cards,cyclic,text.Length)[0];Assert(plan.Tasks.SelectMany(t=>t.Facts).Contains("f2"),"Late cause omitted");
    var contract=RetellingContracts.Build(cards,plan.Tasks,cyclic);Assert(contract.Single(r=>r.Id=="link:late").Card==work[2].Key,"Cause revealed prematurely");return Task.CompletedTask;
});
await Test("all_modes_save_and_replay",async()=>{
    var fake=new Fake();foreach(string mode in RetellingProtocol.Modes.Where(m=>m!=QuickAbout.Mode)){var r=await Run("modes",mode,fake);Assert(r.Complete&&r.Integrity?.Passed==true,"Pipeline integrity failed for "+mode);Assert(ResultReadiness.TransitionsCurrent(r),"Stale transition after initial run "+mode+": "+JsonSerializer.Serialize(r.Parts.Select(p=>new{p.Key,p.PredecessorHash,Text=string.Join("\n\n",p.Paragraphs.Select(x=>x.Text))})));
        Assert(r.Parts.SelectMany(p=>p.Paragraphs).All(p=>p.IntegrityChecked),"Unverified paragraph published");int calls=fake.Calls;fake.Reject=true;var again=await Run("modes",mode,fake);fake.Reject=false;
        Assert(fake.Calls==calls&&JsonSerializer.Serialize(r)==JsonSerializer.Serialize(again),"Replay reran or changed results");ResultStore.Write(Path.Combine(root,mode+"-result.json"),r);
    }Assert(fake.Preparations==3,"Preparation repeated across modes");
});
await Test("graph_prerequisite_without_note_link",()=>{
    var cards=work.Select((w,i)=>new RetellingCard(w.Key,w,"","",[new("f"+i,w.Lines[0].Text,i==0?75:25,"plot",i==0?[]:["e"+(i+1)],w.Lines.Select(l=>l.Sentence).ToArray())],[])).ToArray();
    var plan=RetellingPlanning.Build(cards,graph,text.Length)[0];var contract=RetellingContracts.Build(cards,plan.Tasks,graph);
    Assert(plan.Tasks.Any(t=>t.Card==work[0].Key)&&contract.Any(r=>r.Id=="event:e1"&&r.Sources.Length>0),"Graph cause without a note disappeared");
    Assert(contract.Single(r=>r.Id=="link:l1").Dependencies.Contains("event:e1"),"Cause contract disconnected");return Task.CompletedTask;
});
await Test("tiny_length_budget_cannot_drop_required_tasks",()=>{
    var cards=work.Select(w=>new RetellingCard(w.Key,w,"","",[new("f:"+w.Key,w.Lines[0].Text,25,"plot",[],[w.Lines[0].Sentence])],[])).ToArray();
    var plan=RetellingPlanning.Build(cards,graph,1)[0];Assert(plan.Tasks.Length==cards.Length,"Small length allocation dropped mandatory content");return Task.CompletedTask;
});
await Test("reuse_legacy_preparation_without_modification",async()=>{
    string old=Path.Combine(root,"legacy","retelling",ResultStore.Hash(RetellingAnalysis.Fingerprint(people,graph,"retelling-v1")+"|Fixture|fake"),"preparation");Directory.CreateDirectory(old);
    string prepared=Path.Combine(RetellingAnalysis.Folder(Path.Combine(root,"modes"),people,graph,"Fixture","fake"),"preparation");
    foreach(string path in Directory.GetFiles(prepared,"*.json"))File.Copy(path,Path.Combine(old,Path.GetFileName(path)));
    var hashes=Directory.GetFiles(old).ToDictionary(p=>p,p=>ResultStore.Hash(File.ReadAllText(p)));
    var fake=new Fake{RejectPrepare=true};var r=await Run("legacy","25",fake);Assert(r.Complete&&fake.Preparations==0,"Legacy notes reprocessed");Assert(hashes.All(p=>p.Value==ResultStore.Hash(File.ReadAllText(p.Key))),"Legacy preparation changed");
});
await Test("cancel_during_final_audit_and_resume",async()=>{
    var fake=new Fake();using var cancel=new CancellationTokenSource();
    try{await Run("cancel","50",fake,cancel.Token,r=>{if(r.Completed>0&&r.Completed==r.Total)cancel.Cancel();});throw new Exception("No cancellation");}catch(OperationCanceledException)when(cancel.IsCancellationRequested){}
    int writes=fake.Writes;var r=await Run("cancel","50",fake);Assert(r.Complete&&r.Integrity?.Passed==true&&fake.Writes==writes,"Resume lost drafts or final checks");
});
await Test("rejected_plan_draft_keeps_one_revision_and_cached_replay",async()=>{
    var fake=new Fake{DenyCoverage=true};var r=await Run("rejected","25",fake);Assert(!r.Complete&&r.Integrity?.Passed==false&&r.Text.Length>0,"Invalid variants became a final success or text lost");
    int calls=fake.Calls;fake.Reject=true;var again=await Run("rejected","25",fake);Assert(!again.Complete&&again.Text==r.Text&&fake.Calls==calls,"Rejected draft spent another paid revision or changed text");
});
await Test("percentage_does_not_send_duplicate_final_requests",async()=>{
    var fake=new Fake{FailFinalOnce=true};var r=await Run("final-failure","25",fake);
    Assert(r.Complete&&fake.FailFinalOnce,"Obsolete final request was sent");int calls=fake.Calls;
    fake.Reject=true;await Run("final-failure","25",fake);Assert(fake.Calls==calls,"Completed result not reused");
});
await Test("whole_text_and_distant_cause_checked",async()=>{
    var paras=Enumerable.Range(1,12).Select(i=>new RetellingParagraph(string.Concat(Enumerable.Repeat($"Абзац {i}: герой действует осторожно и помнит предупреждение. ",18)),["s"]){IntegrityChecked=true,Covered=i==1?["a"]:i==12?["b","edge"]:[],Needs=[]}).ToArray();
    var r=new RetellingResult(RetellingProtocol.Version,"book","fp","75",14000,10500,1,1,false,[new("one","",10500,paras,[],true){IntegrityVerified=true}],[],[],[]);
    var contract=new[]{new NarrativeObligation("a","fact","Предупреждение.",[],[],0,""),new("b","fact","Уход.",[],[],0,""),new("edge","cause","Уход вследствие предупреждения.",["a","b"],[],0,"")};
    var fake=new Fake{DistantProblem=true};var report=await RetellingFinalAudit.Run(r,contract,Path.Combine(root,"distant"),(stage,system,input)=>fake.ExtractAsync(system,JsonSerializer.Serialize(input),default),default,null);
    Assert(report.Complete&&!report.Passed&&report.ParagraphsChecked==12,"Whole text not audited");Assert(fake.SawDistantEndpoints&&report.Checks.Any(c=>c.Kind=="synthesis"),"Remote causal endpoints/global synthesis not checked");
});
await Test("percentage_final_uses_material_policy",async()=>{
    var fake=new Fake{MalformedFinalOnce=true};var r=await Run("malformed-final","25",fake);
    Assert(r.Complete&&r.IntegrityPolicy==MaterialRetellingReview.Policy&&fake.MalformedFinalOnce,"Old final protocol still in use");
});
await Test("plan_final_semantic_rejection_cannot_mark_complete",async()=>{
    var fake=new Fake{FinalProblem=true};var r=await Run("final-rejected","25",fake);
    Assert(!r.Complete&&r.Integrity is {Complete:true,Passed:false},"Completed audit mistaken for successful audit");
    int calls=fake.Calls;fake.Reject=true;var replay=await Run("final-rejected","25",fake);
    Assert(!replay.Complete&&replay.Text==r.Text&&fake.Calls==calls,"Rejected final check paid again");
});
await Test("plan_fragment_review_failure_resumes_without_rewriting",async()=>{
    var fake=new Fake{FailReviewOnce=true};
    try{await Run("fragment-review","50",fake);throw new Exception("Missing review failure");}catch(IOException){}
    int writes=fake.Writes;
    var r=await Run("fragment-review","50",fake);
    Assert(r.Complete&&r.Integrity?.Passed==true&&fake.Writes>=writes,"Review did not resume");
});
await Test("plan_literary_migrates_old_result_and_reuses_notes",async()=>{
    string data=Path.Combine(root,"plan-literary");var fake=new Fake();var old=await Run("plan-literary","25",fake);
    string folder=RetellingAnalysis.Folder(data,people,graph,"Fixture","fake");
    ResultStore.Write(Path.Combine(folder,"about","result.json"),old with{Mode="about",Target=5500});
    int prepared=fake.Preparations;fake.OverlongLiterary=true;
    var r=await Run("plan-literary","about",fake);
    Assert(r.Complete&&r.Version==LiteraryAbout.Version&&r.Actual>6000&&fake.Preparations==prepared,"Legacy synopsis accepted, length enforced, or notes regenerated");
    Assert(Directory.GetFiles(Path.Combine(folder,"about","history"),"*.json").Length==1,"Prior synopsis lost");
    int calls=fake.Calls;fake.Reject=true;var replay=await Run("plan-literary","about",fake);
    Assert(replay.Text==r.Text&&fake.Calls==calls,"Literary cached result regenerated");
});
await Test("plan_about_ignores_structural_cards_without_facts",async()=>{
    string text="***\nАнна вернулась домой.\n";var structure=BookStructure.FromText(text);
    var b=new BookDocument("separator.txt","Test","Test",text,"",structure.Paragraphs,structure.Boundaries);
    TextChunk[] pieces=[new(1,0,4,4,"test",null,text[..4],[]),new(2,4,text.Length,text.Length,"test",null,text[4..],[])];
    var p=people with{BookId=ResultStore.BookId(b),ChunkHash=KinshipAnalysis.ChunkHash(pieces)};
    var e=graph with{BookId=p.BookId,ChunkHash=p.ChunkHash,CharacterFingerprint=EventAnalysis.Fingerprint(p),Events=[],Links=[],Sources=[],SourceLinks=[]};
    var r=await RetellingAnalysis.Run(b,pieces,Path.Combine(root,"plan-separator"),p,e,"Fixture","fake","about",new Fake(),null,null,default);
    Assert(r.Complete&&r.Version==LiteraryAbout.Version,"Empty structural card broke literary overview");
});
await Test("plan_paid_preparation_survives_prompt_line_endings",async()=>{
    var fake=new Fake();await Run("plan-newlines","25",fake);
    string folder=RetellingAnalysis.Folder(Path.Combine(root,"plan-newlines"),people,graph,"Fixture","fake");
    foreach(string path in Directory.GetFiles(Path.Combine(folder,"requests"),"prepare-*.request.json")){
        using var d=JsonDocument.Parse(File.ReadAllText(path));var root=d.RootElement;
        string prefix=path[..^".request.json".Length],stage=Path.GetFileName(prefix)[..^17];
        string cacheInput=root.TryGetProperty("CacheInput",out var original)&&original.ValueKind==JsonValueKind.String?original.GetString()!:root.GetProperty("Input").GetString()!;
        string hash=ResultStore.Hash(root.GetProperty("System").GetString()!.ReplaceLineEndings("\r\n")+"\n"+cacheInput);
        string target=Path.Combine(folder,"requests",stage+"-"+hash[..16]+".response.json");
        if(target!=prefix+".response.json")File.Move(prefix+".response.json",target,true);
    }
    foreach(string path in Directory.GetFiles(Path.Combine(folder,"preparation"),"*.json").Where(p=>Path.GetFileName(p)!="work.json"))File.Delete(path);
    File.Delete(Path.Combine(folder,"25","result.json"));fake.Reject=true;
    var result=await Run("plan-newlines","25",fake);Assert(result.Complete,"Line endings invalidated paid response cache");
});
await RemainingStageSpeedChecks.Run(root,book,chunks,people,graph,Test,Assert);
if(args.Contains("--plan-only")){ResultStore.Write(Path.Combine(root,"plan-verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;return;}
await AboutChecks.Run(root,Test,Assert,book,chunks,people,graph);
await SignificanceChecks.Run(root,book,chunks,people,graph,Test,Assert);
await LiteraryChecks.Run(root,Test,Assert,book,chunks,people,graph);
await JsonRecoveryChecks.Run(root,Test,Assert);
await TokenCounterChecks.Run(root,Test,Assert);
await ProviderChecks.Run(root,Test,Assert);
ResultStore.Write(Path.Combine(root,"fixture-book.json"),book);ResultStore.Write(Path.Combine(root,"fixture-people.json"),people);ResultStore.Write(Path.Combine(root,"fixture-events.json"),graph);
await LibraryChecks.Run(root,Test,Assert);
ResultStore.Write(Path.Combine(root,"verification.json"),reports);Environment.ExitCode=reports.Any(r=>JsonSerializer.Serialize(r).Contains("\"Passed\":false"))?1:0;

class Fake:IKinshipModel
{
    public int Calls,Preparations,Writes;public bool Reject,DenyCoverage,DistantProblem,SawDistantEndpoints,FailFinalOnce,MalformedFinalOnce,RejectPrepare,FinalProblem,FailReviewOnce,OverlongLiterary;
    static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    public Task<int> CountAsync(string system,string input,CancellationToken token)=>Task.FromResult(1000);
    public Task<string> ExtractAsync(string system,string input,CancellationToken token){
        token.ThrowIfCancellationRequested();if(Reject)throw new Exception("Unexpected replay call");Calls++;using var doc=JsonDocument.Parse(input);var d=doc.RootElement;string Out(object x)=>JsonSerializer.Serialize(x,Json);
        if(system==JsonResponseRecovery.Instructions)return Task.FromResult("{}"); // Missing audit content cannot be invented by a format repair.
        if(system.StartsWith("BOOK_SIGNIFICANCE_LITERARY_")){if(system==LiteraryAbout.WritePrompt)Writes++;return Task.FromResult(LiteraryChecks.Reply(system,d,overlong:OverlongLiterary));}
        if(system==MaterialRetellingReview.Prompt||system==PlanCoverage.ReviewPrompt){if(FailReviewOnce){FailReviewOnce=false;throw new IOException("Transient material review failure");}return Task.FromResult(MaterialReviewChecks.ModelReply(d,DenyCoverage,FinalProblem));}
        if(system==PlanCoverage.Prompt){var coverageNotes=d.GetProperty("notes").EnumerateArray().Select(n=>n.GetProperty("Id").GetString()!).ToArray();return Task.FromResult(Out(new PlanCoverageReply(d.GetProperty("events").EnumerateArray().Select(e=>new PlanEventCoverage(e.GetProperty("Id").GetString()!,"covered",coverageNotes.Take(1).ToArray(),"Смысл представлен исходной заметкой тестового сценария.")).ToArray(),[],[])));}
        if(system==RetellingProtocol.Prepare){if(RejectPrepare)throw new Exception("Preparation repeated");Preparations++;var lines=d.GetProperty("current").EnumerateArray().ToArray();int sentence=lines[0].GetProperty("sentence").GetInt32();int e=(sentence-1)/2+1;
            return Task.FromResult(Out(new RetellingCardReply("Эпизод","",[new("f1",string.Join(" ",lines.Select(l=>l.GetProperty("text").GetString())),e==1?75:25,"plot",["e"+e],lines.Select(l=>l.GetProperty("sentence").GetInt32()).ToArray())])));}
        if(system==RetellingIntegrityProtocol.Outline)return Task.FromResult(Out(new{requiredNotes=d.GetProperty("notes").EnumerateArray().Take(12).Select(n=>n.GetProperty("id").GetString()).ToArray()}));
        if(system==RetellingIntegrityProtocol.Audit){var req=d.GetProperty("requirements").EnumerateArray().Select(r=>r.GetProperty("id").GetString()!).ToArray();
            return Task.FromResult(Out(new VariantAudit(d.GetProperty("candidates").EnumerateArray().Select(c=>new VariantVerdict(c.GetProperty("id").GetString()!,req.Select(id=>new VariantCoverage(id,DenyCoverage?"missing":"present",c.GetProperty("text").GetString()!)).ToArray(),[],[])).ToArray())));}
        if(system==RetellingIntegrityProtocol.Final){if(MalformedFinalOnce){MalformedFinalOnce=false;return Task.FromResult("{}");}if(FailFinalOnce){FailFinalOnce=false;throw new IOException("Temporary check failure");}string kind=d.GetProperty("kind").GetString()!;if(kind=="distant_causal_links"){
                var nums=d.GetProperty("passages").EnumerateArray().Select(p=>p.GetProperty("Number").GetInt32()).ToArray();SawDistantEndpoints|=nums.Contains(1)&&nums.Contains(12);
            }
            return Task.FromResult(Out(new CoherenceReply("Герои получили предупреждение, действовали осторожно; дальнейший исход остаётся открытым.",(FinalProblem||DistantProblem&&kind=="distant_causal_links")?[new("error",[1,12],"Между удалёнными эпизодами потеряно объяснение.",["edge"])]:[])));}
        if(system==RetellingProtocol.Review){if(FailReviewOnce){FailReviewOnce=false;throw new IOException("Transient fragment review failure");}return Task.FromResult(Out(new RetellingReview([])));}
        if(system.StartsWith("BOOK_RETELLING_REPAIR")){
            if(d.TryGetProperty("volume",out _)){
                int target=d.GetProperty("outputTarget").GetInt32();var original=d.GetProperty("original");
                var ids=original.GetProperty("source").EnumerateArray().Take(1).Select(x=>x.GetProperty("id").GetString()).ToArray();
                return Task.FromResult(Out(new{paragraphs=new[]{new{text=new string('я',Math.Max(1,target-1))+".",sources=ids}}}));
            }
            d=d.GetProperty("original");
        }else Writes++;
        var notes=d.GetProperty("selectedNotes").EnumerateArray().ToDictionary(n=>n.GetProperty("Id").GetString()!,n=>n.GetProperty("Text").GetString()!);
        var paragraphs=d.GetProperty("paragraphPlan").EnumerateArray().Select(p=>{var ids=p.GetProperty("requiredNotes").EnumerateArray().Select(n=>n.GetString()!).ToArray();string text=string.Join(" ",ids.Select(id=>notes[id]));if(text.Length==0)text="Обстановка остаётся неопределённой.";return new{text,sources=ids.Length>0?ids:notes.Keys.Take(1).ToArray()};}).ToArray();
        return Task.FromResult(Out(new{paragraphs}));
    }
}
