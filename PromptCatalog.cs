// Собирает помеченные тексты промптов и их описания по маршрутам и этапам. При рендеринге учитывается
// пользовательская редакция, а встроенный текст остаётся доступен для сброса.

using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace BookForm;

[Flags]
internal enum PromptRoute
{
    Overview = 1, Plan = 2, Significance = 4, Graph = 8, FastGraph = 16, Fragments = 32, Digest = 64,
    LiteraryTools = 128, ScienceTools = 256, Preparation = 512,
    Scenes = Plan | Significance, All = 1023
}

[AttributeUsage(AttributeTargets.Field)]
internal sealed class BookPromptAttribute(PromptRoute routes, string stage) : Attribute
{
    public PromptRoute Routes { get; } = routes;
    public string Stage { get; } = stage;
    public bool AtSource { get; init; }
    public PromptLayer Layer { get; init; }
}

internal enum PromptLayer { Writing, PlotReview, Actors }
internal sealed record BookPrompt(string Id, PromptRoute Routes, string Stage, string Original, bool AtSource, PromptLayer Layer)
{
    public string Paths => string.Join(" · ", PromptCatalog.Routes.Where(pair => Routes.HasFlag(pair.Key)).Select(pair => pair.Value));
}

internal sealed record PromptTemplate(string Name, string Original)
{
    internal string Text => PromptCatalog.Value(nameof(PromptSupplement) + "." + Name, Original);
    internal string Format(params (string Name, object? Value)[] values) =>
        PromptCatalog.Slots.Replace(Text, match => Convert.ToString(values.First(v => v.Name == match.Groups[1].Value).Value,
            System.Globalization.CultureInfo.CurrentCulture) ?? "");
}

internal static class PromptCatalog
{
    internal static readonly Dictionary<PromptRoute,string> Routes = new()
    {
        [PromptRoute.Overview] = "О чём книга", [PromptRoute.Plan] = "Сжатый пересказ по плану",
        [PromptRoute.Significance] = "Отбор по значимости", [PromptRoute.Graph] = "Тезисы по графу · полный",
        [PromptRoute.FastGraph] = "Быстрый граф", [PromptRoute.Fragments] = "Тезисы по фрагментам · полный",
        [PromptRoute.Digest] = "Конспект по фрагментам", [PromptRoute.LiteraryTools] = "Художественный · расширенные этапы",
        [PromptRoute.ScienceTools] = "Научпоп · расширенные этапы", [PromptRoute.Preparation] = "Подготовка книги"
    };
    private static readonly Lazy<BookPrompt[]> definitions = new(() =>
        typeof(PromptCatalog).Assembly.GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            .Select(field => (field, tag: field.GetCustomAttribute<BookPromptAttribute>()))
            .Where(item => item.tag != null)
            .Select(item => new BookPrompt(item.field.DeclaringType!.Name + "." + item.field.Name,
                item.tag!.Routes, item.tag.Stage, DefaultText(item.field), item.tag.AtSource, item.tag.Layer))
            .OrderBy(prompt => prompt.Stage, StringComparer.Ordinal).ThenBy(prompt => prompt.Id, StringComparer.Ordinal).ToArray());
    internal static IReadOnlyList<BookPrompt> Entries => definitions.Value;
    // Возвращает встроенную редакцию промпта. Операция сброса должна работать также после сохранения
    // пользовательской версии.
    private static string DefaultText(FieldInfo field) => (field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null)) switch
    {
        PromptTemplate template => template.Original,
        string text => text,
        _ => throw new InvalidDataException("Отсутствует текст промпта " + field.Name)
    };
    private static readonly object gate = new();
    private static string? loadedFile;
    private static Dictionary<string,string> edits = new();
    private static (string Original,string Replacement)[]? substitutions;
    private static readonly Dictionary<(PromptRoute,PromptLayer?),string> stamps = new();

    private static void Load()
    {
        string file = Path.Combine(ResultStore.DefaultRoot, "settings", "prompt-overrides.json");
        if (loadedFile == file) return;
        edits = File.Exists(file) ? ResultStore.Read<Dictionary<string,string>>(file) : new();
        loadedFile = file;
        substitutions = null;
        stamps.Clear();
    }

    internal static string Current(BookPrompt entry) => Value(entry.Id, entry.Original);
    internal static string Value(string id, string original)
    {
        lock (gate) { Load(); return edits.GetValueOrDefault(id, original); }
    }

    // Substitutions are made only in instructions. Source text and serialized book data never pass through here.
    // Keep the canonical prompt until schema selection and operation routing have finished.
    internal static string Render(string system)
    {
        (string Original,string Replacement)[] rules;
        lock (gate)
        {
            Load();
            if (edits.Count == 0) return system;
            rules = substitutions ??= Entries.Where(p => !p.AtSource && edits.ContainsKey(p.Id))
                .OrderByDescending(p => p.Original.Length)
                .Select(p => (p.Original.ReplaceLineEndings("\n"), edits[p.Id])).ToArray();
        }
        if (rules.Length == 0) return system;
        string normalized = system.ReplaceLineEndings("\n");
        var output = new StringBuilder();
        int offset = 0;
        while (offset < normalized.Length)
        {
            int first = normalized.Length;
            string original = "", replacement = "";
            foreach (var rule in rules)
            {
                int at = normalized.IndexOf(rule.Original, offset, StringComparison.Ordinal);
                if (at >= 0 && at < first) (first, original, replacement) = (at, rule.Original, rule.Replacement);
            }
            if (original.Length == 0) break;
            output.Append(normalized, offset, first-offset).Append(replacement);
            offset = first + original.Length;
        }
        return offset == 0 ? system : output.Append(normalized, offset, normalized.Length-offset).ToString();
    }

    internal static string Revision(PromptRoute route, PromptLayer? layer = null)
    {
        lock (gate)
        {
            Load();
            if (edits.Count == 0) return "";
            if (stamps.TryGetValue((route,layer), out string? stamp)) return stamp;
            var changes = Entries.Where(p => (p.Routes & route) != 0 && (layer == null || p.Layer == layer) && edits.ContainsKey(p.Id))
                .OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new { p.Id, Text = edits[p.Id] }).ToArray();
            string tag = layer switch { PromptLayer.PlotReview => "-plot-", PromptLayer.Actors => "-actors-", _ => "-prompts-" };
            return stamps[(route,layer)] = changes.Length == 0 ? "" : tag + ResultStore.Hash(System.Text.Json.JsonSerializer.Serialize(changes))[..16];
        }
    }

    internal static readonly Regex Slots = new(@"⟦(\w+)⟧", RegexOptions.CultureInvariant);

    internal static void SaveChanges(IReadOnlyDictionary<BookPrompt,string> changes)
    {
        lock (gate)
        {
            Load();
            var next = new Dictionary<string,string>(edits);
            foreach (var (entry, draft) in changes)
            {
                string value = draft.ReplaceLineEndings("\n");
                if (string.IsNullOrWhiteSpace(value) ||
                    !Slots.Matches(entry.Original).Select(m => m.Value).ToHashSet().SetEquals(Slots.Matches(value).Select(m => m.Value)))
                    throw new InvalidDataException(entry.Stage + " — введите текст и сохраните обозначенные в нём подстановки ⟦…⟧.");
                if (value == entry.Original.ReplaceLineEndings("\n")) next.Remove(entry.Id);
                else next[entry.Id] = value;
            }
            ResultStore.Write(loadedFile!, next);
            edits = next;
            substitutions = null;
            stamps.Clear();
        }
    }
}
