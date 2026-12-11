// Показывает исходный и пользовательский варианты системных инструкций. Фильтр по маршруту и этапу
// помогает определить, какой вызов изменит редактирование.

using System.ComponentModel;
using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace BookForm;

public partial class PromptEditor : Window
{
    private readonly Dictionary<BookPrompt,string> drafts = new();
    private BookPrompt? selected;
    private bool painting;

    public PromptEditor()
    {
        InitializeComponent();
        Route.ItemsSource = PromptCatalog.Routes.Prepend(new KeyValuePair<PromptRoute,string>(0, "Все маршруты")).ToArray();
        Route.SelectedIndex = 0;
        Route.SelectionChanged += (_,_) => Filter();
        Search.TextChanged += (_,_) => Filter();
        EntriesList.SelectionChanged += (_,_) => Display(EntriesList.SelectedItem as BookPrompt);
        Editor.TextChanged += (_,_) =>
        {
            if (painting || selected == null) return;
            string value = Editor.Text.ReplaceLineEndings("\n");
            if (value == PromptCatalog.Current(selected).ReplaceLineEndings("\n")) drafts.Remove(selected);
            else drafts[selected] = value;
            Buttons();
        };
        Closing += ConfirmClose;
        Filter();
    }

    private void Filter()
    {
        var prior = selected;
        var route = ((KeyValuePair<PromptRoute,string>)Route.SelectedItem).Key;
        string find = Search.Text.Trim();
        var items = PromptCatalog.Entries.Where(p => (route == 0 || (p.Routes & route) != 0) &&
            (find.Length == 0 || new[] { p.Id, p.Stage, p.Paths, drafts.GetValueOrDefault(p) ?? PromptCatalog.Current(p) }
                .Any(s => s.Contains(find, StringComparison.OrdinalIgnoreCase)))).ToArray();
        EntriesList.ItemsSource = items;
        EntriesList.SelectedItem = prior != null && items.Contains(prior) ? prior : items.FirstOrDefault();
        Display(EntriesList.SelectedItem as BookPrompt);
    }

    private void Display(BookPrompt? entry)
    {
        painting = true;
        selected = entry;
        Stage.Text = entry?.Stage ?? "Промпты не найдены";
        Paths.Text = entry?.Paths;
        Editor.Text = entry == null ? "" : drafts.GetValueOrDefault(entry) ?? PromptCatalog.Current(entry);
        Original.Text = entry?.Original ?? "";
        Editor.IsEnabled = entry != null;
        painting = false;
        Buttons();
    }

    private void Buttons()
    {
        string? original = selected?.Original.ReplaceLineEndings("\n");
        Reset.IsEnabled = selected != null && Editor.Text.ReplaceLineEndings("\n") != original;
        Save.IsEnabled = drafts.Count > 0;
        Status.Text = drafts.Count > 0 ? $"Несохранённых изменений: {drafts.Count}" :
            selected == null ? "" : Reset.IsEnabled ? "Сохранён ваш вариант" : "Используется исходный вариант";
    }

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        Variants.SelectedIndex = 0;
        Editor.Text = selected.Original;
    }

    private bool SaveAll()
    {
        try
        {
            PromptCatalog.SaveChanges(drafts);
            drafts.Clear();
            Buttons();
            Status.Text = "Сохранено. Новые запросы используют выбранные тексты.";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { MessageBox.Show(this, error.Message, Title); return false; }
    }
    private void SaveClick(object sender, RoutedEventArgs e) => SaveAll();
    private void ConfirmClose(object? sender, CancelEventArgs e)
    {
        if (drafts.Count == 0) return;
        var choice = MessageBox.Show(this, "Сохранить изменения промптов перед закрытием?", Title, MessageBoxButton.YesNoCancel);
        e.Cancel = choice == MessageBoxResult.Cancel || choice == MessageBoxResult.Yes && !SaveAll();
    }
}
