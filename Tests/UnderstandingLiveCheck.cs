// Прогоняет смысловой разбор событий на переданной книге. Результаты живого запуска помещаются в
// указанный каталог для дальнейшей сверки.

using BookForm;
using System.Text.Json;

// Explicit user-requested live run. Never calls extraction of events/characters.
static class UnderstandingLiveCheck
{
    public static async Task Run(string output, string eventFolder)
    {
        eventFolder = Path.GetFullPath(eventFolder);
        string chunkFolder = Directory.GetParent(eventFolder)!.Parent!.FullName;
        string bookFolder = Directory.GetParent(chunkFolder)!.Parent!.FullName;
        string data = Directory.GetParent(bookFolder)!.Parent!.FullName;
        using var processing = new FileStream(Path.Combine(data, "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var runLock = new FileStream(Path.Combine(eventFolder, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var book = ResultStore.Read<BookDocument>(Path.Combine(bookFolder, "book.json"));
        var people = ResultStore.Read<KinshipGraph>(Path.Combine(eventFolder, "characters.json"));
        var graph = ResultStore.Read<EventGraph>(Path.Combine(eventFolder, "events.json"));
        var plan = ResultStore.Read<StoryWork[]>(Path.Combine(eventFolder, "plan.json"));
        var chunks = Chunking.LoadChunks(chunkFolder, book);
        if (graph.Completed != graph.Total || graph.Total != plan.Length) throw new InvalidDataException("Source extraction is incomplete; live check will not restart it.");
        var profile = ResultStore.Read<StageModelProfile>(Path.Combine(eventFolder, "model-profile.json"));
        string key = File.ReadAllText(Path.Combine(Directory.GetParent(data)!.FullName, "key.txt")).Trim();
        if (key.Length == 0) throw new InvalidDataException("Existing key file is empty.");
        string cache = Path.Combine(data, "stage-request-cache");
        int before = Directory.GetFiles(cache, "*.response.json", SearchOption.AllDirectories).Length;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        await using var model = new StageModelRouter(http, profile, key, cache);
        Console.WriteLine($"START {book.Title}; completed={graph.Completed}/{graph.Total}; events={graph.Events.Length}; extraction=disabled");
        var report = await EventUnderstanding.Run(book, chunks, people, graph, plan, eventFolder, model,
            new Messages(), CancellationToken.None);
        report = await EventUnderstandingGrounding.Run(book, graph, report, eventFolder, model, new Messages(), CancellationToken.None);
        string history = Path.Combine(eventFolder, "history", "events-before-understanding-" + ResultStore.Hash(JsonSerializer.Serialize(graph)) + ".json");
        if (!File.Exists(history)) ResultStore.Write(history, graph);
        ResultStore.Write(Path.Combine(eventFolder, "events.json"), graph with { Understanding = report, Complete = true });
        ResultStore.Write(Path.Combine(output, "understanding.json"), report);
        ResultStore.Write(Path.Combine(output, "run.json"), new { book.Title, graph.Completed, graph.Total, Events = graph.Events.Length,
            NewResponses = Directory.GetFiles(cache, "*.response.json", SearchOption.AllDirectories).Length - before,
            ExtractionRequests = 0, report.Complete, Conclusions = report.Conclusions.Length, Questions = report.Questions.Length, Checks = report.Checks.Length });
        Console.WriteLine($"COMPLETE conclusions={report.Conclusions.Length}; questions={report.Questions.Length}; checks={report.Checks.Length}");
    }
    sealed class Messages : IProgress<string> { public void Report(string text) => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + text); }
}
