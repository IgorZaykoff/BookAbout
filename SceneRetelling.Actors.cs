// Сверяет, кто совершил действие или произнёс реплику в сцене. При применении коррекции отдельно
// отслеживает подстановку длинного фрагмента оригинала.

namespace BookForm;

internal static partial class SceneRetelling
{
    internal const string ActorAuditPolicy = "scene-actors-v1";
    private static readonly object ActorAudit = ArrayOf(ObjectOf(new()
    {
        ["id"] = Num,
        ["edits"] = ArrayOf(ObjectOf(new() { ["before"] = Str, ["after"] = Str, ["reason"] = Str }))
    }));
    [BookPrompt(PromptRoute.Scenes, "Качество · кто действует и кому принадлежит реплика", Layer = PromptLayer.Actors)]
    private const string ActorAuditPrompt =
        "Для КАЖДОЙ сцены верни id и edits, включая пустой массив для сцены без замечаний. " +
        "Сверь original с draft только по участникам действий, реплик, мыслей и решений: кто действует, говорит, приказывает, " +
        "к кому обращается и кого касается действие. Имена и прозвища могут обозначать одного персонажа. " +
        "Проверь местоимения и переходы между предложениями. Если draft из-за местоимения или пропущенного имени " +
        "позволяет приписать существенное действие другому персонажу, прямо назови нужного персонажа по original. " +
        "previousOriginal дан для контекста. Не правь стиль и объём, не добавляй пропущенные события. " +
        "Для каждой ошибки укажи before (короткий непрерывный фрагмент draft, дословно, встречается один раз), " +
        "after (его замена) и reason (кто на самом деле совершил действие). Правки не должны пересекаться. " +
        "Если before включает имя или уточнение после местоимения, оставь его в after, когда оно по-прежнему нужно.";

    private sealed record ActorEdit(string Before, string After, string Reason);
    private sealed record ActorVerdict(int Id, ActorEdit[] Edits);
    private sealed record ActorAuditInput(int Id, string Original, string Draft, string PreviousOriginal);
    private sealed record ActorAuditResult(string Text, ActorEdit[] Edits, string? Model = null, int Unapplied = 0, int InsertedPassages = 0);
    private sealed record ActorAuditWork(Scene Scene, ActorAuditInput Input, string Checkpoint);

    internal static bool ActorAuditCompleted(RetellingResult? result) =>
        result?.IntegrityPolicy == ActorAuditPolicy &&
        result.Integrity?.Checks.Any(check => check.Key == "actor-attribution" && check.Complete) == true;

    // При пакетной сверке сохраняет соответствие вопроса конкретной сцене. Обновление текста должно
    // оставлять читаемую редакцию по завершении проверки.
    private static async Task<(int[] Scenes, int Edits, int Unapplied, int InsertedPassages, string Models)> AuditActors(Scene[] scenes, string source,
        RetellingParagraph[] paragraphs, string edition, Ask ask, ParallelOptions options,
        Action<int,int> report, string model)
    {
        string directory = Path.Combine(edition, ActorAuditPolicy);
        var work = scenes.Where(s => !s.Heading).Select(scene =>
        {
            string previous = "";
            if (scene.Id > 1 && scenes[scene.Id-2] is { Heading: false } preceding && preceding.Chapter == scene.Chapter)
                previous = source[Math.Max(preceding.Start, preceding.End-360)..preceding.End].Trim();
            var input = new ActorAuditInput(scene.Id, source[scene.Start..scene.End].Trim(), paragraphs[scene.Id-1].Text, previous);
            string hash = SignificanceSession.Hash(input);
            return new ActorAuditWork(scene, input, Path.Combine(directory,$"{scene.Id}-{hash}.json"));
        }).ToArray();

        var reviewers = new System.Collections.Concurrent.ConcurrentDictionary<string,int>(StringComparer.Ordinal);
        int completed = 0, edits = 0, unapplied = 0, insertedPassages = 0;
        void Apply(ActorAuditWork item, ActorAuditResult result)
        {
            int index = item.Scene.Id-1;
            paragraphs[index] = paragraphs[index] with { Text = result.Text };
            reviewers.AddOrUpdate(result.Model ?? "модель не записана", 1, (_, count) => count + 1);
            Interlocked.Add(ref edits,result.Edits.Length);
            Interlocked.Add(ref unapplied,result.Unapplied);
            Interlocked.Add(ref insertedPassages,result.InsertedPassages);
            report(Interlocked.Increment(ref completed),work.Length);
        }

        var pending = new List<ActorAuditWork>();
        foreach (var item in work)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(item.Checkpoint)) { pending.Add(item); continue; }
            var saved = ResultStore.Read<ActorAuditResult>(item.Checkpoint);
            if (saved.Edits.Any(edit => InsertsSourcePassage(edit,item.Input.Original)) &&
                ApplyActorEdits(item.Input,saved.Edits,saved.Model) is {} repaired)
            {
                saved = repaired with { Unapplied = saved.Unapplied + repaired.Unapplied,
                    InsertedPassages = saved.InsertedPassages + repaired.InsertedPassages };
                ResultStore.Write(item.Checkpoint,saved);
            }
            Apply(item,saved);
        }

        await Parallel.ForEachAsync(pending.Chunk(6),options,async (batch,token) =>
        {
            using var route = RetellingAccounting.Route("scene-actors","scene-actors",model,directory);
            var remaining = batch;
            var partial = new Dictionary<int,ActorAuditResult>();
            var attemptedModels=new HashSet<string>(StringComparer.Ordinal);
            bool missingVerdicts=false;
            for (int attempt=0; attempt<2 && remaining.Length>0; attempt++)
            {
                var byId = remaining.ToDictionary(item=>item.Scene.Id,item=>item.Input);
                using var reviewer = new ModelAttribution();
                string instruction=attempt==0?ActorAuditPrompt:ActorAuditPrompt+PromptSupplement.ActorRetry.Text;
                object Payload(Scene scene,int requestId)=>new {id=requestId,original=byId[scene.Id].Original,
                    draft=byId[scene.Id].Draft,previousOriginal=byId[scene.Id].PreviousOriginal};
                var verdicts=new List<ActorVerdict>();
                if(attempt>0 && missingVerdicts)
                {
                    // Some models enumerate from one and return only their first scene.
                    // Each recovery request contains exactly one input with local ID 1.
                    foreach(var item in remaining)
                    {
                        var single=await Query<ActorVerdict>([item.Scene],s=>Payload(s,1),instruction,ActorAudit,ask,token);
                        verdicts.AddRange(single.OfType<ActorVerdict>().Where(v=>v.Id==1).Select(v=>v with {Id=item.Scene.Id}));
                    }
                }
                else verdicts.AddRange(await Query<ActorVerdict>(remaining.Select(item=>item.Scene).ToArray(),
                    s=>Payload(s,s.Id),instruction,ActorAudit,ask,token));
                var proposed = verdicts.OfType<ActorVerdict>().ToLookup(verdict=>verdict.Id);
                if(reviewer.Models is {} actual)attemptedModels.Add(actual);
                var needsRetry = new List<ActorAuditWork>();
                foreach (var item in remaining)
                {
                    var answers = proposed[item.Scene.Id].Take(2).ToArray();
                    if(answers.Length!=1)missingVerdicts=true;
                    var result = answers.Length == 1 ? ApplyActorEdits(item.Input,answers[0].Edits,reviewer.Models) : null;
                    if (result?.Unapplied != 0)
                    {
                        // A valid verdict may quote text absent from this draft. Preserve the
                        // draft and count these unapplied edits after the targeted retry.
                        if (result != null &&
                            (!partial.TryGetValue(item.Scene.Id,out var prior) || result.Edits.Length > prior.Edits.Length ||
                             result.Edits.Length==prior.Edits.Length && result.Unapplied<prior.Unapplied))
                            partial[item.Scene.Id] = result;
                        if (attempt == 0 || !partial.TryGetValue(item.Scene.Id,out result))
                        {
                            needsRetry.Add(item);
                            continue;
                        }
                    }
                    ResultStore.Write(item.Checkpoint,result);
                    Apply(item,result);
                }
                remaining = needsRetry.ToArray();
            }
            if (remaining.Length>0)
                throw new InvalidDataException($"Модель {(attemptedModels.Count>0?string.Join(", ",attemptedModels):model)} не вернула применимую сверку действий для сцен {string.Join(", ",remaining.Select(item=>item.Scene.Id))}. Проверенные сцены сохранены.");
        });
        return (work.Select(item=>item.Scene.Id).ToArray(),edits,unapplied,insertedPassages,
            string.Join(", ", reviewers.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} ({pair.Value})")));
    }

    // A proposed attribution edit can instead paste a whole omitted exchange from the source.
    // Require a long copied span absent from the replaced phrase, not just a longer character name.
    private static bool InsertsSourcePassage(ActorEdit edit,string original)
    {
        const int span = 100;
        if (edit.After.Length - edit.Before.Length < 160) return false;
        for (int at = 0; at + span <= edit.After.Length; at += span / 2)
        {
            string excerpt = edit.After.Substring(at,span);
            if (original.Contains(excerpt,StringComparison.Ordinal) && !edit.Before.Contains(excerpt,StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // Применение привязано к сцене и материалу исходного текста. Содержательную коррекцию нужно отличать
    // от вставки большой части оригинала вместо краткого пересказа.
    private static ActorAuditResult? ApplyActorEdits(ActorAuditInput input, ActorEdit[]? edits, string? model)
    {
        if (edits == null) return null;
        string draft = input.Draft;
        int inserted = 0;
        var matches = new List<(int Start,int End,ActorEdit Edit)>();
        foreach (var edit in edits)
        {
            if (edit == null || string.IsNullOrWhiteSpace(edit.Before) || edit.After == null) continue;
            int at = draft.IndexOf(edit.Before,StringComparison.Ordinal);
            if (at < 0 || draft.IndexOf(edit.Before,at+1,StringComparison.Ordinal) >= 0) continue;
            if (InsertsSourcePassage(edit,input.Original)) { inserted++; continue; }
            int end=at+edit.Before.Length;
            if (edit.After.Length==0 && at>0 && draft[at-1]==' ' && end<draft.Length && draft[end]==' ')end++;
            if (matches.Any(m => at < m.End && end > m.Start)) continue;
            matches.Add((at,end,edit));
        }
        string text = draft;
        foreach (var match in matches.OrderByDescending(m => m.Start))
            text = text[..match.Start] + match.Edit.After + text[match.End..];
        return string.IsNullOrWhiteSpace(text) ? null :
            new(text.Trim(),matches.Select(m=>m.Edit).ToArray(),model,edits.Length-matches.Count-inserted,inserted);
    }
}
