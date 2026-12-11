namespace BookForm;

internal static partial class SceneRetelling
{
    internal const string ActorAuditPolicy = "scene-actors-v1";
    private static readonly object ActorAudit = ArrayOf(ObjectOf(new()
    {
        ["id"] = Num,
        ["edits"] = ArrayOf(ObjectOf(new() { ["before"] = Str, ["after"] = Str, ["reason"] = Str }))
    }));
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
    private sealed record ActorAuditResult(string Text, ActorEdit[] Edits);
    private sealed record ActorAuditWork(Scene Scene, ActorAuditInput Input, string Checkpoint);

    internal static bool ActorAuditCompleted(RetellingResult? result) =>
        result?.IntegrityPolicy == ActorAuditPolicy &&
        result.Integrity?.Checks.Any(check => check.Key == "actor-attribution" && check.Complete) == true;

    private static async Task<(int[] Scenes, int Edits)> AuditActors(Scene[] scenes, string source,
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

        int completed = 0, edits = 0;
        void Apply(ActorAuditWork item, ActorAuditResult result)
        {
            int index = item.Scene.Id-1;
            paragraphs[index] = paragraphs[index] with { Text = result.Text };
            Interlocked.Add(ref edits,result.Edits.Length);
            report(Interlocked.Increment(ref completed),work.Length);
        }

        var pending = new List<ActorAuditWork>();
        foreach (var item in work)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(item.Checkpoint)) Apply(item,ResultStore.Read<ActorAuditResult>(item.Checkpoint));
            else pending.Add(item);
        }

        await Parallel.ForEachAsync(pending.Chunk(6),options,async (batch,token) =>
        {
            using var route = RetellingAccounting.Route("scene-actors","scene-actors",model,directory);
            var remaining = batch;
            for (int attempt=0; attempt<2 && remaining.Length>0; attempt++)
            {
                var byId = remaining.ToDictionary(item=>item.Scene.Id,item=>item.Input);
                var verdicts = await Query<ActorVerdict>(remaining.Select(item=>item.Scene).ToArray(),
                    scene=>new {id=scene.Id,original=byId[scene.Id].Original,draft=byId[scene.Id].Draft,
                        previousOriginal=byId[scene.Id].PreviousOriginal},
                    attempt==0?ActorAuditPrompt:ActorAuditPrompt+" Дай ответ по всем id. Перед отправкой проверь, что каждый before скопирован из draft без изменений.",
                    ActorAudit,ask,token);
                var proposed = verdicts.OfType<ActorVerdict>().ToLookup(verdict=>verdict.Id);
                var needsRetry = new List<ActorAuditWork>();
                foreach (var item in remaining)
                {
                    var answers = proposed[item.Scene.Id].Take(2).ToArray();
                    if (answers.Length!=1 || !TryApplyActorEdits(item.Input.Draft,answers[0].Edits,out var text))
                    {
                        needsRetry.Add(item);
                        continue;
                    }
                    var result = new ActorAuditResult(text,answers[0].Edits);
                    ResultStore.Write(item.Checkpoint,result);
                    Apply(item,result);
                }
                remaining = needsRetry.ToArray();
            }
            if (remaining.Length>0)
                throw new InvalidDataException($"Модель {model} не вернула применимую сверку действий для сцен {string.Join(", ",remaining.Select(item=>item.Scene.Id))}. Проверенные сцены сохранены.");
        });
        return (work.Select(item=>item.Scene.Id).ToArray(),edits);
    }

    private static bool TryApplyActorEdits(string draft, ActorEdit[]? edits, out string text)
    {
        text = draft;
        if (edits==null) return false;
        foreach (var edit in edits)
        {
            if (edit==null || string.IsNullOrWhiteSpace(edit.Before) || edit.After==null) return false;
            int at = text.IndexOf(edit.Before,StringComparison.Ordinal);
            if (at<0 || text.IndexOf(edit.Before,at+1,StringComparison.Ordinal)>=0) return false;
            int end=at+edit.Before.Length;
            if (edit.After.Length==0 && at>0 && text[at-1]==' ' && end<text.Length && text[end]==' ')end++;
            text = text[..at]+edit.After+text[end..];
        }
        text=text.Trim();
        return text.Length>0;
    }
}
