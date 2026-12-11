// Проверяет восстановление ранее записанных связей. Материал чтения должен получить допустимые ссылки
// из совместимого запуска.

using BookForm;
using System.Text.Json.Nodes;

internal static class NonfictionSavedLinkChecks
{
    internal static Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert) =>
        test("nonfiction_saved_links_cross_scope_only_with_same_edition_ranges_endpoints_and_receipt", () =>
        {
            var book = new BookDocument("links.txt", "Повторное чтение", "", "При нагреве датчик дрейфует. Поэтому нужна поправка. Дополнительный опыт проведён отдельно.", "");
            var sources = NonfictionSourceIndex.Build(book).Sources;
            var claims = sources.Select((s, i) => new NonfictionClaim("c" + i, s.Text.Trim(), "observation", "author", "", [], [s.Id])).ToArray();
            var edge = new NonfictionArgument("a", ["c0"], "c1", "supports", "Автор вводит вывод словом «поэтому».", "", [sources[0].Id, sources[1].Id]);
            var rejected = edge with { Id = "b", Kind = "causes" };
            var document = new NonfictionDocument(Nonfiction.LegacyPolicy, ResultStore.BookId(book), "selected-index",
                sources[..2], claims[..2], [], [], [edge, rejected], [],
                [new([new("a", "supported", "В тексте есть вывод."), new("b", "unsupported", "Причинность не установлена.")])], [], [], "");
            var full = document with { SourceHash = NonfictionSourceIndex.Fingerprint(book), Sources = sources, Claims = claims };
            string folder = Path.Combine(root, "saved-link-scope");
            string legacy = Path.Combine(folder, "legacy.json");
            string portable = Path.Combine(folder, "portable.json");
            ResultStore.Write(legacy, document);
            assert(NonfictionSavedLinks.Export(portable, folder, document, legacy) == 1, "A rejected verdict was imported or a supported verdict lost");
            NonfictionArgument[] Load(NonfictionDocument d) => NonfictionSavedLinks.Read(folder, d, experimentFolder: portable);
            assert(Load(full).Single().Origin == "saved-audit", "A verified prefix could not be reused for the complete edition");
            var remapped = full with { Claims = [claims[0] with { Id = "new-0" }, claims[1] with { Id = "new-1" }, claims[2]] };
            assert(Load(remapped).Single().Premises.SequenceEqual(["new-0"]), "An identical rebased claim did not recover its relation");
            assert(Load(full with { BookId = "different-edition" }).Length == 0, "An unrelated edition was accepted");
            assert(Load(full with { Sources = [sources[0] with { Text = "Иной смысл." }, ..sources[1..]] }).Length == 0,
                "A changed original retained a relation");
            assert(Load(full with { Claims = [claims[0] with { Conditions = "Иное условие." }, ..claims[1..]] }).Length == 0,
                "A changed endpoint retained a relation");
            assert(Load(full with { Claims = [claims[0]], Sources = [sources[0]] }).Length == 0,
                "One endpoint was silently lost on a smaller selection");
            var altered = JsonNode.Parse(File.ReadAllText(portable))!;
            altered["Arguments"]![0]!["Reason"] = "Подменённая связь.";
            File.WriteAllText(portable, altered.ToJsonString());
            assert(Load(full).Length == 0, "An edited portable graph passed its content digest");
            return Task.CompletedTask;
        });
}
