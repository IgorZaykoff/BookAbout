// Собирает вариант изложения по подготовленным частям в режиме без полной редакторской проверки. Выход
// сохраняет привязки к использованному материалу.

using System.Text.Json;

namespace BookForm;

internal static class NonfictionUnchecked
{
    internal const string Policy = "unchecked-first-answer-v1";
    [BookPrompt(PromptRoute.Fragments | PromptRoute.ScienceTools, "Написание · черновое изложение фрагмента")]
    internal const string Prompt = "Изложи смысл фрагмента книги связными литературными тезисами по-русски. Сохрани условия, примеры и авторскую интонацию. Верни текст в поле text.";
    internal sealed record Reply(string Text);
    internal sealed record Accepted(NonfictionPartReading.Edition Edition,string Note, bool Failed = false);

    internal static bool IsResult(RetellingResult? result) =>
        result is { Mode: Nonfiction.Mode, Nonfiction.LiteraryPolicy: Policy };

    internal static string Status(RetellingResult result)
    {
        if (string.IsNullOrWhiteSpace(result.Text)) return "Ошибка получения текста";
        return result.Complete ? "Сформирован без проверки" : "Частично сформирован без проверки";
    }

    internal static async Task<RetellingResult> Run(string folder, BookDocument book, string inputs,
        NonfictionSource[] sources, NonfictionParts.Input[] parts, IKinshipModel writer, string writerIdentity,
        CancellationToken token, IProgress<ProcessingProgress>? progress)
    {
        var accepted = new Accepted[parts.Length];
        string experiment = Path.Combine(folder,"working",Policy);
        Directory.CreateDirectory(experiment);
        // Older versions keyed drafts by writer and prompt. The stored source addresses
        // identify reusable text even after those settings change.
        string drafts = Path.Combine(folder,"working","drafts");
        var previous = new Dictionary<string,NonfictionPartReading.Edition>();
        if(Directory.Exists(drafts))
            foreach(string file in Directory.EnumerateFiles(drafts,"*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    var saved=ResultStore.Read<NonfictionPartReading.Candidate>(file).Edition;
                    previous.TryAdd(saved.Part.Id,saved);
                }
                catch(JsonException) { }
            }
        int done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0,parts.Length),
            new ParallelOptions {MaxDegreeOfParallelism=writer.Parallelism,CancellationToken=token}, async (i,ct) =>
        {
            var part = parts[i];
            string key = SignificanceSession.Hash(new {inputs,Part=part.Part});
            string draftKey = SignificanceSession.Hash(new {key,WriterIdentity=writerIdentity,NonfictionGraphPipeline.LiteraryStyle});
            string checkpoint = Path.Combine(experiment,draftKey+".json");
            var saved = File.Exists(checkpoint) ? ResultStore.Read<Accepted>(checkpoint) : null;
            if (saved is { Failed: false } && saved.Edition.Reading.Theses.Length > 0 &&
                !saved.Note.Contains("Ошибка получения текста:", StringComparison.Ordinal))
                accepted[i] = saved;
            else
            {

                NonfictionPartReading.Edition edition;
                string note = "Сформирован без проверки.";
                bool failed = false;
                try
                {
                    if(previous.TryGetValue(part.Part.Id,out var stored) && stored.ReferenceIds.SequenceEqual(part.Part.Sources.Concat(part.Part.Context))) edition=stored;
                    else
                    {
                        string input=string.Join("\n",part.Rows.Select(r=>r.Text));
                        string raw=await writer.ExtractAsync(Prompt,input,ct);
                        string text=raw;
                        try {text=RetellingProtocol.Parse<Reply>(raw)?.Text ?? raw;} catch(JsonException) {}
                        if (string.IsNullOrWhiteSpace(text))
                            throw new InvalidDataException("Модель вернула пустой текст.");
                        edition=FromText(part,text);
                    }
                }
                catch(Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException or
                    JsonException or InvalidDataException or InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    failed = true;
                    note = "Ошибка получения текста: " + AppLog.Redact(e.Message);
                    string partial = e is GenerationInterruptedException interrupted &&
                        File.Exists(interrupted.Trace+".content.txt") ? File.ReadAllText(interrupted.Trace+".content.txt") : "";
                    edition=FromText(part,partial);
                }
                ct.ThrowIfCancellationRequested();
                failed |= edition.Reading.Theses.Length == 0;
                if (failed && !note.StartsWith("Ошибка получения текста", StringComparison.Ordinal))
                    note = "Ошибка получения текста: в сохранённом ответе нет текста.";
                accepted[i] = new(edition with { Part = part.Part with { Focus = edition.Reading.Focus,
                    Status = "draft" } }, note, failed);
                ResultStore.Write(checkpoint, accepted[i]);
            }
            progress?.Report(new("Принято без проверки",Interlocked.Increment(ref done),parts.Length));
        });
        var editions = accepted.Where(a => a.Edition.Reading.Theses.Length > 0)
            .ToDictionary(a => a.Edition.Part.Id, a => a.Edition with { Part = a.Edition.Part with { Status = "draft" } });
        var notes = accepted.ToDictionary(a => a.Edition.Part.Id, a => a.Note);
        var issues = accepted.Where(a => a.Failed).ToDictionary(a => a.Edition.Part.Id, a => a.Note);
        var document = NonfictionPartsProjection.Build(book, inputs, sources, parts, editions, notes, issues, [])
            with { LiteraryPolicy = Policy };
        document=document with {VerificationHash=Nonfiction.Stamp(document)};
        var result = Nonfiction.Project(document, book.Text.Length) with { Complete = parts.Length > 0 && accepted.All(a => !a.Failed) };
        ResultStore.Write(Path.Combine(experiment,"result.json"),result);
        return result;
    }

    private static NonfictionPartReading.Edition FromText(NonfictionParts.Input part,string text)
    {
        string focus=part.Part.Section;
        var sources=part.Rows.Select((_,i)=>i+1).ToArray();
        NonfictionPartReading.Thesis[] theses=string.IsNullOrWhiteSpace(text)?[]:
            [new(text,"claim","Автор","author","",sources)];
        return new(part.Part,new(focus,theses,[],[]),part.Rows.Concat(part.Context).Select(r=>r.Id).ToArray());
    }
}
