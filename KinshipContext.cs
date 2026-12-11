// Укладывает сведения о персонажах и отношениях в контекст модели. Локальный запрос получает проекцию
// накопленного графа в рамках своего бюджета.

using System.Text.Json;
namespace BookForm;

public sealed record ContextBudget(int Capacity, int AnswerReserve, int SafetyReserve, bool Exact)
{
    public int InputLimit => Math.Min(StoryProtocol.InputLimit, Capacity - AnswerReserve - SafetyReserve);
    public int AvailableInput => Math.Max(0, Capacity - AnswerReserve - SafetyReserve);
    public ContextBudget Fit(int inputTokens) => inputTokens <= InputLimit ? this : throw new InvalidDataException($"Вход {inputTokens} токенов превышает бюджет {InputLimit}. Требуется меньшая аналитическая порция, а не большее окно.");

    internal ContextBudget ForLocalRequest(int inputTokens)
    {
        int minimumAnswer = Math.Min(512, AnswerReserve);
        int remaining = Capacity - SafetyReserve - inputTokens;
        if (remaining < minimumAnswer)
            throw new StoryBudgetException(inputTokens, Capacity - SafetyReserve - minimumAnswer);
        return this with { AnswerReserve = remaining };
    }
}
public static partial class KinshipAnalysis
{
    public static KinshipRelation[] MergeRelations(IEnumerable<KinshipRelation> relations) => relations
     .GroupBy(r => (r.SubjectId, r.ObjectId, r.TermId, r.Status, r.NarrativeTime)).Select(g => g.First() with
     {
         // ValueTuple members are fields: default JSON serialization produces {}.
         // Hash explicit properties, otherwise every relation receives the same ID.
         Id = "r" + ResultStore.Hash(JsonSerializer.Serialize(new { g.Key.SubjectId, g.Key.ObjectId, g.Key.TermId, g.Key.Status, g.Key.NarrativeTime }))[..12],
         Evidence = g.SelectMany(r => r.Evidence).DistinctBy(c => (c.Start, c.End, c.Kind)).OrderBy(c => c.Start).ToArray(),
         Explanation = string.Join("\n", g.Select(r => r.Explanation).Distinct())
     }).ToArray();
}
