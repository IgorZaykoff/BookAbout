// Группирует сцены для пакетного написания сжатого пересказа по плану. После ответа раскладывает текст
// обратно по сценам в авторском порядке.

namespace BookForm;

internal static partial class SceneRetelling
{
    private sealed record CompactRow(int Id, string Text, string Event, string[] Actors, string Thread,
        string Consequence, int Weight, int CauseId, string[] Aliases, string? Perspective = null,int SetupId=0);
    private sealed record CompactPacket(RetellingParagraph[] Paragraphs, SceneNote[] Notes, int VerbatimCharacters);
    private sealed record CompactScene(string Prefix, string Tail, int GeneratedTarget);
    private static readonly object CompactResponse = ArrayOf(ObjectOf(new()
    {
        ["id"] = Num, ["text"] = Str, ["event"] = Str, ["actors"] = ArrayOf(Str), ["thread"] = Str,
        ["consequence"] = Str, ["weight"] = Num, ["causeId"] = Num, ["setupId"] = Num, ["aliases"] = ArrayOf(Str), ["perspective"] = Str
    }));
    [BookPrompt(PromptRoute.Plan, "Написание · переход к дословному окончанию сцены")]
    private const string CompactPrompt =
        "Для каждого id верни text: перескажи original художественной прозой по-русски примерно в target знаков. " +
        "Сохрани порядок, смысл действий и мотивы. Если after непуст, далее будет дословный текст from after: " +
        "подведи к нему и не пересказывай его. previous — контекст, не повторяй его. Пиши законченные предложения. " +
        "Покажи слух, воспоминание и намерение в точке их раскрытия. Сохрани, кто их сообщает. " +
        "Если original пуст, верни пустой text.";

    // Keep a contiguous ending from a paragraph boundary when possible. The prefix
    // and the retained text meet at the same source offset, even with whitespace.
    private static CompactScene SplitForWriting(string text, Scene scene, int quota)
    {
        const int minimumBridge = 80;
        int targetTail = (int)(quota * .78);
        var candidates = scene.Lines.Skip(1).Select((line, i) => new
        {
            line.Start,
            WholeParagraph = line.ParagraphNumber != scene.Lines[i].ParagraphNumber
        }).Select(p => new { p.Start, p.WholeParagraph, Length = text.AsSpan(p.Start, scene.End - p.Start).Trim().Length })
          .Where(p => p.Length >= targetTail * .55 && p.Length <= quota - minimumBridge).ToArray();
        var boundary = candidates.OrderBy(p => Math.Abs(p.Length - targetTail) + (p.WholeParagraph ? 0 : targetTail * .15))
            .FirstOrDefault();
        return boundary == null
            ? new(text[scene.Start..scene.End].Trim(), "", quota)
            : new(text[scene.Start..boundary.Start].Trim(), text[boundary.Start..scene.End].Trim(), quota - boundary.Length - 2);
    }

    // Запрос может включать несколько сцен. При сборке ответ соотносится с идентификаторами сцен, чтобы
    // завершение отдельных пакетов не влияло на авторский порядок.
    private static async Task<CompactPacket> WriteCompact(Scene[] packet, string text, int[] quotas,
        IReadOnlyDictionary<int, SceneNote>? map, Func<Scene, int, bool, string> exact, Ask ask, CancellationToken ct,
        SourceNeighbours? neighbours,Dictionary<int,string[]> anchors,object? voice)
    {
        var narrative = packet.Where(scene => !scene.Heading).ToArray();
        var inputs = narrative.ToDictionary(scene => scene.Id, scene => SplitForWriting(text, scene, quotas[scene.Id - 1]));
        object Payload(Scene scene)
        {
            var input = inputs[scene.Id];
            string lead = input.Tail[..Math.Min(240, input.Tail.Length)];
            // For a new map the entire scene is available to annotate in this same request.
            return map == null
                ? new { id = scene.Id, target = input.GeneratedTarget, original = input.Prefix, after = input.Tail,
                    previous = text[Math.Max(0, scene.Start - 240)..scene.Start].Trim(),earlierReadingHint=neighbours?.Hint(scene.Id),sourceAnchors=anchors[scene.Id],voice }
                : new { id = scene.Id, target = input.GeneratedTarget, original = input.Prefix, after = lead,
                    previous = map.GetValueOrDefault(scene.Id - 1)?.Event ?? "", map[scene.Id].Event, map[scene.Id].Consequence, map[scene.Id].Perspective,
                    earlierReadingHint=neighbours?.Hint(scene.Id),sourceAnchors=anchors[scene.Id],voice };
        }

        Dictionary<int, string> drafts;
        Dictionary<int, CompactRow>? cards = null;
        if (map == null)
        {
            var reply = await Query<CompactRow>(narrative, Payload, CompactPrompt + (voice==null?"":PromptSupplement.SceneVoice.Text) +
                PromptSupplement.CompactCards.Text + PromptSupplement.SceneSetup.Text,
                CompactResponse, ask, ct);
            cards = reply.OfType<CompactRow>().DistinctBy(row => row.Id).ToDictionary(row => row.Id);
            drafts = cards.ToDictionary(pair => pair.Key, pair => pair.Value.Text);
        }
        else
        {
            var reply = await Query<Passage>(narrative, Payload, CompactPrompt + (voice==null?"":PromptSupplement.SceneVoice.Text) + PromptSupplement.CompactText.Text, Prose, ask, ct);
            drafts = reply.OfType<Passage>().DistinctBy(row => row.Id).ToDictionary(row => row.Id, row => row.Text);
        }

        int verbatim = 0;
        var paragraphs = new RetellingParagraph[packet.Length];
        var notes = new List<SceneNote>();
        for (int i = 0; i < packet.Length; i++)
        {
            var scene = packet[i];
            int quota = quotas[scene.Id - 1];
            string original = text[scene.Start..scene.End].Trim();
            string rendered = original;
            if (!scene.Heading)
            {
                var input = inputs[scene.Id];
                string generated = FitProse(drafts.GetValueOrDefault(scene.Id)?.Trim() ?? "", input.GeneratedTarget);
                generated = RetellingSeam.TrimDuplicate(generated, input.Tail, original);
                string joined = (generated + "\n\n" + input.Tail).Trim();
                // Prefer the retained ending and a usable transition. A local excerpt is only
                // a recovery for missing output or when it fits the quota substantially better.
                string fallback = exact(scene, quota, true);
                if (generated.Length == 0 || Math.Abs(joined.Length - quota) > quota * .22 &&
                    Math.Abs(fallback.Length - quota) < Math.Abs(joined.Length - quota))
                {
                    rendered = fallback;
                    verbatim += fallback.Length;
                }
                else
                {
                    rendered = joined;
                    verbatim += input.Tail.Length;
                }
            }
            paragraphs[i] = new(rendered, ["scene:" + scene.Id]) { Heading = scene.Heading, IntegrityChecked = true };
            if (map != null) continue;
            var card = cards?.GetValueOrDefault(scene.Id);
            notes.Add(new(scene.Id, string.IsNullOrWhiteSpace(card?.Event) ? original[..Math.Min(200, original.Length)] : card.Event,
                card?.Actors ?? [], card?.Thread ?? "", card?.Consequence ?? "", card?.Weight ?? 2)
            {
                CauseId = card?.CauseId >= packet[0].Id && card.CauseId < scene.Id ? card.CauseId : 0,
                SetupId = card is { SetupId: >0 } && card.SetupId<scene.Id &&
                    (narrative.Any(s=>s.Id==card.SetupId)||neighbours?.Earlier(scene.Id)?.Id==card.SetupId)?card.SetupId:0,
                Aliases = card?.Aliases ?? [], Perspective = card?.Perspective
            });
        }
        return new(paragraphs, notes.ToArray(), verbatim);
    }
}
