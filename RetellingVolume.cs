// Определяет необходимость очередного прохода по объёму. Решение используется для уже имеющегося
// черновика и его целевого размера.

namespace BookForm;

public static class RetellingVolume
{
    public static bool ShouldAdjust(string mode,int actual,int target,int partLength,int partTarget) =>
        !RetellingProtocol.InRange(mode,actual,target)&&!RetellingProtocol.InRange(mode,partLength,partTarget)
        && (actual<target)==(partLength<partTarget);
    public const string LegacyPolicy="source-detail-volume-v1";
    public const string Policy="source-detail-volume-v3";
    public const string PlanPolicy="plan-source-volume-v1";
    public static bool NeedsPass(RetellingPart part,bool hasLowerPriorityMaterial)=>part.VolumePolicy!=Policy||hasLowerPriorityMaterial&&!part.VolumeSelectionExpanded;
    [BookPrompt(PromptRoute.LiteraryTools, "Правка · смысл и объём после неудачной редакции")]
    public static readonly string CriticalPrompt=MaterialRetellingReview.CriticalCorrectionPrompt+"\n"+Guidance+"""

The ordinary volume edit did not meet the measured final-text budget. This is one bounded responsible correction, not a new selection or a synopsis. volume.charactersToTarget is the measured signed difference, not an estimate. Reconstruct the current selected scene in enough concrete, source-supported detail to approach outputTarget. Check volume.paragraphMeasurements against paragraphPlan: several short summaries do not satisfy the requested narrative length. Preserve correct facts, voice, dialogue substance, transitions and source IDs. No filler and no facts from neighboring spans. The application will measure and independently verify the returned prose; do not report or invent your own character count.
""";
    [BookPrompt(PromptRoute.LiteraryTools, "Правка · корректировка объёма")]
    public const string Guidance="""
The selected percentage applies to the FINAL text, not merely to the amount of source selected. outputTarget is the final character budget including spaces. Aim at that target; volume.minimum and volume.maximum are the permitted bounds (15% of the target). The current draft and its exact length are supplied.
lowerPriorityNotes are a priority ranking, NOT a prohibition: during volume restoration you may include their source-supported content from the CURRENT selected passages when it develops the scene, characters or atmosphere. obligations remain mandatory. The budget covers these complete selected passages, not just the short list of mandatory notes. Do not import excluded passages from elsewhere in the book.
If too short, restore meaningful material actually present in source: concrete actions, dialogue substance, character reactions, atmosphere, observations, reasoning, narrative transitions and consequences. Preserve narrative proportion and voice. Avoid compressing several developed scenes into a list of outcomes. Retain more of the original's concrete detail when the budget is close to source length. Do not add generic commentary, repetitions, redundant synonyms, invented scenes, unsupported motives or filler to increase length. Do not retell neighboring passages. Do not copy the entire source mechanically.
If too long, remove repetition and compress secondary wording while preserving critical meaning and source-supported detail. Return complete narrative paragraphs. If the supported material cannot meet the budget, preserve accuracy rather than inventing padding; the application will report the unresolved volume requirement instead of declaring readiness.
""";
}
