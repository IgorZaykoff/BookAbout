// Связывает обращения Luna с книгой и текущим запуском. При открытии книги восстанавливает накопленные
// расходы, включая операции прежних сеансов.

using System.Text.Json;

namespace BookForm;

internal sealed record LunaSpend(decimal Usd, int Unknown, int Pending)
{
    internal static LunaSpend Empty { get; } = new(0, 0, 0);
    internal LunaSpend Add(LunaSpend other) => new(Usd + other.Usd, Unknown + other.Unknown, Pending + other.Pending);
}

internal sealed record BookLunaSpend(LunaSpend Run, LunaSpend Book);

internal sealed class BookLunaAccounting : IDisposable
{
    private static readonly AsyncLocal<BookLunaAccounting?> Current = new();
    private static readonly AsyncLocal<BookLunaAccounting?> Fiction = new();
    private readonly AsyncLocal<BookLunaAccounting?> slot;
    private readonly BookLunaAccounting? previous;
    private readonly string folder, file;
    private readonly IProgress<BookLunaSpend> progress;
    private readonly object gate = new();
    private LunaSpend? prior;
    private LunaSpend run = LunaSpend.Empty;

    internal BookLunaAccounting(string bookFolder, IProgress<BookLunaSpend> progress, bool showImmediately, bool fiction = false)
    {
        slot = fiction ? Fiction : Current;
        folder = Path.Combine(bookFolder, fiction ? "fiction-api-cost" : "luna-cost");
        file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
        this.progress = progress;
        previous = slot.Value;
        slot.Value = this;
        if (showImmediately) Publish();
    }

    internal static Attempt? Start(string model) => model == StageModels.Luna && Current.Value is { } scope
        ? new Attempt(scope, model) : null;

    internal static Attempt? StartFiction(string model) => Fiction.Value is { } scope ? new Attempt(scope, model) : null;

    // Восстанавливает накопленный расход по уже записанным обращениям. Новая операция должна пополнить
    // историю книги с сохранением прежней суммы.
    internal static LunaSpend? RestoreBook(string bookFolder, bool fiction = false)
    {
        string folder = Path.Combine(bookFolder, fiction ? "fiction-api-cost" : "luna-cost");
        return Directory.Exists(folder) ? ReadHistory(folder) : null;
    }

    private void Record(int pending, int unknown, decimal usd = 0)
    {
        lock (gate)
        {
            prior ??= ReadHistory(folder);
            run = new(run.Usd + usd, run.Unknown + unknown, run.Pending + pending);
            try { ResultStore.Write(file, run); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AppLog.Write("luna.book.cost.save.failed", error: error); }
            Publish();
        }
    }

    private void Publish()
    {
        prior ??= ReadHistory(folder);
        progress.Report(new(run, prior.Add(run)));
    }

    private static LunaSpend ReadHistory(string folder)
    {
        var total = LunaSpend.Empty;
        try
        {
            if (Directory.Exists(folder))
                foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
                {
                    try
                    {
                        var saved = ResultStore.Read<LunaSpend>(path);
                        total = total.Add(new(saved.Usd, saved.Unknown + saved.Pending, 0));
                    }
                    catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
                    { total = total.Add(new(0, 1, 0)); AppLog.Write("luna.book.cost.read.failed", error: error); }
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { total = total.Add(new(0, 1, 0)); AppLog.Write("luna.book.cost.read.failed", error: error); }
        return total;
    }

    public void Dispose() => slot.Value = previous;

    internal sealed class Attempt : IDisposable
    {
        private readonly BookLunaAccounting scope;
        private bool pending = true;

        private readonly string model;
        internal Attempt(BookLunaAccounting scope, string model)
        {
            this.scope = scope;
            this.model = model;
            scope.Record(1, 0);
        }

        internal void Retry() => scope.Record(0, 1);
        internal void Reject() => Finish(0);
        internal void Complete(long input, long cached, long output, string tier) =>
            Finish(RetellingAccounting.Price(model, input, cached, output, tier, out _, out _, out _));

        private void Finish(decimal? usd)
        {
            if (!pending) return;
            pending = false;
            scope.Record(-1, usd == null ? 1 : 0, usd ?? 0);
        }

        public void Dispose() => Finish(null);
    }
}
