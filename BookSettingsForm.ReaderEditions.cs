// Даёт доступ к редакциям для чтения. Выбор редакции определяет текст и связанные переходы к
// исходнику.

using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;

namespace BookForm;

public partial class BookSettingsForm
{
    private sealed record EditionOption(LibraryVariant Variant)
    {
        public override string ToString() => LibraryCatalog.MethodLabel(Variant.Method) + " · " +
            string.Join(", ", Variant.Stages.Select(s => s.Model).Distinct()) + " · " + Variant.UpdatedUtc.ToLocalTime().ToString("g");
    }

    private sealed record RowOption(ReaderEditions.Row Row, int Number)
    {
        public override string ToString() => $"{Number}. {Row.Text[..Math.Min(110, Row.Text.Length)].ReplaceLineEndings(" ")}";
    }

    private async Task OpenEditionTools(LibraryBook book, LibraryVariant variant, bool compare, string? anchor = null)
    {
        try
        {
            string root = ResultStore.DefaultRoot;
            var source = await Task.Run(() => ReaderEditions.Read(Fb2Export.Ensure(root, variant)), lifetime.Token);
            var options = await Task.Run(() => LibraryCatalog.LoadIndex(root, lifetime.Token).Variants
                .Where(v => v.BookId == book.Id && v.Id != variant.Id && v.Status == "Готов" && v.ResultFile.Length > 0 &&
                    (v.Mode == QuickAbout.Mode) == (variant.Mode == QuickAbout.Mode))
                .Select(v => new EditionOption(v)).ToArray(), lifetime.Token);
            if (IsDisposed) return;
            if (source.Rows.Length == 0 || compare && options.Length == 0)
            {
                desktop?.Inform(compare ? "Для сравнения нужны две готовые версии одной книги." : "В варианте нет доступных абзацев.");
                return;
            }

            var window = new Wpf.Window { Title = book.Title + (compare ? " · Сравнение версий" : " · Ручная редакция"),
                Width = 1050, Height = 660, MinWidth = 650, MinHeight = 420, WindowStartupLocation = Wpf.WindowStartupLocation.CenterOwner };
            new System.Windows.Interop.WindowInteropHelper(window) { Owner = Handle };
            System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(window);
            var grid = new WpfControls.Grid { Margin = new Wpf.Thickness(18) };
            grid.RowDefinitions.Add(new() { Height = Wpf.GridLength.Auto });
            grid.RowDefinitions.Add(new());
            grid.RowDefinitions.Add(new() { Height = Wpf.GridLength.Auto });
            window.Content = grid;

            var toolbar = new WpfControls.StackPanel();
            grid.Children.Add(toolbar);
            var picker = new WpfControls.ComboBox { ItemsSource = source.Rows.Select((row,i) => new RowOption(row,i+1)).ToArray(),
                IsTextSearchEnabled = true, Margin = new Wpf.Thickness(0,0,0,8) };
            Wpf.Automation.AutomationProperties.SetName(picker, "Абзац выбранной версии");
            toolbar.Children.Add(picker);
            var candidates = new WpfControls.ComboBox { ItemsSource = options, Margin = new Wpf.Thickness(0,0,0,8) };
            if (compare) toolbar.Children.Add(candidates);

            var text = new WpfControls.Grid();
            WpfControls.Grid.SetRow(text,1);
            grid.Children.Add(text);
            WpfControls.TextBox Pane(string title, bool editable)
            {
                int column = text.ColumnDefinitions.Count;
                text.ColumnDefinitions.Add(new());
                var panel = new WpfControls.DockPanel { Margin = new Wpf.Thickness(0,0,8,0) };
                WpfControls.Grid.SetColumn(panel,column);
                text.Children.Add(panel);
                var header = new WpfControls.TextBlock { Text = title, Margin = new Wpf.Thickness(0,0,0,6) };
                WpfControls.DockPanel.SetDock(header, WpfControls.Dock.Top);
                panel.Children.Add(header);
                var box = new WpfControls.TextBox { TextWrapping = Wpf.TextWrapping.Wrap,
                    VerticalScrollBarVisibility = WpfControls.ScrollBarVisibility.Auto, IsReadOnly = !editable,
                    AcceptsReturn = editable, FontSize = 17, Padding = new Wpf.Thickness(10) };
                Wpf.Automation.AutomationProperties.SetName(box,title);
                panel.Children.Add(box);
                return box;
            }

            var original = Pane("Оригинал",false);
            var current = Pane(compare ? "Выбранная версия" : "Текст редакции",!compare);
            var other = compare ? Pane("Другая версия",false) : null;
            var footer = new WpfControls.StackPanel { Margin = new Wpf.Thickness(0,8,0,0) };
            WpfControls.Grid.SetRow(footer,2);
            grid.Children.Add(footer);
            var note = new WpfControls.TextBlock { TextWrapping = Wpf.TextWrapping.Wrap };
            footer.Children.Add(note);
            var edits = new Dictionary<string,string>(StringComparer.Ordinal);
            var sourceOnly = new ReaderEditions.Comparison(source,source);
            ReaderEditions.Comparison? pair = null;
            RowOption? previous = null;
            void Remember()
            {
                if (!compare && previous != null && previous.Row.Text != current.Text)
                    edits[previous.Row.Id] = current.Text;
                else if (!compare && previous != null) edits.Remove(previous.Row.Id);
            }
            void ShowRow()
            {
                if (picker.SelectedItem is not RowOption option) return;
                var aligned = (pair ?? sourceOnly).At(option.Row);
                original.Text = aligned.Original.Length > 0 ? aligned.Original : "Для этого абзаца исходный отрывок не указан.";
                current.Text = edits.GetValueOrDefault(option.Row.Id, option.Row.Text);
                if (other != null)
                    other.Text = pair == null ? "" : aligned.Other.Length > 0 ?
                        string.Join("\n\n", aligned.Other.Select(r=>r.Text)) : "У этого места нет подтверждённого соответствия.";
                note.Text = string.Join(" · ", new[] { option.Row.Link.ClaimNote,
                    option.Row.Link.SourceEdited ? "Текст изменён вручную. Ссылка указывает на источник исходной редакции." : null }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                previous = option;
            }

            picker.SelectionChanged += (_,_) => { Remember(); ShowRow(); };
            if (compare)
            {
                candidates.SelectionChanged += async (_,_) =>
                {
                    if (candidates.SelectedItem is not EditionOption selected) return;
                    try
                    {
                        var second = await Task.Run(() => ReaderEditions.Read(Fb2Export.Ensure(root,selected.Variant)), lifetime.Token);
                        if (!window.IsVisible || !ReferenceEquals(candidates.SelectedItem,selected)) return;
                        pair = new(source,second);
                        ShowRow();
                    }
                    catch (Exception error) { note.Text = AppLog.Redact(error.Message); }
                };
            }
            else
            {
                var save = new WpfControls.Button { Content = "Сохранить отдельную редакцию", HorizontalAlignment = Wpf.HorizontalAlignment.Left,
                    Padding = new Wpf.Thickness(10,5,10,5) };
                footer.Children.Add(save);
                save.Click += async (_,_) =>
                {
                    Remember();
                    save.IsEnabled = false;
                    try
                    {
                        var changes = new Dictionary<string,string>(edits,StringComparer.Ordinal);
                        var edition = await Task.Run(() => ReaderEditions.Save(root,variant,changes),lifetime.Token);
                        await RefreshShelf(book.Id,edition.Id);
                        window.Close();
                        await OpenReaderAsync(book,edition);
                    }
                    catch (Exception error) { note.Text = AppLog.Redact(error.Message); save.IsEnabled = true; }
                };
            }

            window.Show();
            picker.SelectedIndex = Math.Max(0,Array.FindIndex(source.Rows,row=>row.Id == anchor));
            if (compare) candidates.SelectedIndex = 0;
        }
        catch (Exception error)
        {
            string message = AppLog.Redact(error.Message);
            if (anchor == null) desktop?.Inform(message);
            else Wpf.MessageBox.Show(message, "Варианты книги");
        }
    }
}
