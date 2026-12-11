// Хранит состояние выполнения для рабочего стола. Прогресс, квитанции и ошибки относятся к конкретному
// рецепту запуска и его этапам.

using System.Diagnostics;

namespace BookForm;

internal sealed record MelloStage(string Title, double Seconds, int Requests, decimal Dollars, int Unpriced)
{
    public int PaidRequests { get; init; }
    public int Done { get; init; }
    public int Total { get; init; }
    public string Unit { get; init; } = "частей";
    public string Status { get; init; } = "Ожидает";
    public string? Phase { get; init; }
    public int? CoveredCharacters { get; init; }
    public int? InputCharacters { get; init; }
    public int? OutputCharacters { get; init; }
    public double? RemainingSeconds { get; init; }
    public string Time => BookSettingsForm.DurationText(Seconds);
    public string Money => (Unpriced > 0 ? "от " : "") + Dollars.ToString("0.000000");
}
internal sealed record MelloRecipe(string BookId, string Kind, int Method, string Mode, bool? Fast,
    int Profile, int Limit, string Writer, int Share, int FragmentSize, int Illustrations, string Edition,
    Dictionary<string, string>? ModelOverrides = null);
internal sealed record MelloRun(string Id, MelloRecipe Recipe, DateTimeOffset Started, DateTimeOffset Updated,
    string State, string Message, int Done, int Total, MelloStage[] Stages, string? Variant = null, string? ActiveStage = null)
{
    public int SourceCharacters { get; init; }
    public int AutomaticRestarts { get; init; }
    public MelloRequest[] RequestsInFlight { get; init; } = [];
}
internal sealed record MelloRequest(string Model, string Operation, double Seconds, int Characters);

// The async scope follows the job into its parallel workers. Count transport sends, including retries,
// and attribute a reply to the stage in which its request started, even if the UI has moved on.
internal sealed class MelloMeter : IDisposable
{
    private static readonly AsyncLocal<MelloMeter?> scope = new();
    internal static MelloMeter? Current => scope.Value;
    private readonly MelloMeter? previous;
    private readonly object gate = new();
    private readonly Dictionary<string, MelloStage> stages = new();
    private readonly Dictionary<string, string> awaitingPrice = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly MelloRecipe recipe;
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    private string stage = "Подготовка", message = "Подготовка";
    private readonly Dictionary<string, (MelloRequest Request, double Started)> inFlight = new();
    private readonly int sourceCharacters;
    private double since;
    private (int Done, double At)? baseline;
    internal Exception? AttemptFailure { get; set; }
    internal int AutomaticRestarts { get; set; }
    internal int PaidRequests { get { lock (gate) return stages.Values.Sum(row => row.PaidRequests); } }

    internal static void NoteFailure(Exception error)
    {
        if (Current is { } meter) meter.AttemptFailure = error;
    }

    internal MelloMeter(MelloRecipe recipe, int sourceCharacters = 0, IEnumerable<string>? titles = null)
    {
        this.recipe = recipe;
        this.sourceCharacters = sourceCharacters;
        previous = scope.Value;
        scope.Value = this;
        var sequence = titles?.Distinct().ToArray() ?? [];
        stage = sequence.FirstOrDefault() ?? stage;
        stages[stage] = new(stage, 0, 0, 0, 0) { Status = "В работе" };
        foreach (string title in sequence)
            stages.TryAdd(title, new(title, 0, 0, 0, 0));
    }

    // Связывает квитанцию реального обращения с активным этапом. Именно эта связь нужна для отображения
    // запросов и денег в разрезе стадий.
    internal (string Run, string Book, string Stage) ReceiptContext()
    {
        lock (gate) return (id,recipe.BookId,stage);
    }

    internal void Report(string title, string detail, int? completed = null, int? maximum = null,
        string? unit = null, string? phase = null)
    {
        lock (gate)
        {
            if (stage != title)
            {
                var prior = stages[stage];
                var now = clock.Elapsed.TotalSeconds;
                stages[stage] = prior with
                {
                    Seconds = prior.Seconds + now - since,
                    Status = prior.Status == "В работе" ? "Готов" : prior.Status
                };
                stage = title;
                since = now;
                baseline = null;
                stages.TryAdd(title, new(title, 0, 0, 0, 0));
                stages[title] = stages[title] with { Status = "В работе" };
            }
            message = detail;
            var s = stages[stage];
            if (phase != null && phase != s.Phase ||
                completed == 0 && maximum > 0 && s.Done == s.Total && s.Total > 0)
            {
                s = s with { Done = 0, Total = 0, Phase = phase, CoveredCharacters = null, InputCharacters = null };
                baseline = null;
            }
            int total = maximum > 0 ? maximum.Value : s.Total;
            int done = Math.Max(s.Done, completed ?? 0);
            stages[stage] = s with { Done = total > 0 ? Math.Min(done, total) : done, Total = total, Unit = unit ?? s.Unit };
        }
    }

    internal void Detail(string detail, int? completed = null, int? maximum = null)
    {
        lock (gate) Report(stage, detail, completed, maximum);
    }

    internal void Finish(string title, bool saved)
    {
        lock (gate)
        {
            var s = stages.GetValueOrDefault(title) ?? new(title, 0, 0, 0, 0);
            stages[title] = s with { Done = s.Total, Status = saved ? "Из сохранённого" : "Готов" };
        }
    }

    internal void Volume(int? input = null, int? covered = null, int? output = null, bool final = false)
    {
        lock (gate)
        {
            var s = stages[stage];
            stages[stage] = s with
            {
                InputCharacters = input ?? s.InputCharacters,
                CoveredCharacters = covered.HasValue ? Math.Max(s.CoveredCharacters ?? 0, covered.Value) : s.CoveredCharacters,
                OutputCharacters = output.HasValue && !final ? Math.Max(s.OutputCharacters ?? 0, output.Value) : output ?? s.OutputCharacters
            };
        }
    }

    internal void Sent(string path, bool paid, string? model = null, string? operation = null)
    {
        lock (gate)
        {
            var s = stages[stage];
            double now = clock.Elapsed.TotalSeconds;
            if (s.Total > 0) baseline ??= (s.Done, now);
            stages[stage] = s with { Requests = s.Requests + 1, PaidRequests = s.PaidRequests + (paid ? 1 : 0), Unpriced = s.Unpriced + (paid ? 1 : 0) };
            if (paid) awaitingPrice[path] = stage;
            if (!string.IsNullOrEmpty(model)) inFlight[path] = (new(model, operation ?? "", 0, 0), now);
        }
    }

    internal IDisposable TrackRequest(string path) => new RequestScope(this, path);
    private sealed class RequestScope(MelloMeter meter, string path) : IDisposable
    {
        public void Dispose() { lock (meter.gate) meter.inFlight.Remove(path); }
    }

    internal void Stream(string path, int characters)
    {
        lock (gate)
            if (inFlight.TryGetValue(path, out var running))
                inFlight[path] = (running.Request with { Characters = characters }, running.Started);
    }

    internal void Charge(string path, decimal? amount)
    {
        lock (gate)
        {
            if (amount == null || !awaitingPrice.Remove(path, out var key)) return;
            var s = stages[key];
            stages[key] = s with { Dollars = s.Dollars + amount.Value, Unpriced = s.Unpriced - 1 };
        }
    }

    internal MelloRun Snapshot(string state = "Выполняется", string? detail = null, string? variant = null)
    {
        lock (gate)
        {
            var current = stages[stage];
            double now = clock.Elapsed.TotalSeconds;
            double? remaining = null;
            if (state == "Выполняется" && current.Status == "В работе" && baseline is { } sample &&
                current.Done - sample.Done >= 2 && current.Total > current.Done && now - sample.At >= 3)
                remaining = Math.Min(TimeSpan.FromDays(365).TotalSeconds,
                    (now - sample.At) / (current.Done - sample.Done) * (current.Total - current.Done));
            var rows = stages.Values.Select(s => s.Title == stage ? s with
            {
                Seconds = s.Seconds + now - since,
                RemainingSeconds = remaining,
                Status = s.Status != "В работе" ? s.Status : state == "Готов" ? "Готов" : state == "Выполняется" ? s.Status : state
            } : s).ToArray();
            var live = state == "Выполняется" ? inFlight.Values.Select(r => r.Request with { Seconds = now - r.Started }).ToArray() : [];
            return new(id, recipe, started, DateTimeOffset.UtcNow, state, detail ?? message, current.Done, current.Total, rows, variant, stage)
            { SourceCharacters = sourceCharacters, RequestsInFlight = live, AutomaticRestarts = AutomaticRestarts };
        }
    }

    public void Dispose() { clock.Stop(); scope.Value = previous; }
}

internal static class MelloRunHistory
{
    private static string Folder(string root, string book) =>
        LibraryCatalog.Resolve(root, Path.Combine("books", book, "desktop-runs"));
    internal static void Save(string root, MelloRun run) =>
        ResultStore.Write(Path.Combine(Folder(root, run.Recipe.BookId), run.Id + ".json"), run);

    internal static MelloRun? Latest(string root, string book)
    {
        string dir = Folder(root, book);
        if (!Directory.Exists(dir)) return null;
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                var run = ResultStore.Read<MelloRun>(file.FullName);
                if (run.Recipe?.BookId == book && run.Stages != null)
                    return run.State == "Выполняется" ? run with { State = "Прервано" } : run;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException)
            { AppLog.Write("desktop.history.read.failed", error: e); }
        }
        return null;
    }
}
