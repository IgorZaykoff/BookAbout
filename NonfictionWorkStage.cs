// Перечисляет стадии и сопоставляет каждой её сохранённый снимок. Просмотр и продолжение открывают его
// из рабочей папки книги и выбранного редактора.

namespace BookForm;

internal enum NonfictionWorkStage
{
    Index, Parts, Draft, Review, Literary
}

internal static class NonfictionWork
{
    internal sealed class Progress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    internal static string Label(NonfictionWorkStage stage) => stage switch
    {
        NonfictionWorkStage.Index => "Индекс оригинала",
        NonfictionWorkStage.Parts => "Границы смысловых частей",
        NonfictionWorkStage.Draft => "Черновик тезисов",
        NonfictionWorkStage.Review => "Правка и проверка тезисов",
        NonfictionWorkStage.Literary => "Литературная редактура",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    internal static string Snapshot(string folder, NonfictionWorkStage stage) =>
        Path.Combine(folder, "working", stage + ".json");

    internal static string Workspace(string root, BookDocument book, string identity) =>
        Path.Combine(Nonfiction.Folder(root, book, identity), Nonfiction.Mode);
}
