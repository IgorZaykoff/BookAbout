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
            authority="Private whole-book interpretation, NOT original evidence or an additional source that may be cited. Source passages take precedence. Do not copy an interpretation into a factual assertion.",
            use="Assess the importance of this passage in the whole work. Completed source checks qualify or override provisional claims in the summary/conclusions. Unresolved questions remain uncertain; do not force an answer or invent a connection. Later revelations inform understanding but must not be disclosed earlier than the original, or spoiled in a literary recommendation. Judge language and atmosphere from original passages, not these event summaries.",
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
