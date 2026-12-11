using System.Text.Json;

namespace BookForm;

internal sealed record FragmentTextLimits(int MinimumReductionPercent = 20, int MaximumAdditionPercent = 5,
    int? MaximumReductionPercent = null)
{
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BookAbout", "fragment-text-limits.json");
    private static readonly object Sync = new();
    private static FragmentTextLimits? current;

    internal static FragmentTextLimits Current
    {
        get { lock (Sync) return current ??= Load(SettingsFile); }
    }

    internal int MaxRetained(int original) => (int)((long)original * (100 - MinimumReductionPercent) / 100);
    internal int MaximumReduction => MaximumReductionPercent ?? Math.Max(70, MinimumReductionPercent);
    internal int MinRetained(int original) =>
        Math.Min(MaxRetained(original), (int)(((long)original * (100 - MaximumReduction) + 99) / 100));
    internal FragmentTextLimits WithoutMinimumLength => this with { MaximumReductionPercent = 100 };
    internal int MaxCharactersAdded(int original) => (int)((long)original * MaximumAdditionPercent / 100);

    internal void Save()
    {
        Validate();
        lock (Sync)
        {
            ResultStore.Write(SettingsFile, this);
            current = this;
        }
    }

    internal static FragmentTextLimits Load(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var settings = ResultStore.Read<FragmentTextLimits>(path);
                settings.Validate();
                return settings;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                AppLog.Write("fragment.text-limits.load.failed", error: error);
            }
        }
        return new();
    }

    private void Validate()
    {
        if (MinimumReductionPercent is < 0 or > 100 || MaximumAdditionPercent is < 0 or > 100)
            throw new InvalidDataException("Проценты сокращения и добавлений должны быть в диапазоне от 0 до 100.");
        if (MaximumReduction < MinimumReductionPercent || MaximumReduction > 100)
            throw new InvalidDataException("Максимум сокращения должен быть не меньше минимума и не больше 100 %.");
    }
}
