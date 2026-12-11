// Задаёт общее правило смысловой эквивалентности для редакторских проверок. Отличие формулировок само
// по себе не служит основанием отклонить ответ.

namespace BookForm;

public static class MeaningReview
{
    [BookPrompt(PromptRoute.LiteraryTools | PromptRoute.ScienceTools, "Проверка · эквивалентность смысла")]
    public const string Guidance="""
Judge SEMANTIC equivalence, not verbal identity. Ignore capitalization, punctuation, typography, quotation-mark style, whitespace, spelling variants such as е/ё and harmless grammatical variation. Replacing a word with a synonym or a close contextual equivalent is not an error when the substantive meaning is preserved. A different but adequate formulation is acceptable; do not demand the original vocabulary or your preferred wording.
Report a defect only when you can explain a concrete MATERIAL change in meaning: a different participant or speaker, reversed negation, an altered fact, number, time relation, causal direction, outcome or degree of certainty. Word similarity is not proof of equivalence either: preserve these distinctions. Harmless variations must not produce warnings, uncertain findings or demands for a rewrite.
An argued literary reading of imagery, tone or composition is legitimate even if the author never states it literally. Expressions such as «будто», «можно увидеть», «создаёт впечатление» can signal interpretation. Assess whether that reading is plausible in context, not whether you personally prefer it. Do not recast a qualified interpretation as a categorical factual claim in order to reject it. Reject invented events or asserted authorial intentions, not a reasonable difference of critical judgment.
Read the essay as a whole. Evaluative conclusions about pacing, tone or composition may be supported by concrete examples elsewhere in the essay, distributed original passages and the supplied whole-book notes. They do not require an explicit hedge in every sentence or repeated formulas such as «по выбранным фрагментам». Grammatically categorical wording alone does not turn an argued critical judgment into an unsupported factual claim. Do not fail a review merely for lacking a sample disclaimer or an exhaustive corpus analysis. Still reject an invented fact, a materially unsupported universal claim, or a misleading claim of exhaustive knowledge; explain the actual overreach rather than demanding a stock qualification. Notes never authenticate quotations or replace original evidence for exact wording.
When the response schema asks for an exact supporting quote, copy a short span from the candidate as a locator for the claim; this does NOT mean the candidate must repeat the source verbatim. Judge its paraphrase or synonym in context. If no concrete semantic defect remains, pass the check and return no issue.
""";
}
