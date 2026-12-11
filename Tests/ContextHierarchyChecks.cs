// Многоуровневое уменьшение контекста проверяется на сохранении начала, конца и охвата материала.
// Повторный проход должен использовать уже завершённые узлы.

using BookForm;
using System.Text.Json;
using Node = BookForm.ContextHierarchy.Node;

static class ContextHierarchyChecks
{
    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static string Render(Node[] nodes, bool final) => JsonSerializer.Serialize(new {
        partial = !final, items = nodes.Select(n => new { n.Id, fragment = n.Id.StartsWith('f'), n.Payload }) }, Json);
    static Task<int> Count(string input) => Task.FromResult(GptTokenCounter.Count("Reconcile supplied material.", input));
    static Node Merged(Node[] children, string input, string payload) => new("m" + ResultStore.Hash(input)[..24], payload,
        children.SelectMany(c => c.Sources).Distinct().ToArray());
    public static async Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert)
    {
        string folder = Path.Combine(root, "context-hierarchy-fixture");
        // Artificial book: an early warning and a late disclosure must meet at
        // the root; the other 62 spans force several levels of reconciliation.
        var source = Enumerable.Range(0, 64).Select(i => new Node("u" + i,
            (i == 0 ? "EARLY_WARNING " : i == 63 ? "LATE_DISCLOSURE " : "") +
            string.Concat(Enumerable.Repeat("Наблюдение героя, действие и последствие. ", 80)), ["work-" + i])).ToArray();
        ResultStore.Write(Path.Combine(folder, "input.json"), source);
        string Summary(Node[] children) =>
            (children.Any(n => n.Payload.Contains("EARLY_WARNING")) ? "EARLY_WARNING " : "") +
            (children.Any(n => n.Payload.Contains("LATE_DISCLOSURE")) ? "LATE_DISCLOSURE " : "") +
            string.Concat(Enumerable.Repeat("связь событий ", 25));
        async Task Reject(Func<Task> action, string contains)
        {
            try { await action(); throw new Exception("Expected explicit failure"); }
            catch (InvalidDataException e) { assert(e.Message.Contains(contains), e.Message); }
        }
        await test("receiver_multilevel_real_tokenizer_preserves_start_end_and_coverage", async () =>
        {
            int calls = 0; bool mergedSummaries = false;
            var result = await ContextHierarchy.Run(source, 900, Render, Count, async (children, input, final) => {
                assert(await Count(input) <= 900, "Oversized request dispatched"); calls++;
                mergedSummaries |= !final && children.Any(n => n.Id.StartsWith('m'));
                var node = Merged(children, input, Summary(children));
                ResultStore.Write(Path.Combine(folder, "nodes", node.Id + ".json"), new { children, input, final, node });
                return node;
            }, default);
            assert(calls > 3 && mergedSummaries, "Multiple reconciliation levels not exercised");
            assert(result.Sources.ToHashSet().SetEquals(source.SelectMany(n => n.Sources)), "Coverage lost");
            assert(result.Payload.Contains("EARLY_WARNING") && result.Payload.Contains("LATE_DISCLOSURE"), "Beginning/end not reconciled");
            ResultStore.Write(Path.Combine(folder, "result.json"), result);
        });
        await test("receiver_resume_reuses_every_completed_node", async () =>
        {
            int generated = 0, cached = 0; bool stop = true;
            async Task<Node> Reduce(Node[] children, string input, bool final)
            {
                string path = Path.Combine(folder, "resume", ResultStore.Hash(input) + ".json");
                if (File.Exists(path)) { cached++; return ResultStore.Read<Node>(path); }
                if (stop && generated == 3) throw new OperationCanceledException();
                generated++; var node = Merged(children, input, Summary(children)); ResultStore.Write(path, node); return await Task.FromResult(node);
            }
            try { await ContextHierarchy.Run(source, 900, Render, Count, Reduce, default); throw new Exception("No interruption"); }
            catch (OperationCanceledException) { }
            stop = false;
            var result = await ContextHierarchy.Run(source, 900, Render, Count, Reduce, default);
            assert(cached == 3 && result.Sources.Length == 64, "Completed work was repeated or omitted");
            int previous = generated;
            await ContextHierarchy.Run(source, 900, Render, Count, Reduce, default);
            assert(generated == previous, "Replay generated new responses");
        });
        await test("receiver_oversized_single_unicode_payload_split_losslessly", async () =>
        {
            string original = string.Concat(Enumerable.Repeat("Начало😀𐐀 конец. ", 400));
            var fragments = new List<string>();
            var result = await ContextHierarchy.Run([new("u", original, ["source"])], 900, Render, Count, async (children, input, final) => {
                assert(await Count(input) <= 900, "Oversized singleton dispatched");
                fragments.AddRange(children.Where(n => n.Id.StartsWith('f')).Select(n => n.Payload));
                foreach (var value in children) assert(!char.IsLowSurrogate(value.Payload[0]) && !char.IsHighSurrogate(value.Payload[^1]), "Unicode split inside rune");
                return Merged(children, input, "Краткий вывод.");
            }, default);
            assert(string.Concat(fragments) == original && result.Sources.SequenceEqual(new[] { "source" }), "Fragment loss or reordering");
        });
        await test("receiver_exact_budget_does_not_split", async () =>
        {
            Node[] nodes = [new("one", "Достаточный материал.", ["source"])]; int calls = 0;
            await ContextHierarchy.Run(nodes, await Count(Render(nodes, true)), Render, Count, (children, input, final) => {
                calls++; assert(final, "Equal budget was rejected"); return Task.FromResult(Merged(children, input, "Готово."));
            }, default);
            assert(calls == 1, "Unnecessary partial calls");
        });
        await test("receiver_growth_stops_without_loop_and_keeps_outputs", async () =>
        {
            int calls = 0;
            await Reject(() => ContextHierarchy.Run(source, 900, Render, Count, (children, input, final) => {
                calls++; var node = Merged(children, input, string.Concat(children.Select(n => n.Payload)) + new string('!', 8000));
                ResultStore.Write(Path.Combine(folder, "growth", calls + ".json"), node);
                return Task.FromResult(node);
            }, default), "не уменьшает");
            assert(calls > 0 && calls <= source.Length * 4, "Unbounded retries");
            assert(Directory.GetFiles(Path.Combine(folder, "growth")).Length >= calls, "Outputs not retained");
        });
        await test("receiver_invalid_input_empty_output_and_lost_provenance", async () =>
        {
            Node[] nodes = [new("one", "Материал", ["source"])];
            foreach (var invalid in new[] { Array.Empty<Node>(), new[] { nodes[0], nodes[0] } })
                await Reject(() => ContextHierarchy.Run(invalid, 900, Render, Count, (_, _, _) => throw new Exception("Should not call"), default), "порций");
            foreach (bool empty in new[] { true, false })
                await Reject(() => ContextHierarchy.Run(nodes, 900, Render, Count, (_, _, _) => Task.FromResult(new Node("m", empty ? "" : "Ответ", empty ? ["source"] : ["foreign"])), default), "пуст или потерял");
        });
        await test("receiver_tiny_context_and_cancel_do_not_generate", async () =>
        {
            await Reject(() => ContextHierarchy.Run(source, 1, Render, Count, (_, _, _) => throw new Exception("Should not call"), default), "служебные поля");
            using var stop = new CancellationTokenSource(); stop.Cancel();
            try { await ContextHierarchy.Run(source, 900, Render, Count, (_, _, _) => throw new Exception("Should not call"), stop.Token); throw new Exception("Ignored cancellation"); }
            catch (OperationCanceledException) { }
        });
        await test("receiver_minimum_fragment_overhead_is_explicit", async () =>
        {
            await Reject(() => ContextHierarchy.Run([new("one", "😀", ["s"])],
                GptTokenCounter.Count("Reconcile supplied material.", Render([], false)) + 1, Render, Count,
                (_, _, _) => throw new Exception("Should not generate"), default), "минимальный фрагмент");
        });
    }
}
