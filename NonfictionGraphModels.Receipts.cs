// Сверяет отказы по балансу и записи в журнале запросов. Резерв бюджета освобождается, когда обнаружен
// подтверждённый отказ в выполнении.

using System.Text.Json;

namespace BookForm;

internal sealed partial class NonfictionGraphModels
{
    internal IReadOnlyDictionary<string, decimal> ReconcileBalanceRejections() =>
        ReconcileBalanceRejections(new(() => TraceIndex(folder)));

    private IReadOnlyDictionary<string, decimal> ReconcileBalanceRejections(Lazy<Dictionary<string, string[]>> traces)
    {
        var released = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (!Directory.Exists(requestFolder)) return released;
        var charges = new Lazy<ILookup<string, (string Path, TokenCharge Charge)>>(() =>
        {
            string directory = Path.Combine(folder, "accounting", "charges");
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
            return files.Select(path => (Path: path, Charge: ResultStore.Read<TokenCharge>(path)))
                .ToLookup(row => row.Charge.RequestPrefix ?? "", StringComparer.OrdinalIgnoreCase);
        });
        foreach (string path in Directory.EnumerateFiles(requestFolder, "*.reserve.json"))
        {
            string key = Path.GetFileName(path)[..^".reserve.json".Length];
            var reservation = ResultStore.Read<Reservation>(path);
            if (reservation.ReleasedForBalanceUsd is { } previous)
            {
                released.Add(key, previous);
                continue;
            }
            string prefix = Path.Combine(requestFolder, key);
            if (reservation.Reconciled || reservation.Usd <= 0 || reservation.ConfirmedUsd is > 0 ||
                File.Exists(prefix + ".response.json") ||
                !traces.Value.TryGetValue(key, out var matches) || !matches.All(ProvenBalanceRejection)) continue;
            var matchingCharges = charges.Value[prefix];
            if (matchingCharges.Any(row => row.Charge.Usd is > 0 || row.Charge.Input > 0 || row.Charge.Output > 0))
                continue;
            foreach (var charge in matchingCharges) RetellingAccounting.RejectCharge(charge.Path);
            ReleaseBalanceReservation(path, reservation);
            released.Add(key, reservation.Usd);
        }
        return released;
    }

    // Отклонённый из-за баланса запрос не должен бессрочно удерживать деньги. Освобождение привязано к
    // записи именно этого обращения.
    private static void ReleaseBalanceReservation(string path, Reservation reservation) =>
        ResultStore.Write(path, reservation with { ReleasedForBalanceUsd = reservation.Usd, Usd = 0, Reconciled = true });

    private static bool ProvenBalanceRejection(string prefix)
    {
        if (new[] { ".cloud-response.json", ".usage.json", ".events.txt", ".partial.txt" }.Any(suffix => File.Exists(prefix + suffix)))
            return false;
        string[] errors = Directory.GetFiles(Path.GetDirectoryName(prefix)!, Path.GetFileName(prefix) + ".*.error.json");
        if (errors is not [var error] || !error.EndsWith(".http-1.error.json", StringComparison.Ordinal)) return false;
        try
        {
            var diagnostic = ResultStore.Read<JsonElement>(error);
            return diagnostic.GetProperty("provider").GetString() == "openai" &&
                diagnostic.GetProperty("stage").GetString() == "nonfiction-graph" &&
                diagnostic.GetProperty("attempt").GetInt32() == 1 &&
                diagnostic.GetProperty("willRetry").ValueKind == JsonValueKind.False &&
                Providers.CloudModelClient.IsBalanceRejection(diagnostic.GetProperty("status").GetInt32(),
                    diagnostic.GetProperty("body").GetString() ?? "");
        }
        catch (Exception errorReading) when (errorReading is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return false; }
    }

    internal static bool IsDeferredActive(string folder, NonfictionDeferredFragment item)
    {
        string prefix = Path.Combine(folder, "graph-requests", item.RequestKey);
        string reservation = prefix + ".reserve.json", response = prefix + ".response.json";
        if (File.Exists(reservation) && ResultStore.Read<Reservation>(reservation).ReleasedForBalanceUsd.HasValue) return false;
        return !File.Exists(response) || item.InvalidResponse && ResultStore.ReadText(response) == item.PartialResponse;
    }

    private string PartialReply(string key)
    {
        var traces = TraceIndex(folder);
        if (!traces.TryGetValue(key, out var prefixes)) return "";
        return string.Join("\n\n", prefixes.Select(prefix => prefix + ".partial.txt")
            .Where(File.Exists).Select(ResultStore.ReadText));
    }

    private static Dictionary<string, string[]> TraceIndex(string resultFolder)
    {
        var traces = Path.Combine(resultFolder, "requests");
        if (!Directory.Exists(traces)) return [];
        var matches = new List<(string Key, string Prefix)>();
        foreach (string file in Directory.EnumerateFiles(traces, "*.cloud-request.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(ResultStore.ReadText(file));
                var root = doc.RootElement;
                if (root.GetProperty("stage").GetString() != "nonfiction-graph" ||
                    root.GetProperty("provider").GetString() != "openai") continue;
                var payload = root.GetProperty("payload");
                string? model = payload.GetProperty("model").GetString();
                var messages = payload.GetProperty("messages");
                if (model is not (StageModels.Luna or StageModels.Terra) || messages.GetArrayLength() != 2 ||
                    messages[0].GetProperty("role").GetString() != "system" || messages[1].GetProperty("role").GetString() != "user")
                    continue;
                string system = messages[0].GetProperty("content").GetString()!;
                string input = messages[1].GetProperty("content").GetString()!;
                int output = payload.GetProperty("max_completion_tokens").GetInt32();
                // The trace contains the exact wire instruction; editing it later must not break reconciliation.
                string prefix = file[..^".cloud-request.json".Length];
                matches.Add((WireKey(true, model, system, input, output), prefix));
                matches.Add((WireKey(false, model, system, input, output), prefix));
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // A trace cannot reduce a reservation unless the identity and receipt are intact.
                continue;
            }
        }
        return matches.GroupBy(m => m.Key).ToDictionary(g => g.Key, g => g.Select(x => x.Prefix).ToArray());
    }

    private static decimal? TryReconcileOld(Dictionary<string, string[]> traces, string key, Reservation reservation, string answer)
    {
        if (!traces.TryGetValue(key, out var matches) || matches is not [var prefix] ||
            !File.Exists(answer) || !File.Exists(prefix + ".usage.json") || !File.Exists(prefix + ".cloud-response.json"))
            return null;
        string directory = Path.GetDirectoryName(prefix)!;
        if (Directory.EnumerateFiles(directory, Path.GetFileName(prefix) + ".*.error.json").Any()) return null;
        try
        {
            using var doc = JsonDocument.Parse(ResultStore.ReadText(prefix + ".cloud-response.json"));
            var data = doc.RootElement;
            string reply = data.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;
            if (ModelJsonResponse.Unwrap(reply) != ResultStore.ReadText(answer)) return null;
            var usage = data.GetProperty("usage");
            long input = usage.GetProperty("prompt_tokens").GetInt64();
            long output = usage.GetProperty("completion_tokens").GetInt64();
            if (input <= 0 || output <= 0) return null;
            long cached = usage.TryGetProperty("prompt_tokens_details", out var details) &&
                details.ValueKind == JsonValueKind.Object && details.TryGetProperty("cached_tokens", out var amount)
                ? amount.GetInt64() : 0L;
            string tier = data.TryGetProperty("service_tier", out var priority) && priority.ValueKind == JsonValueKind.String
                ? priority.GetString()! : "default";
            decimal? cost = RetellingAccounting.Price(reservation.Model, input, cached, output, tier, out _, out _, out _);
            return cost is >= 0 && cost <= reservation.Usd ? cost : null;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}
