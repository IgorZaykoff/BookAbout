// Помещает сведения о событиях в контекст смысловой проверки. Создаваемый контекст используется на
// время соответствующей операции.

using System.Text.Json;
namespace BookForm;

// A private, fallible interpretation helps select material facts. It never adds source IDs
// or replaces the original passages used to substantiate the reader-facing text.
internal static class EventUnderstandingContext
{
    internal static object With(object input, EventUnderstandingReport? report, IEnumerable<string>? eventIds=null)
    {
        if(report is not {Complete:true})return input; // Preserve legacy request/cache identity exactly.
        var ids=eventIds?.ToHashSet(StringComparer.Ordinal);
        bool Relevant(string[] events)=>ids==null||events.Length==0||events.Any(ids.Contains);
        var questions=report.Questions.Where(q=>Relevant(q.EventIds)).ToArray();
        var checks=report.Checks.ToDictionary(c=>c.QuestionId,StringComparer.Ordinal);
        // The report has at most 16 conclusions and eight checks. Omit source arrays,
        // alternative hypotheses and duplicate answers here: the final interpretation
        // effect is the part consumers need, while the full report remains saved.
        var context=new{
            authority=PromptSupplement.Interpretation.Text,
            use=PromptSupplement.ContextRank.Text,
            report.Summary,
            conclusions=report.Conclusions.Where(c=>Relevant(c.EventIds)).Select(c=>new{c.Id,c.Kind,c.Claim,c.EventIds}).ToArray(),
            materialReadings=questions.Select(q=>{
                var check=checks.GetValueOrDefault(q.Id);
                return new{q.Id,q.Kind,q.EventIds,status=check?.Status??"uncertain",question=q.Question,
                    interpretation=check?.EffectOnInterpretation??q.Consequence};
            }).ToArray()
        };
        var values=JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value.Clone(),StringComparer.Ordinal);
        values.Add("wholeBookUnderstanding",context);
        return values;
    }
}
