// Описывает отложенный фрагмент с данными для его последующего разбора. Запись используется при
// представлении незавершённой работы.

namespace BookForm;

public sealed record NonfictionDeferredFragment(string PartId, string Stage, string Section,
    int FirstParagraph, int LastParagraph, string RequestKey, decimal ReservedUsd,
    string Reason, string OriginalText, string PartialResponse, bool InvalidResponse = false);

internal sealed class NonfictionDeferredRequestException(string key, decimal reserved, string partial,
    string reason = "Полный ответ не сохранён", bool invalidResponse = false)
    : Exception($"Запрос отложен: {reason}. Повторная отправка не выполняется во избежание двойной оплаты.")
{
    internal string RequestKey { get; } = key;
    internal decimal ReservedUsd { get; } = reserved;
    internal string PartialResponse { get; } = partial;
    internal bool InvalidResponse { get; } = invalidResponse;
}
