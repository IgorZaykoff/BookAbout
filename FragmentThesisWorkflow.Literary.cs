using System.Text.Json;

namespace BookForm;

internal sealed partial class FragmentThesisWorkflow
{
    internal async Task<bool> Literary(BookDocument book, string bookFolder, string writer, FragmentDrafts.Work[] work,
        FragmentTextLimits limits, bool deferRejected, IProgress<Update> progress, CancellationToken token)
    {
        int accepted = 0;
        void CompleteFragment()
        {
            int done = Interlocked.Increment(ref accepted);
            MelloMeter.Current?.Detail("Литературная редактура · готов очередной фрагмент", done, work.Length);
        }
        var deferred = new System.Collections.Concurrent.ConcurrentBag<int>();
        var notes = NonfictionLiteraryPass.ReadFootnotes(Path.Combine(bookFolder, "source.fb2"));
        (NonfictionPassage Passage, Dictionary<string, NonfictionSource> Sources, FragmentDrafts.Size Original,
            NonfictionLiteraryPass.Reply? Reply) Read(LiteraryFragment fragment, int index)
        {
            var sources = fragment.Document.Sources.ToDictionary(row => row.Id);
            var passage = NonfictionLiteraryPass.RemoveFootnotes(fragment.Passage,sources,notes);
            var original = FragmentDrafts.Original(work[index].Input.Rows);
            var reply = fragment.Paths.Select(path => RestoreWorkspaceLiterary(path,passage,sources,notes,original,limits))
                .FirstOrDefault(saved => saved != null);
            return (passage, sources, original, reply);
        }

        while (accepted < work.Length)
        {
            token.ThrowIfCancellationRequested();
            var fragment = PrepareLiteraryFragment(book.Title, book.Author, writer, work[accepted], limits);
            if (fragment == null || Read(fragment, accepted).Reply == null) break;
            accepted++;
        }
        MelloMeter.Current?.Detail("Литературная редактура · сохранённые фрагменты", accepted, work.Length);
        if (accepted == work.Length) return accepted > 0;
        await using var model = openModel(writer, NonfictionLocalModel.ReviewOutput, null);
        {
            var completed = await ParallelWork.Map(Enumerable.Range(accepted, work.Length - accepted).ToArray(),
                await model.WorkersFor("thesis-fragment-literary", token), async index =>
            {
                token.ThrowIfCancellationRequested();
                var fragment = PrepareLiteraryFragment(book.Title,book.Author,writer,work[index],limits);
                if (fragment == null)
                {
                    progress.Report(new($"Литературная редактура · для фрагмента № {index+1} нужна правка в заданном объёме · готово {accepted} из {work.Length}."));
                    return false;
                }
                string path = fragment.Paths[0];
                var rows = work[index].Input.Rows;
                var (passage, sources, original, reply) = Read(fragment, index);
                if (reply == null)
                {
                    progress.Report(new($"Литературная редактура · фрагмент № {index+1} · готово {accepted} из {work.Length}."));
                    var payload = new { book.Author,
                        limits = FragmentDrafts.Limits(rows,limits), blocks = NonfictionLiteraryPass.PromptBlocks(passage,sources,notes) };
                    string json = JsonSerializer.Serialize(payload,NonfictionGraphModels.Json);
                    string prompt = NonfictionLiteraryPass.PromptFor(limits) +
                        "\nВ предложении со сравнением явно оставь оба объекта, критерий и существенные условия. Сохраняй вероятность и ограничения.";
                    string basePrompt = prompt;
                    string? raw = SavedLiteraryAnswer(path, passage.Id);
                    string? reason = null;
                    string? editorialFeedback = null;
                    bool rejectedResponse = false;
                    bool triedVerifiedProse = false;
                    string requests = Path.ChangeExtension(path,"requests");

                    Task<string> Ask(string operation, string system, object input, int output, CancellationToken ct) =>
                        model.Ask(operation, system, JsonSerializer.Serialize(input, NonfictionGraphModels.Json), output, requests, ct);

                    async Task<string?> MeaningIssue(NonfictionLiteraryPass.Reply candidate)
                    {
                        var texts = candidate.Blocks.ToDictionary(row => row.Id, row => row.Text);
                        var ordered = NonfictionLiteraryPass.PublishedOrder(passage, candidate).Select(block => texts[block.Id]);
                        var verdict = await FragmentCompression.Verify(rows, ordered, Ask, token);
                        if (!verdict.Accepted) return "Сверка смысла: " + verdict.Reason;
                        ResultStore.Write(Path.ChangeExtension(path,"meaning-verdict.json"), verdict);
                        return null;
                    }

                    async Task<NonfictionLiteraryPass.Reply?> TryVerifiedProse()
                    {
                        triedVerifiedProse = true;
                        try
                        {
                            var (candidate, verdict) = await NonfictionLiteraryPass.ReviewForPublication(
                                passage, sources, notes, original, limits, (system, input, ct) =>
                                {
                                    bool assess = system == NonfictionLiteraryPass.PublicationReviewPrompt;
                                    AppLog.Write("fragment.literary.request", new { number = index+1, accepted,
                                        pass = assess ? "publication-review" : "selected-blocks" });
                                    return Ask("thesis-fragment-literary-acceptance", system, input,
                                        assess ? 900 : NonfictionLocalModel.ReviewOutput, ct);
                                }, token);
                            editorialFeedback = candidate == null ? verdict?.Reason : await MeaningIssue(candidate);
                            if (candidate == null || editorialFeedback != null) return null;
                            ResultStore.Write(Path.ChangeExtension(path,"editorial-verdict.json"), verdict);
                            return candidate;
                        }
                        catch (JsonException error)
                        {
                            AppLog.Write("fragment.literary.verdict.invalid", new { number = index+1 }, error);
                            return null;
                        }
                    }

                    try
                    {
                        if (raw != null)
                        {
                            reply = await TryVerifiedProse();
                            if (reply != null)
                            {
                                ResultStore.Write(path, reply);
                                CompleteFragment();
                                return true;
                            }
                        }
                        for (int pass = 0; pass <= 2; pass++)
                        {
                            if (pass != 0 || raw == null)
                            {
                                if (raw != null)
                                {
                                    prompt = basePrompt + "\nИсправь замечания из feedback в rejectedAnswer. " +
                                        "Сверяйся только с принятыми блоками, сохраняй их id и полный смысл. " +
                                        "Начни с принятых блоков. Редактируй выборочно: удачные формулировки можно оставить дословно. " +
                                        "Если новый текст блока утратил смысл или разросся без пользы, верни принятую формулировку. " +
                                        "Верни полный исправленный JSON.";
                                    string feedback = string.Join(" ", new[] { reason, editorialFeedback }
                                        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
                                    if (reply is { Blocks: not null })
                                    {
                                        var report = NonfictionLiteraryPass.Measure(reply, original, limits);
                                        if (!report.Fits) feedback += " " + report.Adjustment();
                                    }
                                    json = JsonSerializer.Serialize(new { payload.Author, payload.limits, payload.blocks,
                                        rejectedAnswer = raw, feedback }, NonfictionGraphModels.Json);
                                }
                                raw = null;
                                rejectedResponse = false;
                                AppLog.Write("fragment.literary.request", new { number = index+1, accepted, pass });
                                raw = await model.Ask("thesis-fragment-literary",prompt,json,NonfictionLocalModel.ReviewOutput,
                                    Path.ChangeExtension(path,"requests"),token);
                            }
                            try
                            {
                                reply = null;
                                reply = NonfictionLiteraryPass.RemoveFootnotes(
                                    RetellingProtocol.Parse<NonfictionLiteraryPass.Reply>(raw),passage,sources,notes);
                                var issues = NonfictionLiteraryPass.AcceptanceIssues(reply,passage,sources,notes,original,limits);
                                reason = issues.Length == 0 ? await MeaningIssue(reply!) : string.Join(" ",issues.Select(issue => issue.Reason));
                            }
                            catch (JsonException error) { reason = "Не удалось разобрать JSON ответа. " + error.Message; }
                            rejectedResponse = reason != null;
                            if (!rejectedResponse) break;
                            if (!triedVerifiedProse && await TryVerifiedProse() is { } verified)
                            {
                                reply = verified;
                                reason = null;
                                break;
                            }
                        }
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && error is JsonException or IOException or InvalidOperationException or System.Net.Http.HttpRequestException)
                    {
                        reason = AppLog.Redact(error.Message);
                        if (error is GenerationInterruptedException interrupted && File.Exists(interrupted.Trace+".content.txt"))
                            raw = ResultStore.ReadText(interrupted.Trace+".content.txt");
                    }
                    if (reason != null)
                    {
                        string wire = ContextPack.Pack(json);
                        string system = prompt + (wire==json ? "" : ContextPack.Instructions);
                        ResultStore.Write(Path.ChangeExtension(path,"rejected.json"),
                            new { Part=index+1, passage.Id, Reason=reason, Prompt=system, Input=payload, Answer=raw, Size=original, Limits=limits });
                        progress.Report(new($"Литературная редактура остановлена · № {index+1} · готово {accepted} из {work.Length}. {reason}"));
                        AppLog.Write("fragment.literary.rejected", new { number = index+1, accepted, reason });
                        if (deferRejected && rejectedResponse) { deferred.Add(index+1); return true; }
                        if (!deferRejected && raw != null)
                            progress.Report(new(Rejection: new(work[index], $"Фрагмент № {index+1}", "Литературная редактура", reason, new(system, wire, raw))));
                        return false;
                    }
                    ResultStore.Write(path,reply!);
                }
                CompleteFragment();
                return true;
            }, token, stopAfter: ok => !ok);
            if (completed.Any(ok => !ok)) return false;
            progress.Report(new(deferred.Count == 0
                ? $"Литературная редактура завершена · готово {accepted} из {work.Length}."
                : $"Литературная редактура · готово {accepted} из {work.Length}. Отложены фрагменты: {string.Join(", ", deferred.Order())}."));
            return work.Length > 0 && deferred.Count == 0;
        }
    }

    internal sealed record LiteraryFragment(BookDocument Book, NonfictionDocument Document, NonfictionPassage Passage,
        string[] Paths, string[] LegacyPaths);

    internal static LiteraryFragment? PrepareLiteraryFragment(string title, string author, string writer, FragmentDrafts.Work work,
        FragmentTextLimits? limits = null)
    {
        string reviewDirectory = Path.ChangeExtension(work.File, "review");
        string literaryDirectory = Path.Combine(reviewDirectory, "literary");
        if (!File.Exists(work.File)) return null;
        var draft = ResultStore.Read<NonfictionPartReading.Candidate>(work.File);
        if (!NonfictionPartReading.Matches(work.Input, draft) ||
            limits != null && !FragmentDrafts.Measure(work, draft, limits).Fits) return null;
        var (current, previous) = ReviewFolders(work, writer, draft);
        var revision = RestoreAcceptedReview(Path.Combine(current, "accepted.json"), Path.Combine(previous, "accepted.json"));
        if (revision == null || !NonfictionPartReading.Matches(work.Input,revision) ||
            limits != null && !FragmentDrafts.Measure(work, revision, limits).Fits) return null;

        var input = work.Input;
        string original = string.Concat(input.Rows.Select(r => r.Text));
        var book = new BookDocument("",title,author,original,"");
        var id = input.Part.Id;
        var document = ReaderThesisLayout.Arrange(NonfictionPartsProjection.Build(book,id,input.Rows,[input],
            new(){[id]=revision.Edition},new(){[id]="Правка"},[],[]));
        var passage = document.Passages.SingleOrDefault(p => p.Id == id);
        if (passage == null) return null;
        // Early fragment runs placed the author in Title, leaving Author empty in the checkpoint key.
        string[] Paths(bool legacy) => new[] {book,book with {Author=""}}
            .Select(b => NonfictionLiteraryPass.Key(b,document,passage,legacy)).Distinct()
            .Select(key => Path.Combine(literaryDirectory,key + ".json")).ToArray();
        return new(book, document, passage, Paths(false), Paths(true));
    }

    private static string? SavedLiteraryAnswer(string path, string id)
    {
        string rejected = Path.ChangeExtension(path,"rejected.json");
        if (!File.Exists(rejected)) return null;
        var saved = ResultStore.Read<JsonElement>(rejected);
        if (saved.ValueKind != JsonValueKind.Object) return null;
        if (saved.TryGetProperty("blocks", out _) || saved.TryGetProperty("Blocks", out _)) return saved.GetRawText();
        return saved.TryGetProperty("Id", out var owner) && owner.GetString() == id &&
            saved.TryGetProperty("Answer", out var answer) && answer.ValueKind == JsonValueKind.String ? answer.GetString() : null;
    }

    private static NonfictionLiteraryPass.Reply? RestoreWorkspaceLiterary(string path, NonfictionPassage passage,
        IReadOnlyDictionary<string,NonfictionSource> sources, IReadOnlyDictionary<string,string> notes,
        FragmentDrafts.Size original, FragmentTextLimits limits)
    {
        if (File.Exists(path))
        {
            var reply = NonfictionLiteraryPass.RemoveFootnotes(ResultStore.Read<NonfictionLiteraryPass.Reply>(path),passage,sources,notes);
            if (NonfictionLiteraryPass.AcceptanceIssues(reply,passage,sources,notes,original,limits).Length==0) return reply;
        }
        return null;
    }

    internal sealed record WorkspaceReading(LiteraryFragment Fragment, NonfictionPassage Result);

    internal static (List<WorkspaceReading> Readings, ReaderPackage? Package) BuildLiteraryPackage(string bookFolder,
        BookDocument book, string edited, string writer, FragmentDrafts.Work[] work, CancellationToken token,
        FragmentTextLimits? limits = null)
    {
        var saved = new List<LiteraryFragment>();
        foreach (var item in work)
        {
            token.ThrowIfCancellationRequested();
            var fragment = PrepareLiteraryFragment(book.Title,book.Author,writer,item,limits);
            if (fragment != null) saved.Add(fragment);
        }
        bool current = limits != null || saved.Any(fragment => fragment.Paths.Any(File.Exists));
        var readings = new List<WorkspaceReading>();
        foreach (var fragment in saved)
        {
            string? path = (current ? fragment.Paths : fragment.LegacyPaths).FirstOrDefault(File.Exists);
            if (path == null) continue;
            var reply = ResultStore.Read<NonfictionLiteraryPass.Reply>(path);
            if (NonfictionLiteraryPass.Issues(reply,fragment.Passage,additionBudget:int.MaxValue).Length>0) continue;
            if (limits != null && !NonfictionLiteraryPass.Measure(reply, FragmentDrafts.MeasureText(fragment.Book.Text), limits).Fits)
                continue;
            var texts = reply.Blocks.ToDictionary(row => row.Id,row => row.Text.Trim());
            var result = fragment.Passage with
            {
                Blocks = NonfictionLiteraryPass.PublishedOrder(fragment.Passage, reply)
                    .Select(block => block with {Text=texts[block.Id]}).ToArray()
            };
            readings.Add(new(fragment,result));
        }
        return (readings, readings.Count == 0 ? null : NonfictionExport.Workspace(bookFolder,book,edited,
            readings.Select(item => (item.Result,item.Fragment.Document.Sources)).ToArray(), preserveBlockOrder: true));
    }
}
