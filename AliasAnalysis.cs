// Объединяет упоминания под каноническим ID персонажа. В отчёте сохраняются исходные цитаты, по
// которым можно проверить решение о псевдониме.

using System.Text;
namespace BookForm;

public sealed record AliasFact(string Id, string CharacterId, string Text, string Kind, string Scope, string Certainty, string Explanation, KinshipCitation[] Evidence, int UnitNumber, int ChunkNumber);
public sealed record IdentityDecision(string Id, string LeftId, string RightId, string Decision, string Explanation, KinshipCitation[] Evidence, int UnitNumber, int ChunkNumber)
{
    public string LeftSupplied { get; init; } = ""; public string RightSupplied { get; init; } = ""; public string Outcome { get; init; } = "uncertain";
}
public sealed record CharacterRedirect(string SourceId, string CanonicalId, string[] DecisionIds);
public static partial class KinshipAnalysis
{
    public static string CanonicalId(KinshipGraph graph, string id) => graph.Redirects.FirstOrDefault(r => r.SourceId == id)?.CanonicalId ?? id;
    public static KinshipCitation[] AllCitations(KinshipGraph graph) => graph.Characters.SelectMany(c => c.Mentions).Concat(graph.Relations.SelectMany(r => r.Evidence)).Concat(graph.AliasFacts.SelectMany(a => a.Evidence)).Concat(graph.IdentityDecisions.SelectMany(d => d.Evidence)).Distinct().ToArray();
    public static void SaveAliasReport(string folder, KinshipGraph graph)
    {
        ResultStore.Write(Path.Combine(folder, "aliases.json"), new { graph.BookId, graph.AliasFacts, graph.IdentityDecisions, graph.Redirects });
        var text = new StringBuilder(); foreach (var a in graph.AliasFacts) { text.AppendLine($"{a.CharacterId}: {a.Text} [{a.Kind}, {a.Scope}]"); foreach (var e in a.Evidence) text.AppendLine($"  Чанк {e.ChunkNumber}, абзац {e.ParagraphNumber}, предложение {e.SentenceNumber}: {e.Quote}"); }
        foreach (var d in graph.IdentityDecisions) text.AppendLine($"{d.LeftId} / {d.RightId}: {d.Decision}, {d.Outcome}. {d.Explanation}");
        ResultStore.Text(Path.Combine(folder, "aliases.txt"), text.ToString());
    }
}
