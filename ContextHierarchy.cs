// Готовит контекст из последовательных частей книги. Группировка материала ограничивает объём одного
// обращения к модели.

namespace BookForm;

// The receiving stage owns packing. Payloads and child edges are immutable;
// storage and model-specific validation belong to the caller's reduce callback.
internal static class ContextHierarchy
{
    internal sealed record Node(string Id, string Payload, string[] Sources);
    internal static async Task<Node> Run(Node[] source, int limit,
        Func<Node[], bool, string> render, Func<string, Task<int>> count,
        Func<Node[], string, bool, Task<Node>> reduce, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length == 0 || source.Any(n => string.IsNullOrWhiteSpace(n.Id) || string.IsNullOrWhiteSpace(n.Payload) || n.Sources.Length == 0)
            || source.Select(n => n.Id).Distinct().Count() != source.Length)
            throw new InvalidDataException("Нет материала для согласования или идентификаторы порций некорректны.");
        if (limit <= 0 || await count(render([], false)) >= limit)
            throw new InvalidDataException($"Инструкции и служебные поля не помещаются в бюджет {limit} токенов.");
        var nodes = source;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string finalInput = render(nodes, true);
            int before = await count(finalInput);
            if (before <= limit) return await Reduce(nodes, finalInput, true);

            var fitting = new List<Node>();
            foreach (var node in nodes) await Split(node, fitting);
            var groups = new List<Node[]>();
            await Partition(fitting.ToArray());
            var next = new List<Node>();
            // Serial execution keeps restart deterministic and does not flood a
            // responsible/expensive model with speculative merge requests.
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                string input = render(group, false);
                next.Add(await Reduce(group, input, false));
            }
            int after = await count(render(next.ToArray(), true));
            // Fitting always wins, even if a response grew. Otherwise require
            // actual token progress, not an arbitrary compression percentage.
            if (after > limit && after >= before)
                throw new InvalidDataException($"Иерархическое согласование не уменьшает запрос: {before} → {after} токенов, бюджет {limit}. Все узлы сохранены. Нужна модель с большим контекстом или способностью сократить материал.");
            nodes = next.ToArray();

            async Task Partition(Node[] part)
            {
                token.ThrowIfCancellationRequested();
                if (await count(render(part, false)) <= limit) { groups.Add(part); return; }
                if (part.Length == 1) throw new InvalidDataException("Порция не помещается после разбиения.");
                int middle = part.Length / 2;
                await Partition(part[..middle]); await Partition(part[middle..]);
            }
        }

        async Task<Node> Reduce(Node[] children, string input, bool final)
        {
            token.ThrowIfCancellationRequested();
            var value = await reduce(children, input, final);
            if (string.IsNullOrWhiteSpace(value.Id) || string.IsNullOrWhiteSpace(value.Payload) ||
                !value.Sources.ToHashSet().SetEquals(children.SelectMany(n => n.Sources)))
                throw new InvalidDataException("Результат согласования пуст или потерял ссылки на исходные порции.");
            return value;
        }

        async Task Split(Node node, List<Node> output)
        {
            token.ThrowIfCancellationRequested();
            if (await count(render([node], false)) <= limit) { output.Add(node); return; }
            // A fragment is explicitly marked by the renderer: it is a slice of
            // serialized data, never a standalone complete event or whole book.
            int middle = node.Payload.Length / 2;
            if (middle > 0 && char.IsHighSurrogate(node.Payload[middle - 1])) middle--;
            if (middle == 0) throw new InvalidDataException($"Даже минимальный фрагмент не помещается в бюджет {limit} токенов.");
            foreach (var (start, length) in new[] { (0, middle), (middle, node.Payload.Length - middle) })
            {
                string payload = node.Payload.Substring(start, length);
                await Split(new("f" + ResultStore.Hash(node.Id + ":" + start + ":" + length)[..24], payload, node.Sources), output);
            }
        }
    }
}
