// Регистрирует начало и результаты попыток подготовки тезисов. Ошибки записи выделяются отдельно от
// ошибок обработки материала.

namespace BookForm;

internal static class ThesisAttemptStorage
{
    internal static LibraryVariant Begin(string root, BookDocument book, bool graph, LibraryStage writer,
        int share, int target, int? illustrations, FragmentTextLimits? limits, bool fastLocal=false, string? profile=null)
    {
        string parameters = $"Доля книги от начала: {share} %. Целевой фрагмент: {target:N0} знаков.";
        parameters += fastLocal ? graph ? " Быстрый граф." : " Конспект по фрагментам." : " Полный маршрут.";
        if(profile!=null)parameters+=" "+profile+".";
        if (illustrations is int percent) parameters += $" Дополнительные иллюстрации: {percent} %.";
        if (limits != null)
            parameters += $" Сокращение: {limits.MinimumReductionPercent}–{limits.MaximumReduction} % по знакам и словам.";
        return LibraryCatalog.BeginThesisAttempt(root, ResultStore.BookId(book), graph, writer, parameters);
    }

    internal static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or System.Xml.XmlException;

    // Фиксирует результат попытки отдельно от выполнения модели. Если не удалась запись, причина должна
    // отличаться от отказа самой генерации.
    internal static Task Record(string root, LibraryVariant attempt, LibraryStage writer, string state, string step,
        Func<ReaderPackage?>? buildPackage) => Task.Run(() =>
    {
        try
        {
            var package = buildPackage?.Invoke();
            LibraryCatalog.SaveThesisAttempt(root, attempt, writer,
                package == null && state == "Готов" ? "Не завершена" : state, step, package);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            try { LibraryCatalog.SaveThesisAttempt(root, attempt, writer, "Ошибка сохранения", step); }
            catch (Exception retry) when (IsStorageError(retry)) { AppLog.Write("thesis.attempt.index.failed", error: retry); }
            throw;
        }
    });
}
