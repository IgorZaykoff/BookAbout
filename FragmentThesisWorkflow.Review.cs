// Связывает проверку тезиса с его рабочей папкой. Принятый результат и отклонённый ответ
// восстанавливаются раздельно, чтобы показать редактору причину решения.

using System.Text.Json;

namespace BookForm;

internal sealed partial class FragmentThesisWorkflow
{
    internal async Task<bool> Review(string requestedWriter, FragmentDrafts.Work[] workItems,
        NonfictionPartReading.Candidate?[] drafts, FragmentTextLimits limits, bool deferRejected,
        IProgress<Update> progress, CancellationToken token)
    {
        var pending = workItems.Zip(drafts).Select((item, index) => (item.First, item.Second, Number: index + 1))
            .Where(item => item.Second != null).ToArray();
        if (pending.Length == 0) return false;
        int checkedCount = 0;
        void CompleteFragment()
        {
            int done = Interlocked.Increment(ref checkedCount);
            MelloMeter.Current?.Detail("Правка · принят очередной фрагмент", done, pending.Length);
        }
        var deferred = new System.Collections.Concurrent.ConcurrentBag<int>();
        progress.Report(new("Правка · подключение к модели…"));
        string writer = await resolveWriter(requestedWriter, token);
        await using var model = openModel(writer, NonfictionLocalModel.ReviewOutput, null);
        var completed = await ParallelWork.Map(pending, await model.WorkersFor("thesis-fragment-review", token), async item =>
        {
            var (work, draft, number) = item;
            token.ThrowIfCancellationRequested();
            var part = work.Input.Part;
            string range = $"Фрагмент {number}, абз. {part.FirstParagraph}–{part.LastParagraph}";
            var (folder, previous) = ReviewFolders(work, writer, draft!);
            string checkedFile = Path.Combine(folder, "accepted.json");
            var accepted = RestoreAcceptedReview(checkedFile, Path.Combine(previous, "accepted.json"));
            if (accepted != null && NonfictionPartReading.Matches(work.Input, accepted))
            {
                var size = FragmentDrafts.Measure(work, accepted, limits);
                if (size.Fits)
                {
                    CompleteFragment();
                    progress.Report(new(Number: number, Size: size.Retelling));
                    return true;
                }
            }
            string step = "Правка и самосверка";
            ReviewExchange? exchange = null;
            NonfictionPartReading.SelfCheckedRevision? response = null;
            string rejectedFile = Path.Combine(folder, "rejected.json");
            async Task<NonfictionPartReading.Reading?> Ask(string prompt, object input, CancellationToken token)
            {
                prompt += NonfictionPartReading.SelfCheckInstructions + NonfictionGraphPipeline.LiteraryStyle +
                    "\nВ предложении со сравнением явно назови оба объекта, критерий и существенные условия. " +
                    "Сохраняй вероятность и ограничения исходного текста.";
                progress.Report(new($"Правка · {range} · {step} · принято {checkedCount} из {pending.Length}"));
                AppLog.Write("fragment.review.request", new { number, step, checkedCount });
                string json = JsonSerializer.Serialize(input, NonfictionGraphModels.Json);
                string wire = ContextPack.Pack(json);
                exchange = new(prompt + (wire == json ? "" : ContextPack.Instructions), wire, null);
                string raw = await model.Ask("thesis-fragment-review", prompt, json, NonfictionLocalModel.ReviewOutput, folder, token);
                exchange = exchange with { Answer = raw };
                response = RetellingProtocol.Parse<NonfictionPartReading.SelfCheckedRevision>(raw);
                return response?.Reading;
            }

            Task<string> AskEditor(string operation, string system, object input, int output, CancellationToken ct) =>
                model.Ask(operation, system, JsonSerializer.Serialize(input, NonfictionGraphModels.Json), output, folder, ct);

            Task<NonfictionPartReading.Review> VerifyMeaning(NonfictionPartReading.Candidate candidate) =>
                FragmentCompression.Verify(work.Input.Rows, FragmentDrafts.BlockTexts(work, candidate), AskEditor, token);

            string? reason = null;
            bool rejectedByLength = false;
            try
            {
                string previousRevision = Path.Combine(previous, "revision.json");
                var saved = accepted ?? (File.Exists(previousRevision)
                    ? ResultStore.Read<NonfictionPartReading.Candidate>(previousRevision) : null);
                var original = saved != null && NonfictionPartReading.Matches(work.Input, saved) ? saved : draft!;
                var previousAnswer = RestoreRejectedReview(rejectedFile);
                NonfictionPartReading.Candidate? revision = null;
                if (previousAnswer != null)
                {
                    bool replay = true;
                    (revision, reason) = await NonfictionPartReading.Revise(work.Input, original, (prompt, input, token) =>
                    {
                        if (!replay) return Ask(prompt, input, token);
                        replay = false;
                        response = previousAnswer;
                        return Task.FromResult<NonfictionPartReading.Reading?>(previousAnswer.Reading);
                    }, token, literary: true, limits: limits, resolveParagraphReferences: true);
                }
                else
                    (revision, reason) = await NonfictionPartReading.Revise(work.Input, original, Ask,
                        token, literary: true, limits: limits, resolveParagraphReferences: true);
                if (revision != null)
                {
                    var size = FragmentDrafts.Measure(work, revision, limits);
                    for (int correction = 0; !size.Fits && correction < 2; correction++)
                    {
                        step = "Корректировка объёма и самосверка";
                        var corrected = await FragmentDrafts.CorrectLength(work, revision, size, Ask, token);
                        if (corrected == null) break;
                        var next = FragmentDrafts.Measure(work, corrected, limits);
                        revision = corrected;
                        if (next.Retelling == size.Retelling) break;
                        size = next;
                    }
                    var doubts = (response?.Doubts ?? []).Where(d => d != null && !string.IsNullOrWhiteSpace(d.Note) &&
                        d.Sources is { Length: > 0 } && d.Sources.Distinct().Count() == d.Sources.Length &&
                        d.Sources.All(id => id > 0 && id <= work.Input.Rows.Length)).ToArray();
                    NonfictionPartReading.Review? verification = null;
                    if (size.Fits)
                    {
                        verification = await VerifyMeaning(revision);
                        if (verification.Accepted)
                        {
                            ResultStore.Write(checkedFile, new { revision, doubts, verification = verification.Reason });
                            CompleteFragment();
                            progress.Report(new(Number: number, Size: size.Retelling));
                            return true;
                        }
                    }
                    rejectedByLength = !size.Fits;
                    reason = rejectedByLength ? new FragmentDrafts.LengthRejected(size).Message :
                        "Отчёт самосверки отсутствует или содержит неверные номера строк.";
                    if (verification != null) reason = "Сверка смысла: " + verification.Reason;
                    var draftSize = FragmentDrafts.Measure(work, draft!, limits);
                    if ((rejectedByLength || verification != null) && draftSize.Fits)
                    {
                        step = "Сверка исходного черновика без переписывания";
                        progress.Report(new($"Правка · {range} · {step} · принято {checkedCount} из {pending.Length}"));
                        AppLog.Write("fragment.review.request", new { number, step, checkedCount });
                        var verified = await NonfictionPartReading.Verify(work.Input, draft!,
                            async (_, _, _) => await VerifyMeaning(draft!), null, token);
                        if (verified.Edition != null)
                        {
                            revision = draft! with { Edition = verified.Edition };
                            ResultStore.Write(checkedFile, new { revision, doubts = Array.Empty<NonfictionPartReading.RevisionDoubt>(),
                                verification = verified.Reason });
                            CompleteFragment();
                            progress.Report(new(Number: number, Size: FragmentDrafts.Measure(work, revision, limits).Retelling));
                            return true;
                        }
                        reason += " Сверка отклонила исходный черновик. " + verified.Reason;
                        step = "Точечная правка по смысловой сверке";
                        var repaired = await FragmentCompression.Shorten(work, draft!, draftSize, AskEditor, token, reason);
                        if (repaired != null)
                        {
                            ResultStore.Write(checkedFile, new { revision = repaired, doubts = Array.Empty<NonfictionPartReading.RevisionDoubt>() });
                            CompleteFragment();
                            progress.Report(new(Number: number, Size: FragmentDrafts.Measure(work, repaired, limits).Retelling));
                            return true;
                        }
                    }
                }
            }
            catch (JsonException error) when (exchange?.Answer != null)
            {
                reason = "Не удалось разобрать JSON ответа. " + error.Message;
            }
            catch (GenerationInterruptedException error) when (exchange != null && !token.IsCancellationRequested)
            {
                string answer = error.Trace + ".content.txt";
                if (File.Exists(answer)) exchange = exchange with { Answer = ResultStore.ReadText(answer) };
                reason = AppLog.Redact(error.Message);
            }
            bool defer = deferRejected && (rejectedByLength || exchange?.Answer != null);
            progress.Report(new($"Правка {(defer ? "отложена" : "остановлена")} · {range} · {step}. {reason}"));
            AppLog.Write("fragment.review.rejected", new { number, step, reason, folder });
            if (exchange != null)
            {
                ResultStore.Write(rejectedFile, new { range, step, reason, rejectedByLength, exchange });
                if (!deferRejected) progress.Report(new(Rejection: new(work, range, step, reason ?? "", exchange)));
            }
            if (defer) { deferred.Add(number); return true; }
            return false;
        }, token, stopAfter: ok => !ok);
        if (completed.Any(ok => !ok)) return false;
        progress.Report(new(deferred.Count == 0
            ? $"Правка завершена · принято {checkedCount} из {pending.Length} готовых черновиков."
            : $"Правка · принято {checkedCount} из {pending.Length}. Отложены фрагменты: {string.Join(", ", deferred.Order())}."));
        return checkedCount == pending.Length;
    }

    private static (string Current, string Previous) ReviewFolders(FragmentDrafts.Work work, string writer,
        NonfictionPartReading.Candidate draft)
    {
        string directory = Path.ChangeExtension(work.File, "review");
        string current = SignificanceSession.Hash(new
        {
            writer, draft, NonfictionPartReading.SelfCheckPrompt, NonfictionGraphPipeline.LiteraryStyle,
            NonfictionLocalModel.ReviewOutput
        });
        string previous = SignificanceSession.Hash(new
        {
            writer, draft, NonfictionPartReading.RevisionPrompt, NonfictionPartReading.ReviewPrompt,
            NonfictionGraphPipeline.LiteraryStyle
        });
        return (Path.Combine(directory, current), Path.Combine(directory, previous));
    }

    // Отказ сохраняется как отдельное состояние проверки. Его можно показать пользователю, не принимая
    // отклонённый текст за рабочую редакцию.
    private static NonfictionPartReading.SelfCheckedRevision? RestoreRejectedReview(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var saved = ResultStore.Read<JsonElement>(path);
            if (saved.ValueKind != JsonValueKind.Object ||
                !saved.TryGetProperty("exchange", out var exchange) || exchange.ValueKind != JsonValueKind.Object ||
                !exchange.TryGetProperty("Answer", out var answer) || answer.ValueKind != JsonValueKind.String)
                return null;
            return RetellingProtocol.Parse<NonfictionPartReading.SelfCheckedRevision>(answer.GetString()!);
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            AppLog.Write("fragment.review.restore.rejection.failed", error: error);
            return null;
        }
    }

    private static NonfictionPartReading.Candidate? RestoreAcceptedReview(string current, string previous)
    {
        if (File.Exists(current))
            return ResultStore.Read<JsonElement>(current).GetProperty("revision").Deserialize<NonfictionPartReading.Candidate>();
        return File.Exists(previous) ? ResultStore.Read<NonfictionPartReading.Candidate>(previous) : null;
    }
}
