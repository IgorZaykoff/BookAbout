// Координирует доступ к операции обработки тезисов. Освобождение захваченного ресурса завершает
// владение им со стороны текущего запуска.

namespace BookForm;

internal static class ThesisProcessing
{
    internal static FileStream Acquire(string root) => new(Path.Combine(root, "processing.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
