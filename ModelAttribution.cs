// Фиксирует сведения о модели, действительно выполнившей операцию. Отчёт может использовать
// подтверждение исполнения при пользовательском переопределении схемы.

namespace BookForm;

// A review may split its request into smaller batches. Collect confirmations only from the
// provider calls in this async scope, independently of concurrent reviews of other scenes.
internal sealed class ModelAttribution : IDisposable
{
    private static readonly AsyncLocal<ModelAttribution?> Current = new();
    private readonly ModelAttribution? parent;
    private readonly HashSet<string> models = new(StringComparer.Ordinal);

    internal ModelAttribution()
    {
        parent = Current.Value;
        Current.Value = this;
    }

    internal static void Confirm(string? model)
    {
        if (Current.Value is {} scope && !string.IsNullOrWhiteSpace(model))
            lock (scope.models) scope.models.Add(model);
    }

    internal string? Models
    {
        get { lock (models) return models.Count == 0 ? null : string.Join(", ",models.Order(StringComparer.Ordinal)); }
    }

    public void Dispose() => Current.Value = parent;
}
