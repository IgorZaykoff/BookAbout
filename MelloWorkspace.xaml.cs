// Превращает состояние библиотеки, выбранной книги и операции в представление WPF. Здесь форматируются
// объём, время и затраты для рабочих экранов.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using WpfButton = System.Windows.Controls.Button;
using WpfSelector = System.Windows.Controls.Primitives.Selector;

namespace BookForm;

internal sealed record ShelfBook(LibraryBook Book, BitmapSource? Cover, string Category, string Genre = "")
{
    internal static ShelfBook Load(string root, LibraryBook book)
    {
        string path = LibraryCatalog.Resolve(root, Path.Combine(book.Folder, "source.fb2"));
        string category = "", genre = "", id = "";
        try
        {
            if (File.Exists(path))
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 128L * 1024 * 1024
                });
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.LocalName == "title-info")
                    {
                        using var sub = reader.ReadSubtree();
                        var info = XElement.Load(sub); var ns = info.Name.Namespace;
                        string[] genres = info.Elements(ns + "genre").Select(e => e.Value.Trim()).ToArray();
                        if (genres.Any(g => g.StartsWith("sci") || g.StartsWith("nonf") || g.StartsWith("psy"))) category = "Научпоп";
                        else if (genres.Any(g => g.StartsWith("sf") || g.StartsWith("prose") || g.StartsWith("det") || g.StartsWith("love") || g.StartsWith("adv"))) category = "Художественная";
                        genre = genres.FirstOrDefault() switch
                        {
                            "sf_space" or "sf" or "sf_hard" => "Научная фантастика",
                            "sf_fantasy" => "Фэнтези",
                            "sci_psychology" => "Психология",
                            "sci_economy" or "sci_business" => "Экономика",
                            "sci_history" => "История",
                            _ => category
                        };
                        id = info.Element(ns + "coverpage")?.Element(ns + "image")?.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value.TrimStart('#') ?? "";
                        if (id.Length == 0) break;
                    }
                    else if (id.Length > 0 && reader.LocalName == "binary" && reader.GetAttribute("id") == id)
                    {
                        using var bytes = new MemoryStream();
                        var chunk = new byte[8192]; int count;
                        while ((count = reader.ReadElementContentAsBase64(chunk, 0, chunk.Length)) > 0)
                        {
                            if (bytes.Length + count > 16 * 1024 * 1024) throw new InvalidDataException("Слишком большая встроенная обложка.");
                            bytes.Write(chunk, 0, count);
                        }
                        bytes.Position = 0;
                        var image = new BitmapImage();
                        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 160;
                        image.StreamSource = bytes; image.EndInit(); image.Freeze();
                        return new(book, image, category, genre);
                    }
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or FormatException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        { AppLog.Write("desktop.cover.unavailable", error: e); }
        try { return new(book, BookCover.Read(Path.GetDirectoryName(path)!)?.ShelfImage(), category, genre); }
        catch (Exception error) when (error is FormatException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            AppLog.Write("desktop.saved-cover.unavailable",error:error);
            return new(book,null,category,genre);
        }
    }
}

internal sealed record ShelfVersion(LibraryVariant Variant)
{
    public string Caption => LibraryCatalog.ModeLabel(Variant) + " · " + LibraryCatalog.MethodLabel(Variant.Method) + " · " + Variant.Status + " · " + Variant.UpdatedUtc.ToLocalTime().ToString("dd.MM.yy HH:mm");
}

public partial class MelloWorkspace : System.Windows.Controls.UserControl
{
    internal event Action<string>? Command;
    internal event Action<string, string>? StageModelChanged;
    internal bool Painting;
    internal string Page { get; private set; } = "library";
    internal string Kind { get; private set; } = "fiction";
    internal LibraryBook? Book => (Shelf.SelectedItem as ShelfBook)?.Book;
    internal LibraryVariant? Version => (Versions.SelectedItem as ShelfVersion)?.Variant;
    private ShelfBook[] books = [];
    private LibraryIndex index = new([], [], []);
    private string? filter;
    private long historyRevision;
    internal static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    internal static string Quantity(long n) => n.ToString("N0", Russian);
    internal static string ClockTime(TimeSpan t) => t.TotalHours >= 1 ? ((long)t.TotalHours) + t.ToString(@"\:mm\:ss") : t.ToString(@"m\:ss");
    internal static string DurationWords(TimeSpan t) => (t.TotalHours >= 1 ? (long)t.TotalHours + " ч " : "") + (t.Minutes > 0 ? t.Minutes + " мин " : "") + t.Seconds + " с";
    internal sealed record Choice(string Title, string Description);
    internal sealed record ModelChoice(string Id, string Label);
    internal sealed record Assignment(string Title, string Value)
    {
        public string? Stage { get; init; }
        public string? Model { get; init; }
        public ModelChoice[]? Choices { get; init; }
        public bool Editable { get; init; }
        public bool HasModel => Stage != null;
    }
    internal sealed record Section(string Title, string Body);
    internal void Overview(string text)
    {
        var sections = new List<Section>();
        string heading = "";
        var body = new List<string>();
        void Flush()
        {
            if (heading.Length > 0 || body.Count > 0) sections.Add(new(heading, string.Join("\n\n", body)));
            body.Clear();
        }
        foreach (var paragraph in text.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (paragraph.TrimEnd(':') is "Фабула" or "Оригинальность сюжета" or "Качество письма" or "Жанр и близкие произведения") { Flush(); heading = paragraph.TrimEnd(':'); }
            else body.Add(paragraph);
        }
        Flush();
        AboutSections.ItemsSource = sections;
    }
    internal MelloRun? Stored { get; private set; }

    public MelloWorkspace()
    {
        InitializeComponent();
        foreach (var (name, i) in BookSettingsForm.GraphStageNames.Select((n, i) => (n, i)))
            Steps.Children.Add(new WpfButton { Content = (i + 1) + ". " + name, Tag = "stage" + i });
        Search.ToolTip = "Название или автор";
        System.Windows.Automation.AutomationProperties.SetName(Search, "Название или автор");
    }

    internal static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    internal void Navigate(string page, string? kind = null)
    {
        if (kind != null) Kind = kind;
        Page = page;
        LibraryPage.Visibility = Show(page == "library"); WorkPage.Visibility = Show(page == "work"); RunPage.Visibility = Show(page == "run");
        FictionPane.Visibility = Show(Kind == "fiction"); ThesisPane.Visibility = Show(Kind == "theses"); AboutPane.Visibility = AboutModels.Visibility = Show(Kind == "about");
        ProfilePane.Visibility = Show(Kind != "about");
        Preparation.Visibility = Show(page == "prepare"); Settings.Visibility = Show(page == "settings");
        foreach (var b in TopNav.Children.OfType<WpfButton>())
            WorkspaceChrome.SetSelected(b, Equals(b.Tag, page == "prepare" ? "work" : page));
        WorkspaceChrome.SetSelected(SettingsNav, page == "settings");
        foreach (var b in WorkTabs.Children.OfType<WpfButton>())
            WorkspaceChrome.SetSelected(b, Equals(b.Tag, Kind));
        LiteraryFooter.Visibility = Show(Kind == "about");
        CloseVersions();
        WorkDetails.IsExpanded = false;
        Scroll.ScrollToHome();
    }
    private void WorkspaceResized(object sender, SizeChangedEventArgs e)
    {
        if (Frame == null) return;
        double padding = e.NewSize.Width <= 1060 ? 22 : Math.Min(68, e.NewSize.Width * .044);
        Frame.Margin = new Thickness(padding, 28, padding, 24);
        NavFrame.Margin = new Thickness(padding, 0, padding, 0);
        bool compact = e.NewSize.Width <= 1060;
        bool narrow=e.NewSize.Width<900;
        Brand.Margin=new Thickness(0,0,narrow?8:24,0);
        foreach(var button in TopNav.Children.OfType<WpfButton>().Append(SettingsNav))
        {
            button.Padding=new Thickness(narrow?5:10,0,narrow?5:10,0);
            button.FontSize=narrow?13:14;
        }
        BookHero.MinHeight = compact ? 200 : 219;
        Cover.Width = compact ? 76 : 96;
        BookTitle.FontSize = compact ? 35 : Math.Min(50, e.NewSize.Width * .035);
    }
    private void ClipHero(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width, h = e.NewSize.Height, r = Math.Min(15, e.NewSize.Width / 2);
        if (w <= 0 || h <= 0) return;
        var shape = new StreamGeometry();
        using (var ctx = shape.Open())
        {
            ctx.BeginFigure(new System.Windows.Point(0, h), true, true);
            ctx.LineTo(new System.Windows.Point(0, r), true, false);
            ctx.QuadraticBezierTo(new System.Windows.Point(0, 0), new System.Windows.Point(r, 0), true, false);
            ctx.LineTo(new System.Windows.Point(w - r, 0), true, false);
            ctx.QuadraticBezierTo(new System.Windows.Point(w, 0), new System.Windows.Point(w, r), true, false);
            ctx.LineTo(new System.Windows.Point(w, h), true, false);
        }
        shape.Freeze(); ((FrameworkElement)sender).Clip = shape;
    }
    private void WorkspaceKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && VersionsDialog.IsVisible) { CloseVersions(); e.Handled = true; }
    }
    private void CloseVersions()
    {
        if (VersionsDialog.Visibility != Visibility.Visible) return;
        VersionsDialog.Visibility = Visibility.Collapsed; WorkspaceBody.IsEnabled = true; VersionsLink.Focus();
    }
    internal bool EditorDirty { get; set; }
    private void EditorChanged(object sender, TextChangedEventArgs e) { if (IsInitialized && !Painting) EditorDirty = true; }
    internal void LoadEditor(string rtf, string title, int share)
    {
        Painting = true;
        try
        {
            PrepBook.Text = title; Share.Value = share;
            using var ms = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(rtf));
            new System.Windows.Documents.TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Load(ms, System.Windows.DataFormats.Rtf);
            EditorDirty = false;
        }
        finally { Painting = false; }
    }
    internal string EditorRtf()
    {
        using var ms = new MemoryStream();
        new System.Windows.Documents.TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Save(ms, System.Windows.DataFormats.Rtf);
        return System.Text.Encoding.ASCII.GetString(ms.ToArray());
    }
    internal void Inform(string? text) { Notice.Text = text ?? ""; NoticeBar.Visibility = Show(!string.IsNullOrWhiteSpace(text)); }
    internal void Library(LibraryIndex catalog, ShelfBook[] list, string? selected, string? variant = null)
    {
        index = catalog; books = list;
        FilterShelf(selected);
        SelectVersions(variant);
    }
    internal void RevealBook(string id)
    {
        if (Book?.Id == id) return;
        Painting = true;
        try { filter = null; Search.Clear(); } finally { Painting = false; }
        FilterShelf(id);
    }
    internal void FilterShelf(string? selected)
    {
        foreach (var b in ShelfFilters.Children.OfType<WpfButton>())
            WorkspaceChrome.SetSelected(b, Equals(b.Tag, "filter:" + (filter ?? "Все")));
        string term = Search.Text.Trim();
        SearchHint.Visibility = Show(term.Length == 0);
        var list = books.Where(x => (filter == null || x.Category == filter) && (x.Book.Title + " " + x.Book.Author).Contains(term, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Painting = true;
        try { Shelf.ItemsSource = list; Shelf.SelectedItem = list.FirstOrDefault(x => x.Book.Id == selected) ?? list.FirstOrDefault(); }
        finally { Painting = false; }
        BookCount.Text = list.Length == 0 ? "Книги не найдены" : Quantity(list.Length);
        SelectVersions(null);
    }
    private void SelectVersions(string? preferred)
    {
        var book = Book;
        var rows = index.Variants.Where(v => v.BookId == book?.Id && (v.ResultFile.Length > 0 || LibraryCatalog.IsThesisAttempt(v)))
            .OrderByDescending(v => v.Status == "Готов").ThenByDescending(v => v.UpdatedUtc).Select(v => new ShelfVersion(v)).ToArray();
        var current = preferred ?? Version?.Id;
        Painting = true;
        try { Versions.ItemsSource = rows; Versions.SelectedItem = rows.FirstOrDefault(x => x.Variant.Id == current) ?? rows.FirstOrDefault(); }
        finally { Painting = false; }
        BookTitle.Text = book?.Title ?? "Добавьте первую книгу"; Author.Text = book?.Author ?? ""; Cover.Source = (Shelf.SelectedItem as ShelfBook)?.Cover;
        ShowVersion();
    }
    private void ShowVersion()
    {
        var v = Version; var book = Book; var card = Shelf.SelectedItem as ShelfBook;
        bool result = v is { ResultFile.Length: > 0 }, thesis = v != null && LibraryCatalog.IsThesisAttempt(v);
        string kind = v?.Mode == QuickAbout.Mode ? "обзор" : thesis ? "тезисы" : "пересказ";
        var format = System.IO.Path.GetExtension(book?.SourcePath ?? "").TrimStart('.').ToUpperInvariant();
        Genre.Text = string.Join("  ·  ", new[] { card?.Genre, format }.Where(s => !string.IsNullOrEmpty(s)));
        bool latest = result && Equals((Versions.Items.OfType<ShelfVersion>().FirstOrDefault())?.Variant.Id, v!.Id);
        ResultHeading.Text = v == null ? "Исходная книга" : (latest ? (thesis ? "Последние тезисы" : "Последний " + kind) : (thesis ? "Выбранные тезисы" : "Выбранный " + kind));
        BookStatus.Text = book == null ? "" : v?.Status == "Готов" ? "✓   Готов к чтению" : v?.Status ?? "В библиотеке";
        ResultTitle.Text = v == null ? "Оригинал" : v.Mode == QuickAbout.Mode ? "О чём книга" : LibraryCatalog.MethodLabel(v.Method);
        VersionInfo.Text = v == null ? (book == null ? "" : Quantity(book.Characters) + " знаков") :
            string.Join(" · ", new[] { LibraryCatalog.ModeLabel(v), ProfileCaption(v), v.UpdatedUtc.ToLocalTime().ToString("d MMMM yyyy", Russian) }.Where(s => s.Length > 0));
        BookMetrics.Visibility = Show(result); BookLength.Text = result ? Quantity(v!.Characters) + " зн." : "—";
        BookRatio.Text = result && book?.Characters > 0 ? (100d * v!.Characters / book.Characters).ToString("0.0", Russian) + "%" : "—";
        BookTime.Text = "—"; Read.Content = result ? "Читать " + kind : "Открыть оригинал";
        Read.IsEnabled = VersionsLink.IsEnabled = book != null;
        FindCover.Visibility = Show(book != null && (Shelf.SelectedItem as ShelfBook)?.Cover == null);
        VersionBook.Text = book?.Title ?? ""; ExportNote.Text = v?.AttemptParameters ?? "";
    }
    internal static string ProfileCaption(LibraryVariant v)
    {
        if (v.Version != SceneRetelling.Version) return "";
        var route = v.Method == SceneRetelling.CompactMethod ? BookWorkRoute.CompactPlan : BookWorkRoute.Significance;
        string folder = System.IO.Path.GetFileName(v.RunFolder);
        foreach (var profile in new[] { WorkModelProfile.Quality, WorkModelProfile.Balanced })
        {
            string suffix = ResultStore.Hash(new WorkModelSelection(profile, 0).Identity(route))[..12];
            if (folder.EndsWith("-" + suffix, StringComparison.Ordinal))
                return profile == WorkModelProfile.Quality ? "профиль «Качество»" : "профиль «Сбалансированный»";
        }
        return "";
    }
    internal async Task CardTime(string root)
    {
        var v = Version;
        if (v == null || v.ResultFile.Length == 0) return;
        var record = Stored;
        TimeSpan? time = record?.Variant == v.Id ? record.Updated - record.Started :
            await Task.Run(() => BookSettingsForm.VariantElapsed(root, v));
        if (Version?.Id == v.Id) BookTime.Text = time is { } t ? DurationWords(TimeSpan.FromSeconds(Math.Round(t.TotalSeconds))) : "—";
    }
    internal async Task LoadHistory(string root)
    {
        var book = Book; long rev = ++historyRevision;
        Stored = null; ContinueBook.Visibility = Visibility.Collapsed;
        if (book == null) return;
        var record = await Task.Run(() => MelloRunHistory.Latest(root, book.Id));
        if (rev != historyRevision || Book?.Id != book.Id) return;
        Stored = record;
        await CardTime(root);
        if (rev != historyRevision || Book?.Id != book.Id) return;
        ContinueBook.Visibility = Show(record != null && record.State != "Готов");
    }
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (IsInitialized && !Painting) { FilterShelf(Book?.Id); Command?.Invoke("selection"); } }
    internal void ShowLocalModels(IEnumerable<ModelOption> models)
    {
        string? previous = (RuntimeModel.SelectedItem as ModelOption)?.Id;
        var available = models.Concat(LocalModelSettings.SavedModels()).DistinctBy(m => m.Id).ToArray();
        RuntimeModel.ItemsSource = available;
        RuntimeModel.SelectedItem = available.FirstOrDefault(m => m.Id == previous) ?? available.FirstOrDefault();
        ShowRuntimeSettings();
    }

    private void RuntimeModelChanged(object sender, SelectionChangedEventArgs e) => ShowRuntimeSettings();

    private void ShowRuntimeSettings()
    {
        if (SaveRuntime == null) return;
        var model = RuntimeModel.SelectedItem as ModelOption;
        SaveRuntime.IsEnabled = RuntimeContext.IsEnabled = RuntimeStreams.IsEnabled = model != null;
        var value = model == null ? null : LocalModelSettings.Saved(model.Id) ?? LocalModelSettings.Default(model.Id, model.IsEmbedding, model.Context);
        RuntimeContext.Text = value?.ContextTokens.ToString() ?? "";
        RuntimeStreams.Text = value?.Streams.ToString() ?? "";
        LocalStatus.Text = model == null ? "Обновите список моделей LM Studio." :
            model.Id + (model.Context is int max ? $" · максимум {max:N0} токенов" : "");
    }

    internal void SaveLocalRuntime()
    {
        if (RuntimeModel.SelectedItem is not ModelOption model) return;
        if (!int.TryParse(RuntimeContext.Text.Trim(), out int context) || !int.TryParse(RuntimeStreams.Text.Trim(), out int streams))
            throw new InvalidDataException("Введите контекст и количество потоков целыми числами.");
        new LocalModelSettings(context, streams).Save(model.Id, model.Context, model.IsEmbedding);
        Inform("Параметры сохранены для " + model.Name + ".");
    }

    private void BookChanged(object sender, SelectionChangedEventArgs e) { if (!Painting && IsInitialized) { SelectVersions(null); Command?.Invoke("selection"); } }
    private void VersionChanged(object sender, SelectionChangedEventArgs e) { if (!Painting && IsInitialized) { ShowVersion(); Command?.Invoke("version"); } }
    private void ShelfDoubleClick(object sender, MouseButtonEventArgs e) { if (Book != null) Command?.Invoke("read"); }
    private void CommandClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not WpfButton { Tag: string cmd }) return;
        if (cmd == "versions") { VersionsDialog.Visibility = Visibility.Visible; WorkspaceBody.IsEnabled = false; Versions.Focus(); e.Handled = true; return; }
        if (cmd == "closeVersions") { CloseVersions(); e.Handled = true; return; }
        if (cmd is "catalog" or "export" or "compareEditions" or "editEdition") CloseVersions();
        if (cmd.StartsWith("filter:")) { filter = cmd[7..] switch { "Все" => null, var name => name }; FilterShelf(Book?.Id); Command?.Invoke("selection"); }
        else Command?.Invoke(cmd);
        e.Handled = true;
    }
    private void OptionChanged(object sender, SelectionChangedEventArgs e) { if (!Painting && sender is WpfSelector c && c.SelectedIndex >= 0) Command?.Invoke(c.Name); }
    private void ChangeStageModel(object sender, SelectionChangedEventArgs e)
    {
        if (!Painting && sender is WpfSelector
            { IsEnabled: true, DataContext: Assignment { Stage: { } stage } row, SelectedValue: string model } &&
            model != row.Model)
            StageModelChanged?.Invoke(stage, model);
    }
    private void SpeedClick(object sender, RoutedEventArgs e) { if (!Painting) Command?.Invoke("Fast"); }
    private void CommitLimit(object sender, RoutedEventArgs e) { if (!Painting && Limit.IsEnabled) Command?.Invoke("Limit"); }
    private void LimitKey(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Enter) { Command?.Invoke("Limit"); e.Handled = true; } }
    internal static void Options(WpfSelector target, IEnumerable<string> options, int selection)
    {
        var values = options.ToArray();
        if (target.ItemsSource is not string[] old || !old.SequenceEqual(values)) target.ItemsSource = values;
        target.SelectedIndex = selection;
    }
}
