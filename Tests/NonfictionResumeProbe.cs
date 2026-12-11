// Воспроизводит продолжение конкретного сохранённого научно-популярного запуска. Позволяет исследовать
// частичную работу в заданном каталоге.

using BookForm;

static class NonfictionResumeProbe
{
    internal static async Task Run(string output, string source, string bookId)
    {
        var book = ResultStore.Read<BookDocument>(Path.Combine(source, "books", bookId, "book.json"));
        string folder = NonfictionWork.Workspace(source, book, NonfictionGraphPipeline.Hybrid);
        var before = PaidFiles(folder);
        string drafts = Path.Combine(folder, "working", "drafts");
        var beforeDrafts = Directory.GetFiles(drafts, "*.json").ToDictionary(path => Path.GetFileName(path)!, File.ReadAllText);
        var progress = new List<ProcessingProgress>();
        int attempted = 0;
        var reader = new NonfictionGraphChecks.SemanticFixture((_, _) => throw new Exception("No local model calls allowed in replay probe."));
        var prep = new NonfictionGraphPipeline.Preparation("text-embedding-qwen3-embedding-8b", new ChunkSettings(),
            (_, _) => throw new Exception("Draft resume must not rebuild embeddings."), reader,
            NonfictionLocalModel.EditorIdentity("gemma-4-12b-it-qat"))
        { Literary = true, WriterIdentity = StageModels.Luna };
        var result = await NonfictionGraphPipeline.Run(source, book, NonfictionGraphPipeline.Hybrid, .10m,
            (_, _, _, _, _, _, _) => { attempted++; throw new Exception("No new paid requests allowed in replay probe."); },
            default, preparation: prep, stage: NonfictionWorkStage.Draft,
            measured: new NonfictionWork.Progress<ProcessingProgress>(progress.Add));
        var after = PaidFiles(folder);
        bool samePaid = before.Count == after.Count && before.All(p => after.GetValueOrDefault(p.Key) == p.Value);
        bool keptDrafts = beforeDrafts.All(p => File.ReadAllText(Path.Combine(drafts, p.Key!)) == p.Value);
        var status = result.Nonfiction?.GraphRun?.RunStatus;
        var report = new { book.Title, OriginalDrafts = beforeDrafts.Count,
            RestoredDrafts = progress.FirstOrDefault(p => p.Total > 0)?.Completed,
            PaidFilesUnchanged = samePaid, DraftsUnchanged = keptDrafts, NewPaidRequests = attempted,
            Status = status, Budget = status?.BudgetText };
        ResultStore.Write(Path.Combine(output, "current-book-resume.json"), report);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        if (!samePaid || !keptDrafts || attempted != 0 || status?.StopCode != "budget")
            throw new Exception("Current-book replay did not preserve paid work or did not pass the false context refusal.");

        static Dictionary<string, string> PaidFiles(string folder) => Directory.GetFiles(Path.Combine(folder, "graph-requests"), "*.json")
            .ToDictionary(path => Path.GetFileName(path)!, path => ResultStore.Hash(File.ReadAllText(path)))!;
    }
}
