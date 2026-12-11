// Собирает интервалы ожидания при генерации. Момент потери связи и истечение времени на весь ответ
// имеют разный смысл для вызывающего кода.

namespace BookForm;

internal static class GenerationTimeouts
{
    internal static readonly TimeSpan Startup=TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan Idle=TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan Total=TimeSpan.FromMinutes(15);
}
