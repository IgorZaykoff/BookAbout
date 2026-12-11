// Описывает причину остановки и состояние бюджета. Остаток и минимальный лимит для продолжения
// вычисляются из одной сохранённой записи.

using System.Globalization;
using System.Text.Json.Serialization;

namespace BookForm;

public sealed record NonfictionRunStatus(string? StopCode, string? Reason, string Stage,
    decimal LimitUsd, decimal SpentUsd, decimal HeldUsd, decimal RequiredUsd)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int DeferredCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Outcome { get; init; }
    [JsonIgnore] public decimal UsedUsd => SpentUsd + HeldUsd;
    [JsonIgnore] public decimal RemainingUsd => Math.Max(0, LimitUsd - UsedUsd);
    [JsonIgnore] public decimal MinimumLimitUsd => UsedUsd + RequiredUsd;
    internal static string Describe(NonfictionDocument document)
    {
        var parts = document.SemanticParts ?? [];
        var pending = parts.Where(p => p.Status is not ("accepted" or "no-thesis")).ToArray();
        int checkedParts = parts.Length - pending.Length;
        if (pending.Length == 0)
            return document.Limitations.Length == 0 ? $"Проверены все части: {checkedParts}."
                : $"Проверены все текстовые части: {checkedParts}. Ограничения: " + string.Join("; ", document.Limitations);
        return $"Книга не завершена. Проверено {checkedParts} из {parts.Length}; незавершённых частей: {pending.Length}.\r\n" +
            string.Join("\r\n", pending.Select(p => $"• Абз. {p.FirstParagraph}–{p.LastParagraph}: " +
                (p.Review ?? (p.Status == "boundary-unresolved" ? "Не подтверждены границы части." : "Нет проверенного результата."))));
    }
    internal static string Money(decimal value) => "$" + value.ToString("0.########", CultureInfo.InvariantCulture);
    [JsonIgnore] public string BudgetText => $"Лимит {Money(LimitUsd)} · расход {Money(SpentUsd)} · резерв {Money(HeldUsd)} · остаток {Money(RemainingUsd)}";
    private int OutcomeBreak => Outcome?.IndexOfAny(['\r', '\n']) ?? -1;
    [JsonIgnore] public string Summary => CompactSummary +
        (StopCode == null && OutcomeBreak is >= 0 and var boundary ? "\r\n" + Outcome![(boundary + 1)..].TrimStart('\r', '\n') : "");
    [JsonIgnore] internal string CompactSummary => (StopCode == null ?
        (Outcome == null ? "" : (OutcomeBreak == -1 ? Outcome : Outcome[..OutcomeBreak]) + "\r\n") :
        $"Остановка: {Reason} Этап: {Stage}.\r\n") + BudgetText +
        (StopCode == "budget" ? $". Следующий запрос требует до {Money(RequiredUsd)}; общий лимит нужен не ниже {Money(MinimumLimitUsd)}. Увеличьте лимит и нажмите «Продолжить»." : "") +
        (DeferredCount > 0 ? $" Отложено фрагментов: {DeferredCount}. Откройте «Незавершённые»; повторная оплата для них заблокирована." : "");
}
