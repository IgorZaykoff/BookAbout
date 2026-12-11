// Хранит окно контекста и число параллельных запросов по моделям. При загрузке использует сохранённую
// настройку конкретного идентификатора.

namespace BookForm;

internal sealed record LocalModelSettings(int ContextTokens, int Streams)
{
    private static readonly object Gate = new();
    private static string Folder => Path.Combine(ResultStore.DefaultRoot, "local-models");
    private static string FileFor(string id) => Path.Combine(Folder, ResultStore.Hash(id) + ".json");
    private sealed record Entry(string Model, LocalModelSettings Settings, bool IsEmbedding = false);

    internal static LocalModelSettings? Saved(string id)
    {
        string path = FileFor(id);
        return File.Exists(path) ? ResultStore.Read<Entry>(path).Settings : null;
    }

    internal static ModelOption[] SavedModels() => !Directory.Exists(Folder) ? [] :
        Directory.EnumerateFiles(Folder, "*.json").Select(ResultStore.Read<Entry>)
            .Select(e => new ModelOption(e.Model, e.Model, IsEmbedding: e.IsEmbedding)).ToArray();

    internal static LocalModelSettings Default(string id, bool embedding = false, int? maximum = null) =>
        new(Math.Min(maximum ?? int.MaxValue, embedding ? 2048 : 16384),
            !embedding && StageModels.IsFamily(id, "@gemma4:12b") ? 3 : 1);

    internal static LocalModelSettings For(string id, bool embedding = false) => Saved(id) ?? Default(id, embedding);

    internal static int StreamsFor(string selector)
    {
        if (!selector.StartsWith('@')) return For(selector).Streams;
        var matches = SavedModels().Where(m => StageModels.IsFamily(m.Id, selector)).ToArray();
        return matches.Length == 1 ? For(matches[0].Id).Streams : Default(selector).Streams;
    }

    internal void Save(string id, int? maximum, bool embedding = false)
    {
        if (string.IsNullOrWhiteSpace(id) || ContextTokens < (embedding ? 1 : KinshipModel.SafetyTokens + 2) || ContextTokens > maximum || Streams <= 0)
            throw new InvalidDataException("Число потоков должно быть положительным. Проверьте предел контекста модели и запас для ответа.");
        lock (Gate) ResultStore.Write(FileFor(id), new Entry(id, this, embedding));
    }
}
