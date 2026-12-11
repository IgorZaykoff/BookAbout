// Ведёт бюджет и отправку запросов графового научпопа. Восстановление учитывает сохранённые ответы,
// оплаченные обращения и незавершённые резервы.

using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace BookForm;

internal sealed partial class NonfictionGraphModels(string folder, decimal limit, NonfictionGraphModels.Generate generate, bool repairResponses = false)
{
    internal delegate Task<string> Generate(string model, string system, string input, int maxOutput, int sendAttempts, string traceFolder, CancellationToken token);
    internal const int MaxLuna = 18, MaxTerra = 3;
    internal const string OpenAiBalanceStop = "openai-balance";
    internal const string OpenAiBalanceReason = "Исчерпан баланс OpenAI API. Пополните его и нажмите «Продолжить».";
    internal const int MaxInputTokens = 24_000;
    internal static int InputTokens(string system, string input) => GptTokenCounter.Count(PromptCatalog.Render(system), input) + 1024;
    private static TimeSpan Deadline(string phase) => TimeSpan.FromSeconds(phase switch
    {
        "nf-links" => 55,
        "nf-verify" => 95,
        _ => 120
    });
    internal bool Exhausted => Reserved >= limit;
    private decimal PhaseLimit(string phase) => limit * (phase switch
    {
        "nf-links" => .65m,
        "nf-verify" => .90m,
        _ => 1m
    });
    internal static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private sealed record Reservation(string Model, decimal Usd)
    {
        public bool Reconciled { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public decimal? ConfirmedUsd { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public decimal? ReleasedForBalanceUsd { get; init; }
    }
    private readonly string requestFolder = Path.Combine(folder, "graph-requests");
    public bool Limited { get; private set; }
    public bool Unavailable { get; private set; }
    public int LunaCount { get; private set; }
    public int TerraCount { get; private set; }
    public decimal Reserved { get; private set; }
    public decimal Spent { get; private set; }
    public string? StopCode { get; private set; }
    public string? StopReason { get; private set; }
    public decimal RequiredUsd { get; private set; }
    internal NonfictionRunStatus Status(string stage) => new(StopCode, StopReason, stage,
        limit, Spent, Math.Max(0, Reserved - Spent), RequiredUsd);
    private void Stop(string code, string reason, decimal required = 0)
    {
        Limited = true;
        StopCode ??= code;
        StopReason ??= reason;
        if (StopCode == code) RequiredUsd = Math.Max(RequiredUsd, required);
    }

    // Восстанавливает расход до расчёта доступного бюджета. Так продолжение работы учитывает предыдущий
    // сеанс и его незавершённые операции.
    internal void Restore(bool reconcile = true)
    {
        if (!Directory.Exists(requestFolder)) return;
        var oldTraces = new Lazy<Dictionary<string, string[]>>(() => TraceIndex(folder));
        if (reconcile) ReconcileBalanceRejections(oldTraces);
        foreach (string path in Directory.EnumerateFiles(requestFolder, "*.reserve.json"))
        {
            var entry = ResultStore.Read<Reservation>(path);
            if (entry.ReleasedForBalanceUsd.HasValue) continue;
            if (!entry.Reconciled && reconcile)
            {
                var key = Path.GetFileName(path)[..^".reserve.json".Length];
                if (TryReconcileOld(oldTraces.Value, key, entry, Path.Combine(requestFolder, key + ".response.json")) is { } actual)
                {
                    entry = entry with { Usd = actual, Reconciled = true };
                    ResultStore.Write(path, entry);
                }
            }
            if (entry.Usd < 0 || entry.Model is not (StageModels.Luna or StageModels.Terra))
                throw new InvalidDataException("Повреждён журнал расходов научпопа.");
            Reserved += entry.Usd;
            Spent += entry.Reconciled ? entry.Usd : entry.ConfirmedUsd ?? 0;
            if (entry.Model == StageModels.Luna) LunaCount++;
            else TerraCount++;
        }
    }

    // Состояние сохранённого ответа, резерва и фактического расхода проверяется в контексте одного
    // запроса. Отказ по балансу отличается от ответа, структуру которого можно исправить.
    internal async Task<T?> Ask<T>(string model, string system, object data, int output, string phase, CancellationToken token, int repairDepth = 0,
        int maxSendAttempts = Providers.CloudModelClient.MaxSendAttempts, Action<string>? capture = null)
        where T : class
    {
        token.ThrowIfCancellationRequested();
        string input = JsonSerializer.Serialize(data, Json);
        string key = RequestKey(model, system, input, output);
        string prefix = Path.Combine(requestFolder, key);
        string answer = prefix + ".response.json";
        // Даже при найденном файле сначала разбираем содержимое. Наличие ответа и его пригодность для текущей
        // структуры — два разных состояния.
        if (File.Exists(answer))
        {
            try
            {
                string raw = ResultStore.ReadText(answer);
                capture?.Invoke(raw);
                return RetellingProtocol.Parse<T>(raw);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                if (repairResponses && repairDepth == 0)
                    return await Repair(ResultStore.ReadText(answer));
                if (phase is "nf-read" or "nf-review")
                {
                    string reservedPath = prefix + ".reserve.json";
                    throw new NonfictionDeferredRequestException(key,
                        File.Exists(reservedPath) ? ResultStore.Read<Reservation>(reservedPath).Usd : 0,
                        ResultStore.ReadText(answer), "сохранённый ответ модели имеет неверный формат", true);
                }
                Stop("invalid-response", "Сохранённый ответ модели имеет неверный формат; повторная оплата автоматически не выполняется."); return null;
            }
        }

        // UTF-8 byte count with headroom bounds the ordinary text token estimate.
        // Price all possible initial attempts at the full uncached tariff.
        long inputUpper = Encoding.UTF8.GetByteCount(PromptCatalog.Render(system)) + Encoding.UTF8.GetByteCount(input) + 512L;
        int inputTokens = InputTokens(system, input);
        decimal? attempt = RetellingAccounting.Price(model, inputUpper, 0, output, "default", out _, out _, out _);
        decimal remaining = PhaseLimit(phase) - Reserved;
        int count = model == StageModels.Luna ? LunaCount : TerraCount;
        bool semanticParts = phase is "nf-parts" or "nf-read" or "nf-review";
        var deadline = semanticParts ? TimeSpan.FromMinutes(4) : Deadline(phase) - elapsed.Elapsed;
        string reservation = prefix + ".reserve.json";
        if (StopCode != null) return null;
        // После прерывания резерв может остаться без итогового ответа. Перед новым обращением выясняем судьбу
        // предыдущей попытки по её квитанциям.
        var prior = File.Exists(reservation) ? ResultStore.Read<Reservation>(reservation) : null;
        if (Unavailable) Stop("unavailable", "Модель API недоступна.");
        else if (prior is { ReleasedForBalanceUsd: null })
        {
            if (repairResponses && repairDepth == 0)
                return await Repair(PartialReply(key));
            if (phase is "nf-read" or "nf-review")
                throw new NonfictionDeferredRequestException(key, prior.Usd, PartialReply(key));
            Stop("uncertain-charge", "У запроса уже есть резерв без сохранённого ответа. Повторная отправка заблокирована во избежание двойной оплаты.");
        }
        else if (attempt is not > 0) Stop("pricing", "Не удалось рассчитать резерв стоимости запроса.");
        else if (inputTokens > MaxInputTokens) Stop("context", $"Запрос требует {inputTokens} токенов при лимите {MaxInputTokens}.");
        else if (!semanticParts && count >= (model == StageModels.Luna ? MaxLuna : MaxTerra)) Stop("request-limit", "Достигнут предел числа запросов этого этапа.");
        else if (remaining < attempt) Stop("budget", "Недостаточно бюджета для следующего запроса.", attempt.Value);
        else if (deadline <= TimeSpan.Zero) Stop("timeout", "Истекло время, отведённое на этап.");
        if (StopCode != null)
        {
            AppLog.Write("nonfiction.graph.admission.blocked", new { phase, InputBytes = inputUpper,
                InputTokens = inputTokens, MaxInputTokens, StopCode, RequiredUsd, RemainingUsd = remaining });
            return null;
        }

        // Write before sending. A timeout or process exit leaves the upper bound charged against the book.
        decimal requestCeiling = attempt!.Value;
        int attempts = (int)Math.Min(maxSendAttempts, decimal.Floor(remaining / requestCeiling));
        decimal ceiling = attempts * requestCeiling;
        ResultStore.Write(reservation, new Reservation(model, ceiling));
        Reserved += ceiling;
        if (model == StageModels.Luna) LunaCount++;
        else TerraCount++;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(deadline);
        using var attribution = RetellingAccounting.Route(phase, phase, model, prefix);
        try
        {
            // С этой точки возможна оплата. Идентичность и резерв запроса уже должны быть зафиксированы для
            // восстановления после отмены.
            string raw = await generate(model, system, input, output, attempts, folder, cancel.Token);
            capture?.Invoke(raw);
            ResultStore.Text(answer, raw);
            var charges = RetellingAccounting.ChargesFor(prefix);
            if (charges.Length > 0 && charges.Length <= attempts)
            {
                decimal settled = charges.Sum(c => c.Usd ?? requestCeiling);
                bool reconciled = charges.All(c => c.Usd.HasValue);
                ResultStore.Write(reservation, new Reservation(model, settled)
                    { Reconciled = reconciled, ConfirmedUsd = charges.Sum(c => c.Usd ?? 0) });
                Reserved += settled - ceiling;
                Spent += charges.Sum(c => c.Usd ?? 0);
            }
            return RetellingProtocol.Parse<T>(raw);
        }
        catch (Providers.OpenAiBalanceExhaustedException error)
        {
            if (error.RejectedOnFirstAttempt)
            {
                ReleaseBalanceReservation(reservation, new Reservation(model, ceiling));
                Reserved -= ceiling;
                if (model == StageModels.Luna) LunaCount--;
                else TerraCount--;
            }
            Unavailable = true;
            Stop(OpenAiBalanceStop, OpenAiBalanceReason);
            AppLog.Write("nonfiction.graph.balance.exhausted", new { phase, model, ReservationReleased = error.RejectedOnFirstAttempt });
            return null;
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is IOException or HttpRequestException or InvalidOperationException or InvalidDataException or JsonException or TimeoutException or OperationCanceledException)
        {
            if (repairResponses && phase is "nf-read" or "nf-review")
            {
                if (repairDepth == 0)
                    return await Repair(File.Exists(answer) ? ResultStore.ReadText(answer) : PartialReply(key));
                throw new NonfictionDeferredRequestException(key, ResultStore.Read<Reservation>(reservation).Usd,
                    File.Exists(answer) ? ResultStore.ReadText(answer) : PartialReply(key),
                    "попытка восстановления ответа не завершилась: " + AppLog.Redact(e.Message), File.Exists(answer));
            }
            if (e is not (JsonException or Providers.IncompleteResponseException or Providers.ModelContextException or OperationCanceledException))
            {
                Unavailable = true;
                AppLog.Write("nonfiction.graph.model.unavailable", new { phase, model, Type = e.GetType().Name });
            }
            Stop(e is OperationCanceledException or TimeoutException ? "timeout" :
                e is JsonException or InvalidDataException ? "invalid-response" : "unavailable",
                e is OperationCanceledException or TimeoutException ? "Модель не ответила за отведённое время." :
                e is JsonException or InvalidDataException ? "Модель вернула недопустимый ответ. Оплаченный ответ сохранён." :
                "Ошибка обращения к API: " + AppLog.Redact(e.Message));
            return null;
        }

        Task<T?> Repair(string previous) => Ask<T>(model, system + PromptSupplement.RecoverJson.Text,
            new { originalRequest = JsonSerializer.Deserialize<JsonElement>(input), savedResponse = previous },
            output, phase, token, repairDepth + 1);
    }

    private static string RequestKey(string model, string system, string input, int output) =>
        system.StartsWith(NonfictionPartReading.ReadPromptPrefix, StringComparison.Ordinal) || system == NonfictionParts.BoundaryPrompt ||
            system is NonfictionPartReading.ReviewPrompt or NonfictionPartAudit.Prompt or NonfictionPartAudit.RetryPrompt or NonfictionPartAudit.DoubtPrompt
            ? WireKey(true, model, PromptCatalog.Render(system), input, output)
            : WireKey(false, model, PromptCatalog.Render(system), input, output);

    private static string WireKey(bool parts, string model, string system, string input, int output) =>
        parts ? SignificanceSession.Hash(new { Nonfiction.PartsPolicy, model, system, input, output })
              : SignificanceSession.Hash(new { Nonfiction.GraphPolicy, model, system, input, output });

    internal static string Usd(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
