// Подбирает схему ответа по операции графового маршрута. Рабочие стадии получают разные структуры
// данных даже при использовании одной модели.

using static BookForm.StoryProtocol;

namespace BookForm;

internal static class GraphThesisSchema
{
    private static readonly object Text = new { type = "string" };
    private static readonly object Number = new { type = "integer" };
    private static readonly object Flag = new { type = "boolean" };
    private static readonly object Edge = Obj(("from", Text), ("needs", Text), ("kind", Text), ("reason", Text), ("quote", Text));
    private static readonly object Decision = Obj(("id", Text), ("role", Text), ("additional", Flag),
        ("reason", Text), ("uncertainty", Text));
    private static readonly object Rows = Obj(("rows", Array(Obj(("id", Text), ("text", Text)))));
    private static readonly object Verdicts = Obj(("verdicts", Array(Obj(("id", Text), ("ok", Flag), ("reason", Text)))));
    internal static readonly object LocalGraph = Obj(
        ("nodes", Array(Obj(("id", Text), ("kind", Text), ("text", Text), ("voice", Text),
            ("conditions", Text), ("entities", Array(Number)), ("quote", Text)))), ("edges", Array(Edge)));

    internal static object? ForOperation(string operation) => operation switch
    {
        "fast-fragment-cards" => Obj(("cards", Array(Obj(("source",Number),("claim",Text),("concept",Text),("condition",Text),("example",Text),("exampleSource",Number))))),
        "fast-graph-cards" => Obj(("cards", Array(Obj(("source",Number),("claim",Text),("concept",Text),("condition",Text),
            ("example",Text),("exampleSource",Number),("needs",Number),("relation",Text))))),
        "fast-graph-write" => Rows,
        "fast-graph-review" => Verdicts,
        var name when name.StartsWith("experiment-entities-", StringComparison.Ordinal) => Obj(("entities",
            Array(Obj(("name", Text), ("kind", Text), ("meaning", Text), ("aliases", Array(Text)),
                ("importance", Number), ("quotes", Array(Text)))))),
        var name when name.StartsWith("graph-local-", StringComparison.Ordinal) => LocalGraph,
        var name when name.StartsWith("graph-links-", StringComparison.Ordinal) => Obj(("edges", Array(Edge))),
        var name when name.StartsWith("structure-", StringComparison.Ordinal) =>
            name.EndsWith("-resolve-roles", StringComparison.Ordinal) ? Obj(("items", Array(Decision)))
                : Obj(("title", Text), ("groups", Array(Obj(("items", Array(Decision)))))),
        var name when name.StartsWith("theses-audit-", StringComparison.Ordinal) ||
                      name.StartsWith("theses-lead-v2-check-", StringComparison.Ordinal) => Verdicts,
        var name when name.StartsWith("theses-lead-v2-", StringComparison.Ordinal) =>
            Obj(("rows", Array(Obj(("id", Text), ("text", Text), ("source", Number), ("quote", Text))))),
        var name when name.StartsWith("theses-write-", StringComparison.Ordinal) ||
                      name.StartsWith("theses-repair-", StringComparison.Ordinal) ||
                      name.StartsWith("theses-lead-polish-", StringComparison.Ordinal) ||
                      name.StartsWith("theses-lead-read-check-", StringComparison.Ordinal) => Rows,
        _ => null
    };
}
