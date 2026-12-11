// Собирает сведения о запросах графовых тезисов по этапам. Учитывает ранее сохранённые расходы и
// отдельно показывает обращения без известной цены.

using System.Text.Json;

namespace BookForm;

internal static class ExperimentCost
{
    private sealed record Total(decimal Usd, int Unknown);
    private static string HistoricPath(string folder) => Path.Combine(folder, "prior-luna-cost.json");

    internal static void CapturePrior(string folder)
    {
        if (File.Exists(HistoricPath(folder))) return;
        decimal usd = 0;
        int unknown = 0;
        string requests = Path.Combine(folder, "requests");
        if (Directory.Exists(requests))
            foreach (string request in Directory.EnumerateFiles(requests, "*.cloud-request.json"))
            {
                using var sent = JsonDocument.Parse(ResultStore.ReadText(request));
                var payload = sent.RootElement.GetProperty("payload");
                if (payload.GetProperty("model").GetString() != StageModels.Luna) continue;
                string prefix = request[..^".cloud-request.json".Length];
                if (!File.Exists(prefix + ".cloud-response.json"))
                {
                    if (!File.Exists(prefix + ".usage.json") &&
                        !Directory.EnumerateFiles(requests, Path.GetFileName(prefix) + ".http-*.error.json").Any()) unknown++;
                    continue;
                }
                using var reply = JsonDocument.Parse(ResultStore.ReadText(prefix + ".cloud-response.json"));
                var root = reply.RootElement;
                if (!root.TryGetProperty("usage", out var usage)) { unknown++; continue; }
                long input = usage.GetProperty("prompt_tokens").GetInt64();
                long output = usage.GetProperty("completion_tokens").GetInt64();
                long cached = usage.TryGetProperty("prompt_tokens_details", out var details)
                    && details.TryGetProperty("cached_tokens", out var count) ? count.GetInt64() : 0;
                string tier = root.TryGetProperty("service_tier", out var field) ? field.GetString() ?? "default" : "default";
                var cost = RetellingAccounting.Price(StageModels.Luna, input, cached, output, tier, out _, out _, out _);
                if (cost is { } known) usd += known;
                else unknown++;
            }
        ResultStore.Write(HistoricPath(folder), new Total(usd, unknown));
    }

    internal static string LedgerPath(string folder, string model) =>
        Path.Combine(folder, IsLuna(model) ? "luna-ledger" : "provider-ledger");

    internal static bool IsLuna(string model) => model == "openai/" + StageModels.Luna;

    internal static string FormatOther(string? folder, string model, bool remote)
    {
        if (!remote) return "Локальная модель · расходы API отсутствуют.";
        if (folder == null) return "";
        string entries = Path.Combine(LedgerPath(folder, model), "accounting", "charges");
        if (!Directory.Exists(entries)) return "Расход по сохранённым ответам этого варианта не записан.";
        var charges = Directory.EnumerateFiles(entries, "*.json").Select(ResultStore.Read<TokenCharge>)
            .Where(charge => charge.Tier != "rejected").ToArray();
        if (charges.Length == 0) return "Начисления по этому варианту не записаны.";
        string known = charges.Any(c => c.Usd != null)
            ? " · известная стоимость $" + charges.Sum(c => c.Usd ?? 0).ToString("F6", System.Globalization.CultureInfo.InvariantCulture) : "";
        return $"Учтено токенов · вход {charges.Sum(c => c.Input):N0} · выход {charges.Sum(c => c.Output):N0}" + known +
            $" · без данных о цене: {charges.Count(c => c.Usd == null)}";
    }

    internal sealed class StageTotals
    {
        private readonly decimal[] amounts = new decimal[6];
        private int unknown;

        internal void Include(TokenCharge charge)
        {
            int stage = charge.Stage switch
            {
                "experiment-entities" => 0, "experiment-dependencies" => 1,
                "experiment-structure" => 2, "experiment-outline" => 3,
                "experiment-writing" => 4, "experiment-review" => 5, _ => -1
            };
            if (charge.Usd is not decimal usd) unknown++;
            else if (stage >= 0) amounts[stage] += usd;
        }

        internal string Format()
        {
            static string Money(decimal usd) => "$" + usd.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
            var stages = amounts.Select((usd, index) => $"этап {index + 1} {Money(usd)}");
            return "Luna · " + string.Join(" · ", stages) + " · всего " + Money(amounts.Sum())
                + (unknown == 0 ? "" : $" · без данных о цене: {unknown}");
        }

        internal StageTotals(decimal prior, int unknown)
        {
            amounts[0] = prior;
            this.unknown = unknown;
        }
    }

    internal static StageTotals ReadStageTotals(string? folder)
    {
        var prior = folder != null && File.Exists(HistoricPath(folder))
            ? ResultStore.Read<Total>(HistoricPath(folder)) : new Total(0, 0);
        var totals = new StageTotals(prior.Usd, prior.Unknown);
        string? charges = folder == null ? null : Path.Combine(folder, "luna-ledger", "accounting", "charges");
        if (Directory.Exists(charges))
            foreach (var path in Directory.EnumerateFiles(charges, "*.json"))
                totals.Include(ResultStore.Read<TokenCharge>(path));
        return totals;
    }
}



