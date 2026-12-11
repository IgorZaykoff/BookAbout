// Последовательно запускает объявленные стадии и проверяет готовность перед каждой из них. Колбэки
// остановки и публикации состояния позволяют выполнить тот же сценарий вне окна приложения.

using System.Diagnostics;

namespace BookForm;

internal static class BookProcessing
{
    internal sealed record Stage(string Id, Func<bool> Ready, Func<bool> HasSavedWork, Func<Task> Run);

    internal static async Task<bool> Run(BookDocument book, string mode, string profile, Stage[] stages,
        Func<bool> stopped, Func<string> reason, Action<string> started, Action<string> finished)
    {
        string run = Guid.NewGuid().ToString("N");
        string bookId = ResultStore.BookId(book);
        AppLog.Write("pipeline.start", new { Run = run, book.Title, Characters = book.Text.Length, Mode = mode, Profile = profile });
        foreach (var stage in stages)
        {
            if (stopped()) return false;
            if (stage.Ready())
            {
                finished(stage.Id);
                continue;
            }
            started(stage.Id);
            var clock = Stopwatch.StartNew();
            var start = DateTimeOffset.UtcNow;
            bool resumed = stage.HasSavedWork();
            AppLog.Write("pipeline.stage.start", new { Run = run, Stage = stage.Id, book.Title, Characters = book.Text.Length });
            try { await stage.Run(); }
            finally
            {
                var timing = new ProcessingTiming(run, bookId, book.Title, book.Text.Length, profile, mode, stage.Id,
                    start, DateTimeOffset.UtcNow, clock.Elapsed.TotalSeconds, stage.Ready() && !stopped(), resumed);
                ProcessingHistory.Append(timing);
                AppLog.Write("pipeline.stage.finished", timing);
                finished(stage.Id);
            }
            if (!stage.Ready() || stopped())
            {
                AppLog.Write("pipeline.stopped", new { Run = run, Stage = stage.Id, Reason = reason() });
                return false;
            }
        }
        AppLog.Write("pipeline.finished", new { Run = run, book.Title, Mode = mode, Ready = true });
        return true;
    }
}
