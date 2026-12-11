// Проверяет построение графа на адресах источника. Контрольные примеры различают смысловую связь и
// близость фрагментов.

using BookForm;

internal static class NonfictionSourceGraphChecks
{
    internal static async Task Run(Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        await test("nonfiction_source_graph_preserves_direction_type_conditions_and_addresses", () =>
        {
            var sources = Rows("У окна теплее. Поэтому влияние света отдельно определить нельзя.");
            var claims = Claims(sources);
            claims[1] = claims[1] with { Conditions = "Отдельно от температуры." };
            var relation = NonfictionSourceGraph.Build(sources, claims).Single();
            assert(relation.Kind == "supports" && relation.Premises.SequenceEqual([claims[0].Id]) &&
                relation.Conclusion == claims[1].Id && relation.Conditions == claims[1].Conditions &&
                relation.Evidence.SequenceEqual(sources.Select(s => s.Id)), "Inference direction, evidence or qualification changed");
            sources = Rows("У этого эффекта есть примеры. Например, вода расширяется при замерзании.");
            claims = Claims(sources);
            relation = NonfictionSourceGraph.Build(sources, claims).Single();
            assert(relation.Kind == "illustrates" && relation.Premises.SequenceEqual([claims[1].Id]) &&
                relation.Conclusion == claims[0].Id, "An example was promoted to evidence or reversed");
            return Task.CompletedTask;
        });

        await test("nonfiction_source_graph_requires_unique_scope_for_causal_claims", () =>
        {
            var source = Rows("Канал засорился, вследствие чего вода поднялась.");
            var claims = new[] { Claim("clog", "Канал засорился.", source[0]), Claim("rise", "Вода поднялась.", source[0]) };
            var relation = NonfictionSourceGraph.Build(source, claims).Single();
            assert(relation.Kind == "causes" && relation.Premises.SequenceEqual(["clog"]) && relation.Conclusion == "rise",
                "An explicit causal clause was missed or reversed");
            claims[0] = claims[0] with { Text = "Канал не засорился." };
            assert(NonfictionSourceGraph.Build(source, claims).Length == 0, "A negated endpoint was accepted by lexical similarity");
            foreach (var text in new[] {
                "Нагрев вырос. Давление выросло.",
                "Воду нагрели. Соли добавили. Поэтому давление изменилось.",
                "Давление изменилось? Поэтому измерения повторили.",
                "Давление выросло. Поскольку температура изменилась, датчик перенастроили.",
                "Условия опытов различались. Поэтому, как мы видели ранее, сравнение невозможно.",
                "Воду нагрели.\nПоэтому давление выросло." })
            {
                var sources = Rows(text);
                assert(NonfictionSourceGraph.Build(sources, Claims(sources)).Length == 0, "Unresolved reference produced an edge: " + text);
            }
            var ambiguous = Rows("Первая пластина, как и вторая, нагрета. Поэтому опыт повторили.");
            var competing = new[] { Claim("a", "Первую пластину нагрели.", ambiguous[0]),
                Claim("b", "Вторую пластину нагрели.", ambiguous[0]), Claim("c", ambiguous[1].Text, ambiguous[1]) };
            assert(NonfictionSourceGraph.Build(ambiguous, competing).Length == 0, "One of several endpoints was guessed");
            return Task.CompletedTask;
        });

        await test("nonfiction_source_graph_binds_joint_premises_and_unique_distant_quotation", () =>
        {
            var sources = Rows("Измерения независимы. Шкала линейна. Только сочетание этих двух условий позволяет заключить, что результаты сравнимы.");
            var claims = Claims(sources);
            var joint = NonfictionSourceGraph.Build(sources, claims).Single();
            assert(joint.Premises.SequenceEqual([claims[0].Id, claims[1].Id]) && joint.Conclusion == claims[2].Id &&
                joint.Evidence.Length == 3, "A jointly required premise was dropped or split into independent support");
            const string atomic = "Шкала линейна.";
            const string reference = "Из утверждения «Шкала линейна» следует, что шаг постоянен.";
            sources = Rows(atomic + "\nПереход к другому вопросу.\n" + reference);
            claims = Claims(sources);
            var remote = NonfictionSourceGraph.Build(sources, claims).Single();
            assert(remote.Premises.SequenceEqual([claims[0].Id]) && remote.Conclusion == claims[2].Id &&
                remote.Evidence.SequenceEqual([sources[0].Id, sources[2].Id]), "A distant explicit quotation lost its original addresses");
            sources = Rows(atomic + "\n" + atomic + "\n" + reference);
            assert(NonfictionSourceGraph.Build(sources, Claims(sources)).Length == 0, "An ambiguous quotation acquired an arbitrary referent");
            return Task.CompletedTask;
        });
    }

    // Use the application's sentence/paragraph index, including UTF-16 punctuation and whitespace.
    private static NonfictionSource[] Rows(string text) =>
        NonfictionSourceIndex.Build(new BookDocument("graph.txt", "Опыт", "", text, "")).Sources;

    private static NonfictionClaim[] Claims(NonfictionSource[] sources) =>
        sources.Select((s, i) => Claim("claim-" + i, s.Text.Trim(), s)).ToArray();
    private static NonfictionClaim Claim(string id, string text, NonfictionSource source) =>
        new(id, text, "observation", "author", "", [], [source.Id]);
}
