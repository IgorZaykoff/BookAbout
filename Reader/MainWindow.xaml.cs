// Открывает книгу и управляет настройками двухпанельного чтения. Изменение оформления может
// потребовать новой разбивки текста на страницы.

using Microsoft.Win32;
using RetellsMello.Fb2Reader.OnePage;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RetellsMello.Fb2Reader.TwoPages;

public enum ReaderSide
{
    Left,
    Right
}

public partial class MainWindow : Window
{
    private sealed record RetellingTraceLink(string ThesisId, IReadOnlyList<string> SourceIds,
        string? Role = null, bool StartsGroup = false, string? FragmentId = null, bool SourceEdited = false, string? ClaimNote = null);
    private sealed record RetellingTraceSource(
        string SourceId,
        int ParagraphOrdinal,
        string ChapterTitle,
        string Text);
    private sealed record RetellingTraceManifest(
        int Version,
        string BookId,
        int DetailLevel,
        int DetailPercent,
        string OriginalPath,
        string RetellingPath,
        IReadOnlyList<RetellingTraceLink> Links,
        IReadOnlyList<RetellingTraceSource>? Sources = null);

    private sealed record HighlightState(
        Paragraph Paragraph,
        object Foreground,
        object Background,
        object FontWeight);

    private sealed class PaneState
    {
        public required ReaderSide Side { get; init; }
        public required FlowDocumentPageViewer Viewer { get; init; }
        public required FrameworkElement EmptyState { get; init; }
        public required TextBlock ProgressStatus { get; init; }
        public required TextBlock PageStatus { get; init; }
        public required TextBlock ChapterStatus { get; init; }
        public required TextBlock ClockStatus { get; init; }
        public required ColumnDefinition ReadProgressColumn { get; init; }
        public required ColumnDefinition UnreadProgressColumn { get; init; }
        public Fb2Book? Book { get; set; }
        public string? BookPath { get; set; }
        public Paragraph? BookTitleParagraph { get; set; }
        public Paragraph? AuthorParagraph { get; set; }
        public Dictionary<string, Block> ChapterBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Paragraph> ParagraphsById { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(Paragraph Paragraph, BookParagraph Source)> BodyParagraphs { get; } = [];
        public List<(Paragraph Paragraph, BookChapter Chapter)> ChapterHeadings { get; } = [];
        public DependencyPropertyDescriptor? PageNumberDescriptor { get; set; }
        public DependencyPropertyDescriptor? PageCountDescriptor { get; set; }
        public EventHandler? PaginationHandler { get; set; }
    }

    private readonly string _dataDirectory = Path.Combine(
        Environment.GetEnvironmentVariable("BOOKABOUT_SETTINGS_ROOT") is { Length: > 0 } path ? Path.GetFullPath(path)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BookAbout"), "Reader");
    private readonly ObservableCollection<BookmarkRecord> _bookmarks = [];
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly PaneState _left;
    private readonly PaneState _right;
    private ReaderSettings _settings = new();
    private ReaderSide _activeSide = ReaderSide.Left;
    private bool _isInitializing = true;
    private bool _isFullScreen;
    private WindowStyle _previousWindowStyle;
    private WindowState _previousWindowState;
    private RetellingTraceManifest? _traceManifest;
    private readonly Dictionary<string, RetellingTraceLink> _traceByThesis = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Paragraph> _traceSourceParagraphs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HighlightState> _traceHighlights = [];

    public MainWindow(bool restoreState=true)
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new Uri("/BookAbout.Reader;component/ReaderTheme.xaml",UriKind.Relative) });
        InitializeComponent();
        ReaderViewerChrome.RemoveBuiltInNavigation(LeftReader);
        ReaderViewerChrome.RemoveBuiltInNavigation(RightReader);
        _left = CreatePane(ReaderSide.Left, LeftReader, LeftEmptyState,
            LeftProgressStatus, LeftPageStatus, LeftChapterStatus, LeftClockStatus,
            LeftReadProgressColumn, LeftUnreadProgressColumn);
        _right = CreatePane(ReaderSide.Right, RightReader, RightEmptyState,
            RightProgressStatus, RightPageStatus, RightChapterStatus, RightClockStatus,
            RightReadProgressColumn, RightUnreadProgressColumn);
        AttachPagination(_left);
        AttachPagination(_right);

        if(restoreState)LoadState();
        FontFamilyCombo.ItemsSource = Fonts.SystemFontFamilies
            .Select(font => font.Source)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        ApplySettingsToControls();
        BookmarksList.ItemsSource = _bookmarks;
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        SetActive(ReaderSide.Left);
        UpdatePaneStatus(_left);
        UpdatePaneStatus(_right);
        UpdateWindowTitle();
        _isInitializing = false;

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            DetachPagination(_left);
            DetachPagination(_right);
            if(restoreState)SaveState();
        };
    }

    private static PaneState CreatePane(ReaderSide side, FlowDocumentPageViewer viewer, FrameworkElement emptyState,
        TextBlock progressStatus, TextBlock pageStatus, TextBlock chapterStatus,
        TextBlock clockStatus, ColumnDefinition readColumn, ColumnDefinition unreadColumn) => new()
        {
            Side = side,
            Viewer = viewer,
            EmptyState = emptyState,
            ProgressStatus = progressStatus,
            PageStatus = pageStatus,
            ChapterStatus = chapterStatus,
            ClockStatus = clockStatus,
            ReadProgressColumn = readColumn,
            UnreadProgressColumn = unreadColumn
        };

    private PaneState ActivePane => _activeSide == ReaderSide.Left ? _left : _right;

    // Подключает обработчики текущего документа. При замене документа прежнюю пагинацию нужно отсоединить,
    // иначе старые уведомления изменят новый экран.
    private void AttachPagination(PaneState pane)
    {
        pane.Viewer.SizeChanged+=(_,_)=>{synchronizedPages.Remove(pane.Side);QueueSynchronization(pane);};
        pane.PageNumberDescriptor = DependencyPropertyDescriptor.FromProperty(
            FlowDocumentPageViewer.MasterPageNumberProperty, typeof(FlowDocumentPageViewer));
        pane.PageCountDescriptor = DependencyPropertyDescriptor.FromProperty(
            FlowDocumentPageViewer.PageCountProperty, typeof(FlowDocumentPageViewer));
        pane.PaginationHandler = (_, _) => Dispatcher.BeginInvoke(
            () => { UpdatePaneStatus(pane); QueueSynchronization(pane); }, DispatcherPriority.Background);
        pane.PageNumberDescriptor?.AddValueChanged(pane.Viewer, pane.PaginationHandler);
        pane.PageCountDescriptor?.AddValueChanged(pane.Viewer, pane.PaginationHandler);
    }

    private static void DetachPagination(PaneState pane)
    {
        if (pane.PaginationHandler is null) return;
        pane.PageNumberDescriptor?.RemoveValueChanged(pane.Viewer, pane.PaginationHandler);
        pane.PageCountDescriptor?.RemoveValueChanged(pane.Viewer, pane.PaginationHandler);
    }

    private void LoadState()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            var settingsPath = Path.Combine(_dataDirectory, "settings.json");
            if (File.Exists(settingsPath))
                _settings = JsonSerializer.Deserialize<ReaderSettings>(File.ReadAllText(settingsPath)) ?? new ReaderSettings();

            var bookmarksPath = Path.Combine(_dataDirectory, "bookmarks.json");
            if (File.Exists(bookmarksPath))
            {
                foreach (var bookmark in JsonSerializer.Deserialize<List<BookmarkRecord>>(File.ReadAllText(bookmarksPath)) ?? [])
                    _bookmarks.Add(bookmark);
            }
        }
        catch
        {
            _settings = new ReaderSettings();
            _bookmarks.Clear();
        }
    }

    // Сохраняет настройки и позиции чтения для следующего открытия. Данные относятся к выбранному
    // документу и панели.
    private void SaveState()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            File.WriteAllText(Path.Combine(_dataDirectory, "settings.json"),
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(_dataDirectory, "bookmarks.json"),
                JsonSerializer.Serialize(_bookmarks.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Reading remains available when the user profile is read-only.
        }
    }

    private void ApplySettingsToControls()
    {
        SelectComboByContent(FontFamilyCombo, _settings.FontFamily);
        SelectComboByContent(FontSizeCombo, _settings.FontSize.ToString("0", CultureInfo.InvariantCulture));
        SelectComboByTag(LineHeightCombo, _settings.LineHeightMultiplier);
        SelectComboByTag(ParagraphSpacingCombo, _settings.ParagraphSpacing);
    }

    private static void SelectComboByContent(ComboBox combo, string value)
    {
        combo.SelectedItem = combo.Items.Cast<object>()
            .FirstOrDefault(item => string.Equals(GetItemValue(item), value, StringComparison.OrdinalIgnoreCase))
            ?? combo.Items.Cast<object>().FirstOrDefault();
    }

    private static void SelectComboByTag(ComboBox combo, double value)
    {
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => double.TryParse(item.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var itemValue)
                                    && Math.Abs(itemValue - value) < 0.01)
            ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private static string? GetItemValue(object? item) => item is ComboBoxItem comboItem
        ? comboItem.Content?.ToString()
        : item?.ToString();

    private void PageBack_Click(object sender,RoutedEventArgs e){if(ActivePane.Viewer.CanGoToPreviousPage)ActivePane.Viewer.PreviousPage();}
    private void PageForward_Click(object sender,RoutedEventArgs e){if(ActivePane.Viewer.CanGoToNextPage)ActivePane.Viewer.NextPage();}
    private void ReadingMode_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(_left==null||_right==null)return;
        bool left=ReadingMode.SelectedIndex!=2,right=ReadingMode.SelectedIndex!=1;
        SpreadGrid.ColumnDefinitions[0].Width=left?new GridLength(1,GridUnitType.Star):new GridLength(0);
        SpreadGrid.ColumnDefinitions[1].Width=new GridLength(left&&right?18:0);
        SpreadGrid.ColumnDefinitions[2].Width=right?new GridLength(1,GridUnitType.Star):new GridLength(0);
        LeftPageSurface.Visibility=left?Visibility.Visible:Visibility.Collapsed;
        RightPageSurface.Visibility=right?Visibility.Visible:Visibility.Collapsed;
        if(!left||!right)SetActive(left?ReaderSide.Left:ReaderSide.Right);
        ApplyThesisBackground();
    }

    private void SetActive(ReaderSide side)
    {
        _activeSide = side = ReadingMode.SelectedIndex switch {1=>ReaderSide.Left,2=>ReaderSide.Right,_=>side};
        OpenBookButton.Content = side == ReaderSide.Left ? "Открыть слева" : "Открыть справа";
        RefreshContents();
        RefreshBookmarks();
    }

    private void LeftPage_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SetActive(ReaderSide.Left);
    private void RightPage_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SetActive(ReaderSide.Right);
    private void OpenLeftBook_Click(object sender, RoutedEventArgs e) { SetActive(ReaderSide.Left); OpenActiveBook(); }
    private void OpenRightBook_Click(object sender, RoutedEventArgs e) { SetActive(ReaderSide.Right); OpenActiveBook(); }
    private void OpenActiveBook_Click(object sender, RoutedEventArgs e) => OpenActiveBook();

    private void OpenActiveBook()
    {
        var dialog = new OpenFileDialog
        {
            Title = _activeSide == ReaderSide.Left ? "Открыть книгу на левой странице" : "Открыть книгу на правой странице",
            Filter = "Книги FictionBook (*.fb2)|*.fb2|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) OpenBookFromPath(_activeSide, dialog.FileName);
    }

    public void OpenBookFromPath(ReaderSide side, string path, bool showError = true)
    {
        _traceManifest=null;_traceByThesis.Clear();_traceSourceParagraphs.Clear();ClearTraceHighlights();
        ApplyThesisBackground();
        SynchronizationStatus = "";
        SetReadingHeadersVisible(false);
        var pane = side == ReaderSide.Left ? _left : _right;
        try
        {
            Cursor = Cursors.Wait;
            pane.Book = Fb2Parser.Parse(path);
            pane.BookPath = Path.GetFullPath(path);
            BuildDocument(pane);
            pane.EmptyState.Visibility = Visibility.Collapsed;
            SetActive(side);
            UpdateWindowTitle();
            CloseFlyouts();
            HideBars();
        }
        catch (Exception exception)
        {
            if(!showError)throw;
            MessageBox.Show(this, $"Не удалось открыть книгу.\n\n{exception.Message}",
                "BookAbout — параллельное чтение", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Cursor = Cursors.Arrow;
        }
    }

    // Для связанной пары документов одновременно устанавливаются обе панели и таблица соответствий.
    // Раздельное открытие двух FB2 не восстановило бы переходы между ними.
    public bool OpenTracePackage(
        string originalPath,
        string retellingPath,
        string manifestPath,
        bool showError = true)
    {
        try
        {
            LastOpenError=null;
            _traceManifest=null;_traceByThesis.Clear();_traceSourceParagraphs.Clear();
            OpenBookFromPath(ReaderSide.Left, originalPath, false);
            OpenBookFromPath(ReaderSide.Right, retellingPath, false);
            if (_left.Book is null || _right.Book is null)
            {
                throw new InvalidDataException("Не удалось загрузить обе стороны пересказа.");
            }

            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                PropertyNameCaseInsensitive = true,
            };
            _traceManifest = JsonSerializer.Deserialize<RetellingTraceManifest>(
                File.ReadAllText(manifestPath), options)
                ?? throw new InvalidDataException("Файл связей пуст или повреждён.");
            if (_traceManifest.Version is not (1 or 2 or 3) || _traceManifest.Links.Count == 0)
            {
                throw new InvalidDataException("Файл связей имеет неподдерживаемый формат.");
            }

            _traceByThesis.Clear();
            foreach (var link in _traceManifest.Links)
            {
                if (string.IsNullOrWhiteSpace(link.ThesisId) || link.SourceIds==null || (_traceManifest.Version<3 && link.SourceIds.Count == 0))
                {
                    throw new InvalidDataException("В файле связей найден тезис без предложений оригинала.");
                }
                _traceByThesis[link.ThesisId] = link;
            }

            ResolveTraceSourceParagraphs();

            var missingTheses = _traceByThesis.Keys.Where(id => !_right.ParagraphsById.ContainsKey(id)).Take(3).ToArray();
            var missingSources = _traceByThesis.Values.SelectMany(link => link.SourceIds)
                .Where(id => !_traceSourceParagraphs.ContainsKey(id)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
            if (missingTheses.Length > 0 || missingSources.Length > 0)
            {
                throw new InvalidDataException(
                    "Файл связей не соответствует FB2: " +
                    string.Join(", ", missingTheses.Concat(missingSources)));
            }

            AttachTraceHandlers();
            SetActive(ReaderSide.Left);
            SynchronizationStatus = "Синхронизация по содержанию. Листайте или нажмите абзац с любой стороны.";
            OriginalCounts.Text = ReadingStatistics.Count(_left.Book).ToString();
            RetellingCounts.Text = ReadingStatistics.Count(_right.Book).ToString();
            SetReadingHeadersVisible(true);
            HideBars();
            return true;
        }
        catch (Exception exception)
        {
            LastOpenError=exception.Message;
            _traceManifest = null;
            _traceByThesis.Clear();
            _traceSourceParagraphs.Clear();
            ClearTraceHighlights();
            ApplyThesisBackground();
            SetReadingHeadersVisible(false);
            if (showError)
            {
                MessageBox.Show(this, $"Не удалось загрузить связи пересказа.\n\n{exception.Message}",
                    "BookAbout — параллельное чтение", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }
    }

    private void SetReadingHeadersVisible(bool visible)
    {
        OriginalHeader.Visibility = RetellingHeader.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) SetSemanticReview(null);
    }

    private Action<string>? reviewFragment;
    private string? selectedReviewFragment;

    public void SetSemanticReview(Action<string>? review)
    {
        reviewFragment = review;
        selectedReviewFragment = null;
        SemanticReview.IsEnabled = false;
        SemanticReview.Visibility = review == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SemanticReview_Click(object sender, RoutedEventArgs e)
    {
        if (selectedReviewFragment is {} id) reviewFragment?.Invoke(id);
    }

    private void UpdateWindowTitle()
    {
        var leftTitle = _left.Book?.Title ?? "Левая страница";
        var rightTitle = _right.Book?.Title ?? "Правая страница";
        Title = $"{leftTitle} ⇄ {rightTitle} · BookAbout — параллельное чтение";
    }

    private void BuildDocument(PaneState pane)
    {
        if (pane.Book is null) return;
        pane.ChapterBlocks.Clear();
        pane.ParagraphsById.Clear();
        pane.BodyParagraphs.Clear();
        pane.ChapterHeadings.Clear();

        var document = new FlowDocument
        {
            Background = Brushes.Transparent,
            Foreground = (Brush)FindResource("MelloTextBrush"),
            FontFamily = new FontFamily(_settings.FontFamily),
            FontSize = _settings.FontSize,
            PagePadding = new Thickness(48, 42, 48, 46),
            ColumnGap = 0,
            ColumnWidth = double.PositiveInfinity,
            IsHyphenationEnabled = _settings.Hyphenation,
            IsOptimalParagraphEnabled = false,
            LineHeight = _settings.FontSize * _settings.LineHeightMultiplier
        };

        if (!string.IsNullOrWhiteSpace(pane.Book.CoverImageId))
        {
            document.Blocks.Add(CreateImageBlock(pane.Book, pane.Book.CoverImageId, pane.Book.Title, isCover: true));
        }

        var title = new Paragraph
        {
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 55, 0, 18),
            KeepWithNext = true
        };
        var titleRun = new Run(pane.Book.Title)
        {
            FontFamily = new FontFamily("Georgia"), FontSize = _settings.FontSize * 1.75,
            FontWeight = FontWeights.SemiBold
        };
        title.Inlines.Add(titleRun);
        document.Blocks.Add(title);
        pane.BookTitleParagraph = title;

        if (!string.IsNullOrWhiteSpace(pane.Book.Author))
        {
            var author = new Paragraph(new Run(pane.Book.Author))
            {
                TextAlignment = TextAlignment.Center, FontFamily = new FontFamily("Georgia"),
                FontSize = _settings.FontSize, Foreground = (Brush)FindResource("MelloLabelTextBrush"),
                Margin = new Thickness(0, 0, 0, 60)
            };
            document.Blocks.Add(author);
            pane.AuthorParagraph = author;
        }
        else pane.AuthorParagraph = null;

        foreach (var chapter in pane.Book.Chapters)
        {
            var heading = new Paragraph
            {
                BreakPageBefore = _settings.ChapterOnNewPage && chapter.IsOfficialChapter,
                KeepWithNext = true,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 22, 0, 24)
            };
            var headingInlines = chapter.TitleInlines.Count > 0
                ? chapter.TitleInlines
                : [new BookInline(chapter.Title)];
            AddFormattedInlines(pane.Book, heading, headingInlines);
            foreach (var run in heading.Inlines.OfType<Run>())
            {
                run.FontFamily = new FontFamily("Georgia");
                run.FontSize = _settings.FontSize * (chapter.Level == 0 ? 1.45 : 1.25);
                if (run.FontWeight == FontWeights.Normal) run.FontWeight = FontWeights.SemiBold;
            }
            document.Blocks.Add(heading);
            pane.ChapterBlocks[chapter.Id] = heading;
            foreach(string id in chapter.TitleIds)pane.ParagraphsById[id]=heading;
            pane.ChapterHeadings.Add((heading, chapter));

            foreach (var source in chapter.Paragraphs)
            {
                var block = CreateBlock(pane.Book, source);
                document.Blocks.Add(block);
                if(block is Table table)foreach(var row in table.RowGroups.SelectMany(g=>g.Rows))foreach(var cell in row.Cells)foreach(var child in cell.Blocks.OfType<Paragraph>())if(child.Tag is string[] ids)foreach(string id in ids)pane.ParagraphsById[id]=child;
                if (block is Paragraph paragraph)
                {
                    pane.BodyParagraphs.Add((paragraph, source));
                    if (!string.IsNullOrWhiteSpace(source.Id))
                    {
                        pane.ParagraphsById[source.Id] = paragraph;
                    }
                }
            }
        }

        pane.Viewer.Document = document;
        if (_traceManifest is not null)
        {
            ResolveTraceSourceParagraphs();
            AttachTraceHandlers();
        }
        Dispatcher.BeginInvoke(() =>
        {
            pane.Viewer.FirstPage();
            UpdatePaneStatus(pane);
        });
    }

    private void AttachTraceHandlers()
    {
        ApplyThesisBackground();
        ApplyThesisTypography();
        BuildSynchronizationIndex();
        foreach (var (thesisId, _) in _traceByThesis)
        {
            if (!_right.ParagraphsById.TryGetValue(thesisId, out var paragraph)) continue;
            paragraph.Cursor = Cursors.Hand;
            ToolTipService.SetToolTip(paragraph, "Показать связанные предложения оригинала");
            paragraph.MouseLeftButtonDown -= TraceThesis_MouseLeftButtonDown;
            paragraph.MouseLeftButtonDown += TraceThesis_MouseLeftButtonDown;
        }
    }

    private void ApplyThesisBackground()
    {
        Brush? background = ReadingMode.SelectedIndex!=0 || _traceByThesis.Values.Any(link => link.Role != null)
            ? new SolidColorBrush(Color.FromRgb(250, 248, 242)) : null;
        PageTexture.Visibility = background == null ? Visibility.Visible : Visibility.Collapsed;
        RootGrid.Background = background ?? new SolidColorBrush(Color.FromRgb(250, 248, 242));
        LeftPageSurface.Background = background;
        RightPageSurface.Background = background;
    }

    private void ApplyThesisTypography()
    {
        foreach(var old in _thesisSeparators)
            if(old.Parent is FlowDocument doc) doc.Blocks.Remove(old);
        _thesisSeparators.Clear();
        foreach (var link in _traceByThesis.Values)
        {
            if (link.Role is not { } role || !_right.ParagraphsById.TryGetValue(link.ThesisId, out var paragraph)) continue;
            bool thesis = role == "thesis";
            var (r, g, b) = role switch
            {
                "thesis" => (0, 0, 0),
                "transition" => (48, 88, 105),
                "example" => (66, 89, 50),
                "evidence" or "explanation" => (95, 66, 109),
                "mechanism" => (95, 69, 56),
                "definition" => (56, 71, 107),
                "context" => (84, 88, 95),
                "condition" => (112, 70, 39),
                "caveat" => (124, 57, 46),
                "objection" => (120, 57, 87),
                "answer" => (38, 88, 78),
                _ => (73, 77, 87)
            };
            paragraph.Foreground = new SolidColorBrush(Color.FromRgb((byte)r, (byte)g, (byte)b));
            paragraph.FontSize = thesis ? _settings.FontSize + 2 : _settings.FontSize;
            paragraph.LineHeight = paragraph.FontSize * _settings.LineHeightMultiplier;
            paragraph.FontWeight = thesis ? FontWeights.SemiBold : FontWeights.Normal;
            paragraph.Margin = new Thickness(paragraph.Margin.Left,
                link.StartsGroup ? _settings.FontSize * _settings.LineHeightMultiplier : 0,
                0, Math.Max(4, _settings.ParagraphSpacing * .5));
            paragraph.KeepWithNext = role is "transition" or "definition" or "context";
            if(link.StartsGroup && paragraph.Parent is FlowDocument document)
            {
                var separator=new Paragraph(new InlineUIContainer(new Border { Width=80,Height=1,
                    Background=Brushes.Gray,HorizontalAlignment=HorizontalAlignment.Center,
                    Margin=new Thickness(0) })) { KeepWithNext=true,Margin=new Thickness(0,8,0,8),
                    TextAlignment=TextAlignment.Center,FontSize=1,LineHeight=2 };
                document.Blocks.InsertBefore(paragraph,separator);
                _thesisSeparators.Add(separator);
            }
        }
    }
    private readonly List<Paragraph> _thesisSeparators=[];

    // Переводит адреса из пакета в абзацы уже построенного документа. Координаты экранных страниц могут
    // измениться при выборе другого шрифта.
    private void ResolveTraceSourceParagraphs()
    {
        _traceSourceParagraphs.Clear();
        if (_traceManifest is null) return;

        foreach (var sourceId in _traceManifest.Links.SelectMany(link => link.SourceIds).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_left.ParagraphsById.TryGetValue(sourceId, out var paragraph))
            {
                _traceSourceParagraphs[sourceId] = paragraph;
            }
        }

        if (_traceManifest.Sources is not { Count: > 0 } || _left.Book is null) return;

        var renderedSourceText = new Dictionary<Paragraph, string>();
        foreach (var (paragraph, chapter) in _left.ChapterHeadings)
        {
            renderedSourceText[paragraph] = chapter.Title;
        }
        foreach (var (paragraph, source) in _left.BodyParagraphs)
        {
            renderedSourceText[paragraph] = source.Text;
        }

        var candidates = (_left.Viewer.Document as FlowDocument)?.Blocks
            .OfType<Paragraph>()
            .Where(renderedSourceText.ContainsKey)
            .Select(paragraph => (
                Paragraph: paragraph,
                Text: NormalizeTraceText(renderedSourceText[paragraph])))
            .Where(item => item.Text.Length > 0)
            .ToArray();
        if (candidates is not { Length: > 0 }) return;
        var candidateIndex = 0;
        var previousParagraphOrdinal = -1;
        foreach (var source in _traceManifest.Sources)
        {
            if (_traceSourceParagraphs.ContainsKey(source.SourceId)) continue;
            var sourceText = NormalizeTraceText(source.Text);
            if (sourceText.Length == 0) continue;
            if (previousParagraphOrdinal >= 0 && source.ParagraphOrdinal != previousParagraphOrdinal)
            {
                candidateIndex = Math.Min(candidateIndex + 1, candidates.Length - 1);
            }

            var foundIndex = FindTraceCandidate(candidates, sourceText, candidateIndex);
            if (foundIndex < 0) foundIndex = FindTraceCandidate(candidates, sourceText, 0);
            if (foundIndex >= 0)
            {
                _traceSourceParagraphs[source.SourceId] = candidates[foundIndex].Paragraph;
                candidateIndex = foundIndex;
                previousParagraphOrdinal = source.ParagraphOrdinal;
            }
        }
    }

    private static int FindTraceCandidate((Paragraph Paragraph, string Text)[] candidates, string sourceText, int startIndex)
    {
        for (var index = Math.Max(0, startIndex); index < candidates.Length; index++)
        {
            if (candidates[index].Text.Contains(sourceText, StringComparison.Ordinal)) return index;
        }
        return -1;
    }

    private static string NormalizeTraceText(string value)
    {
        var typographyNeutral = value.Normalize(NormalizationForm.FormKC)
            .Replace("…", "...", StringComparison.Ordinal)
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace('−', '-')
            .Replace('‑', '-')
            .Replace('«', '"')
            .Replace('»', '"')
            .Replace('“', '"')
            .Replace('”', '"')
            .Replace('„', '"');
        return string.Join(' ', typographyNeutral.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();
    }

    private void TraceThesis_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if(sender is Paragraph paragraph){SetActive(ReaderSide.Right);SynchronizeParagraph(ReaderSide.Right,paragraph);e.Handled=true;}
    }

    private void Highlight(Paragraph paragraph, Color foreground, Color background)
    {
        _traceHighlights.Add(new HighlightState(
            paragraph,
            paragraph.ReadLocalValue(TextElement.ForegroundProperty),
            paragraph.ReadLocalValue(TextElement.BackgroundProperty),
            paragraph.ReadLocalValue(TextElement.FontWeightProperty)));
        paragraph.Background = new SolidColorBrush(background);
        // Highlight color only: changing weight can repaginate the other pane.
    }

    // Снимает временное выделение ссылок перед очередным переходом. Исходные свойства оформления следует
    // вернуть, иначе подсветка останется частью документа.
    private void ClearTraceHighlights()
    {
        foreach (var state in _traceHighlights)
        {
            RestoreLocalValue(state.Paragraph, TextElement.ForegroundProperty, state.Foreground);
            RestoreLocalValue(state.Paragraph, TextElement.BackgroundProperty, state.Background);
            RestoreLocalValue(state.Paragraph, TextElement.FontWeightProperty, state.FontWeight);
        }
        _traceHighlights.Clear();
    }

    private static void RestoreLocalValue(DependencyObject target, DependencyProperty property, object value)
    {
        if (value == DependencyProperty.UnsetValue) target.ClearValue(property);
        else target.SetValue(property, value);
    }

    private Block CreateBlock(Fb2Book book, BookParagraph source) => source.Kind switch
    {
        ParagraphKind.Image when !string.IsNullOrWhiteSpace(source.ImageId) =>
            CreateImageBlock(book, source.ImageId, source.ImageAlt, isCover: false),
        ParagraphKind.Table when source.Table is not null => CreateTableBlock(book, source.Table),
        _ => CreateParagraph(book, source),
    };

    private Paragraph CreateParagraph(Fb2Book book, BookParagraph source)
    {
        var paragraph = new Paragraph { Padding = new Thickness(1,0,2,0) };
        if (source.Kind != ParagraphKind.Empty)
        {
            AddFormattedInlines(
                book,
                paragraph,
                source.Inlines is { Count: > 0 } ? source.Inlines : [new BookInline(source.Text)]);
        }
        if (_settings.FootnotesOnPage && !string.IsNullOrWhiteSpace(source.NoteId)
            && book.Notes.TryGetValue(source.NoteId, out var note))
        {
            paragraph.Inlines.Add(new LineBreak());
            paragraph.Inlines.Add(new Run($"{source.NoteId}. {note}")
            {
                FontSize = Math.Max(11, _settings.FontSize * 0.72),
                FontStyle = FontStyles.Italic,
                Foreground = (Brush)FindResource("MelloLabelTextBrush")
            });
        }
        ApplyParagraphTypography(paragraph, source);
        return paragraph;
    }

    private void AddFormattedInlines(
        Fb2Book book,
        Paragraph paragraph,
        IReadOnlyList<BookInline> sourceInlines)
    {
        foreach (var source in sourceInlines)
        {
            if (!string.IsNullOrWhiteSpace(source.ImageId))
            {
                paragraph.Inlines.Add(new InlineUIContainer(
                    CreateImageElement(book, source.ImageId, source.ImageAlt, isInline: true))
                {
                    BaselineAlignment = BaselineAlignment.Center,
                });
                continue;
            }

            var run = new Run(source.Text);
            if (source.Style.HasFlag(InlineStyle.Bold)) run.FontWeight = FontWeights.Bold;
            if (source.Style.HasFlag(InlineStyle.Italic)) run.FontStyle = FontStyles.Italic;
            if (source.Style.HasFlag(InlineStyle.Code))
            {
                run.FontFamily = new FontFamily("Consolas");
                run.Background = new SolidColorBrush(Color.FromRgb(241, 235, 226));
            }
            if (source.Style.HasFlag(InlineStyle.Superscript))
            {
                run.BaselineAlignment = BaselineAlignment.Superscript;
                run.FontSize = Math.Max(10, _settings.FontSize * 0.72);
            }
            if (source.Style.HasFlag(InlineStyle.Subscript))
            {
                run.BaselineAlignment = BaselineAlignment.Subscript;
                run.FontSize = Math.Max(10, _settings.FontSize * 0.72);
            }
            var decorations = new TextDecorationCollection();
            if (source.Style.HasFlag(InlineStyle.Underline)) decorations.Add(TextDecorations.Underline[0]);
            if (source.Style.HasFlag(InlineStyle.Strikethrough)) decorations.Add(TextDecorations.Strikethrough[0]);
            if (decorations.Count > 0) run.TextDecorations = decorations;
            if (!string.IsNullOrWhiteSpace(source.LinkTarget))
            {
                run.Foreground = (Brush)FindResource("MelloAccentDarkBrush");
                run.ToolTip = source.LinkTarget;
            }
            paragraph.Inlines.Add(run);
        }
    }

    private BlockUIContainer CreateImageBlock(Fb2Book book, string imageId, string? alt, bool isCover)
    {
        var image = CreateImageElement(book, imageId, alt, isInline: false);
        image.MaxWidth = isCover ? 420 : 540;
        image.MaxHeight = isCover ? 580 : 680;
        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(image);
        if (!string.IsNullOrWhiteSpace(alt))
        {
            panel.Children.Add(new TextBlock
            {
                Text = alt,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic,
                Foreground = (Brush)FindResource("MelloLabelTextBrush"),
                Margin = new Thickness(8, 7, 8, 0),
            });
        }
        return new BlockUIContainer(panel)
        {
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, isCover ? 28 : 12, 0, isCover ? 26 : 16),
        };
    }

    private FrameworkElement CreateImageElement(Fb2Book book, string imageId, string? alt, bool isInline)
    {
        if (!book.Images.TryGetValue(imageId.TrimStart('#'), out var imageResource))
        {
            return new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(alt) ? $"[Иллюстрация {imageId}]" : $"[{alt}]",
                FontStyle = FontStyles.Italic,
                Foreground = (Brush)FindResource("MelloLabelTextBrush"),
            };
        }
        try
        {
            using var stream = new MemoryStream(imageResource.Data, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                MaxWidth = isInline ? 180 : 540,
                MaxHeight = isInline ? 150 : 680,
                ToolTip = alt,
            };
        }
        catch (Exception exception) when (exception is NotSupportedException or IOException or InvalidOperationException)
        {
            return new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(alt) ? $"[Не удалось показать {imageId}]" : $"[{alt}]",
                FontStyle = FontStyles.Italic,
                Foreground = (Brush)FindResource("MelloLabelTextBrush"),
            };
        }
    }

    // Строит визуальную таблицу из книжной разметки. Текст каждой ячейки нужно передать в общий путь
    // разбора форматированных элементов.
    private System.Windows.Documents.Table CreateTableBlock(Fb2Book book, BookTable source)
    {
        var table = new System.Windows.Documents.Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 10, 0, 16),
        };
        var maximumColumns = source.Rows.Count == 0 ? 0 : source.Rows.Max(row => row.Cells.Sum(cell => cell.ColumnSpan));
        for (var index = 0; index < maximumColumns; index++) table.Columns.Add(new TableColumn());
        var group = new TableRowGroup();
        foreach (var sourceRow in source.Rows)
        {
            var row = new TableRow();
            foreach (var sourceCell in sourceRow.Cells)
            {
                var paragraph = new Paragraph { Margin = new Thickness(0),Tag=sourceCell.Ids };
                AddFormattedInlines(book, paragraph, sourceCell.Inlines);
                paragraph.TextAlignment = sourceCell.Alignment?.ToLowerInvariant() switch
                {
                    "center" => TextAlignment.Center,
                    "right" => TextAlignment.Right,
                    "justify" => TextAlignment.Justify,
                    _ => TextAlignment.Left,
                };
                var cell = new TableCell(paragraph)
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(180, 164, 148)),
                    BorderThickness = new Thickness(0.6),
                    Padding = new Thickness(7, 5, 7, 5),
                    ColumnSpan = sourceCell.ColumnSpan,
                    RowSpan = sourceCell.RowSpan,
                    Background = sourceCell.IsHeader
                        ? new SolidColorBrush(Color.FromRgb(237, 226, 212))
                        : Brushes.Transparent,
                    FontWeight = sourceCell.IsHeader ? FontWeights.SemiBold : FontWeights.Normal,
                };
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        return table;
    }

    private void ApplyParagraphTypography(Paragraph paragraph, BookParagraph source)
    {
        paragraph.ClearValue(TextElement.FontFamilyProperty);
        paragraph.ClearValue(TextElement.FontSizeProperty);
        paragraph.ClearValue(TextElement.FontWeightProperty);
        paragraph.ClearValue(TextElement.FontStyleProperty);
        paragraph.ClearValue(TextElement.ForegroundProperty);
        paragraph.KeepWithNext = false;
        if (source.Kind == ParagraphKind.Empty)
        {
            paragraph.FontSize = 4;
            paragraph.Margin = new Thickness(0, 2, 0, 2);
            return;
        }

        var hanging = _settings.HangingPunctuation
                      && (source.Text.StartsWith('—') || source.Text.StartsWith('«') || source.Text.StartsWith('“'));
        paragraph.TextAlignment = _settings.Justify ? TextAlignment.Justify : TextAlignment.Left;
        paragraph.Margin = new Thickness(hanging ? 7 : 0, 0, 0, _settings.ParagraphSpacing);
        paragraph.TextIndent = hanging ? -7 : 0;
        paragraph.LineHeight = _settings.FontSize * _settings.LineHeightMultiplier;
        paragraph.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        paragraph.MinOrphanLines = _settings.KeepWidowLines ? 2 : 1;
        paragraph.MinWidowLines = _settings.KeepWidowLines ? 2 : 1;

        switch (source.Kind)
        {
            case ParagraphKind.Subtitle:
                paragraph.TextAlignment = TextAlignment.Center;
                paragraph.FontFamily = new FontFamily("Georgia");
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.FontSize = _settings.FontSize * 1.1;
                paragraph.Margin = new Thickness(0, 16, 0, 16);
                paragraph.KeepWithNext = true;
                break;
            case ParagraphKind.Epigraph:
            case ParagraphKind.Cite:
                paragraph.Margin = new Thickness(36, 8, 8, 16);
                paragraph.FontStyle = FontStyles.Italic;
                paragraph.Foreground = (Brush)FindResource("MelloLabelTextBrush");
                paragraph.TextAlignment = TextAlignment.Left;
                break;
            case ParagraphKind.Poem:
                paragraph.Margin = new Thickness(30, 0, 12, 5);
                paragraph.FontFamily = new FontFamily("Georgia");
                paragraph.TextAlignment = TextAlignment.Left;
                break;
            case ParagraphKind.TextAuthor:
                paragraph.Margin = new Thickness(48, 0, 12, 16);
                paragraph.TextAlignment = TextAlignment.Right;
                paragraph.FontStyle = FontStyles.Italic;
                paragraph.KeepWithNext = true;
                break;
            case ParagraphKind.Date:
                paragraph.TextAlignment = TextAlignment.Center;
                paragraph.Foreground = (Brush)FindResource("MelloLabelTextBrush");
                paragraph.Margin = new Thickness(0, 5, 0, 14);
                break;
            case ParagraphKind.Annotation:
                paragraph.Margin = new Thickness(24, 7, 24, 13);
                paragraph.FontStyle = FontStyles.Italic;
                paragraph.Foreground = (Brush)FindResource("MelloLabelTextBrush");
                break;
        }
    }

    private void Typography_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.FontFamily = GetItemValue(FontFamilyCombo.SelectedItem) ?? "Georgia";
        if (double.TryParse(GetItemValue(FontSizeCombo.SelectedItem), NumberStyles.Float, CultureInfo.InvariantCulture, out var fontSize)) _settings.FontSize = fontSize;
        if (double.TryParse((LineHeightCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lineHeight)) _settings.LineHeightMultiplier = lineHeight;
        if (double.TryParse((ParagraphSpacingCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var spacing)) _settings.ParagraphSpacing = spacing;
        ApplyTypography(_left);
        ApplyTypography(_right);
        SaveState();
    }

    private void ApplyTypography(PaneState pane)
    {
        if (pane.Viewer.Document is not FlowDocument document) return;
        var anchor = GetCurrentPagePosition(pane)?.Paragraph;
        document.FontFamily = new FontFamily(_settings.FontFamily);
        document.FontSize = _settings.FontSize;
        document.LineHeight = _settings.FontSize * _settings.LineHeightMultiplier;
        document.IsHyphenationEnabled = _settings.Hyphenation;
        if (pane.BookTitleParagraph?.Inlines.FirstInline is Run titleRun) titleRun.FontSize = _settings.FontSize * 1.75;
        if (pane.AuthorParagraph is not null) pane.AuthorParagraph.FontSize = _settings.FontSize;
        foreach (var (heading, chapter) in pane.ChapterHeadings)
            if (heading.Inlines.FirstInline is Run run) run.FontSize = _settings.FontSize * (chapter.Level == 0 ? 1.45 : 1.25);
        ClearTraceHighlights();
        foreach (var (paragraph, source) in pane.BodyParagraphs) ApplyParagraphTypography(paragraph, source);
        if (pane.Side == ReaderSide.Right) ApplyThesisTypography();
        Dispatcher.BeginInvoke(() =>
        {
            anchor?.BringIntoView();
            synchronizedPages.Remove(pane.Side);QueueSynchronization(pane);
            UpdatePaneStatus(pane);
        });
    }

    // Положение читается у активной панели. В двухпанельном режиме номера страниц оригинала и тезисов
    // могут различаться.
    private static TextPointer? GetCurrentPagePosition(PaneState pane)
    {
        if (pane.Viewer.Document is not IDocumentPaginatorSource source) return null;
        var pageIndex = Math.Max(0, pane.Viewer.MasterPageNumber - 1);
        if (pageIndex >= source.DocumentPaginator.PageCount || source.DocumentPaginator is not DynamicDocumentPaginator paginator) return null;
        return paginator.GetPagePosition(paginator.GetPage(pageIndex)) as TextPointer;
    }

    private void Reader_PageViewsChanged(object sender, EventArgs e)
    {
        if (sender == LeftReader) UpdatePaneStatus(_left);
        else if (sender == RightReader) UpdatePaneStatus(_right);
    }

    private void UpdatePaneStatus(PaneState pane)
    {
        UpdateClock();
        if (pane.Book is null)
        {
            pane.ProgressStatus.Text = "0,00%";
            pane.PageStatus.Text = "— / —";
            pane.ChapterStatus.Text = pane.Side == ReaderSide.Left ? "Левая книга не открыта" : "Правая книга не открыта";
            pane.ReadProgressColumn.Width = new GridLength(0, GridUnitType.Star);
            pane.UnreadProgressColumn.Width = new GridLength(1, GridUnitType.Star);
            return;
        }

        var current = Math.Max(1, pane.Viewer.MasterPageNumber);
        var total = Math.Max(1, pane.Viewer.PageCount);
        var progress = total <= 1 ? 1d : Math.Clamp((current - 1d) / (total - 1d), 0d, 1d);
        pane.ProgressStatus.Text = progress.ToString("P2", CultureInfo.CurrentCulture);
        pane.PageStatus.Text = $"{current}/{total}";
        pane.ReadProgressColumn.Width = new GridLength(Math.Max(0.0001, progress), GridUnitType.Star);
        pane.UnreadProgressColumn.Width = new GridLength(Math.Max(0.0001, 1d - progress), GridUnitType.Star);
        var official = pane.Book.OfficialChapters;
        if (official.Count == 0)
        {
            pane.ChapterStatus.Text = "—";
        }
        else
        {
            var chapterIndex = Math.Clamp(GetCurrentChapterIndex(pane), 0, official.Count - 1);
            pane.ChapterStatus.Text = $"[{chapterIndex + 1}/{official.Count}] — {official[chapterIndex].Title}";
        }
    }

    private static int GetCurrentChapterIndex(PaneState pane)
    {
        if (pane.Book is null || pane.Book.OfficialChapters.Count == 0) return 0;
        var position = GetCurrentPagePosition(pane);
        if (position is null) return 0;
        var headings = pane.ChapterHeadings.Where(item => item.Chapter.IsOfficialChapter).ToList();
        var result = 0;
        for (var index = 0; index < headings.Count; index++)
        {
            if (headings[index].Paragraph.ContentStart.CompareTo(position) > 0) break;
            result = index;
        }
        return result;
    }

    private void UpdateClock()
    {
        var time = DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
        LeftClockStatus.Text = time;
        RightClockStatus.Text = time;
    }

    private void RefreshContents()
    {
        ContentsList.ItemsSource = ActivePane.Book?.OfficialChapters ?? [];
        ContentsBookTitle.Text = ActivePane.Book is null
            ? (_activeSide == ReaderSide.Left ? "Левая книга не открыта" : "Правая книга не открыта")
            : string.IsNullOrWhiteSpace(ActivePane.Book.Author)
                ? ActivePane.Book.Title
                : $"{ActivePane.Book.Title}\n{ActivePane.Book.Author}";
    }

    private void Contents_Click(object sender, RoutedEventArgs e) { RefreshContents(); ShowOnlyFlyout(ContentsFlyout); }
    private void Bookmarks_Click(object sender, RoutedEventArgs e) { RefreshBookmarks(); ShowOnlyFlyout(BookmarksFlyout); }
    private void Search_Click(object sender, RoutedEventArgs e) { ShowOnlyFlyout(SearchFlyout); Dispatcher.BeginInvoke(() => SearchBox.Focus()); }

    private void ContentsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ContentsList.SelectedItem is BookChapter chapter) NavigateToChapter(chapter.Id);
    }

    private void NavigateToChapter(string id)
    {
        if (ActivePane.ChapterBlocks.TryGetValue(id, out var block))
        {
            block.BringIntoView();
            if(block is Paragraph paragraph)SynchronizeParagraph(_activeSide,paragraph);
            CloseFlyouts();
            HideBars();
        }
    }

    private void AddBookmark_Click(object sender, RoutedEventArgs e)
    {
        var pane = ActivePane;
        if (pane.Book is null || string.IsNullOrWhiteSpace(pane.BookPath)) return;
        var page = Math.Max(1, pane.Viewer.MasterPageNumber);
        if (_bookmarks.Any(item => string.Equals(item.BookPath, pane.BookPath, StringComparison.OrdinalIgnoreCase) && item.PageNumber == page)) return;
        _bookmarks.Insert(0, new BookmarkRecord(pane.BookPath, page, $"{pane.Book.Title} · страница {page}", DateTime.Now));
        RefreshBookmarks();
        SaveState();
    }

    // Восстанавливает доступные закладки относительно открытой книги. Переход должен открывать сохранённую
    // позицию нужного документа.
    private void RefreshBookmarks()
    {
        BookmarksList.ItemsSource = string.IsNullOrWhiteSpace(ActivePane.BookPath)
            ? Array.Empty<BookmarkRecord>()
            : _bookmarks.Where(item => string.Equals(item.BookPath, ActivePane.BookPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.PageNumber).ToList();
    }

    private void DeleteBookmark_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is BookmarkRecord bookmark)
        {
            _bookmarks.Remove(bookmark);
            RefreshBookmarks();
            SaveState();
        }
    }

    private void BookmarksList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (BookmarksList.SelectedItem is BookmarkRecord bookmark && ActivePane.Viewer.CanGoToPage(bookmark.PageNumber))
        {
            ActivePane.Viewer.GoToPage(bookmark.PageNumber);
            CloseFlyouts();
            HideBars();
        }
    }

    private void RunSearch_Click(object sender, RoutedEventArgs e) => RunSearch();
    private void SearchBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { RunSearch(); e.Handled = true; } }

    private void RunSearch()
    {
        var query = SearchBox.Text.Trim();
        if (ActivePane.Book is null || query.Length < 2)
        {
            SearchResults.ItemsSource = Array.Empty<SearchHit>();
            SearchStatus.Text = ActivePane.Book is null ? "Сначала откройте книгу" : "Введите не менее двух символов";
            return;
        }

        var hits = new List<SearchHit>();
        foreach (var chapter in ActivePane.Book.Chapters)
        {
            foreach (var paragraph in chapter.Paragraphs)
            {
                var index = paragraph.Text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
                if (index < 0) continue;
                var start = Math.Max(0, index - 48);
                var length = Math.Min(paragraph.Text.Length - start, query.Length + 104);
                var excerpt = paragraph.Text.Substring(start, length);
                if (start > 0) excerpt = "…" + excerpt;
                if (start + length < paragraph.Text.Length) excerpt += "…";
                hits.Add(new SearchHit(chapter.Id, chapter.Title, excerpt));
                if (hits.Count >= 100) break;
            }
            if (hits.Count >= 100) break;
        }
        SearchResults.ItemsSource = hits;
        SearchStatus.Text = hits.Count == 0 ? "Совпадений нет" : $"Найдено: {hits.Count}";
    }

    private void SearchResults_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SearchResults.SelectedItem is SearchHit hit) NavigateToChapter(hit.ChapterId);
    }

    private void Root_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SetActive(e.GetPosition(RootGrid).X < ActualWidth / 2 ? ReaderSide.Left : ReaderSide.Right);
        if (TopBar.Visibility == Visibility.Visible)
        {
            HideBars();
            CloseFlyouts();
        }
        else
        {
            TopBar.Visibility = Visibility.Visible;
            BottomBar.Visibility = Visibility.Visible;
        }
        e.Handled = true;
    }

    private void ShowOnlyFlyout(UIElement flyout)
    {
        ContentsFlyout.Visibility = flyout == ContentsFlyout ? Visibility.Visible : Visibility.Collapsed;
        BookmarksFlyout.Visibility = flyout == BookmarksFlyout ? Visibility.Visible : Visibility.Collapsed;
        SearchFlyout.Visibility = flyout == SearchFlyout ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CloseFlyouts_Click(object sender, RoutedEventArgs e) => CloseFlyouts();
    private void CloseFlyouts() { ContentsFlyout.Visibility = Visibility.Collapsed; BookmarksFlyout.Visibility = Visibility.Collapsed; SearchFlyout.Visibility = Visibility.Collapsed; }
    private void HideBars() { TopBar.Visibility = Visibility.Collapsed; BottomBar.Visibility = Visibility.Collapsed; }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O) { OpenActiveBook(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { TopBar.Visibility = Visibility.Visible; BottomBar.Visibility = Visibility.Visible; Search_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Left || e.Key == Key.PageUp) { if (ActivePane.Viewer.CanGoToPreviousPage) ActivePane.Viewer.PreviousPage(); e.Handled = true; }
        else if (e.Key == Key.Right || e.Key == Key.PageDown || e.Key == Key.Space) { if (ActivePane.Viewer.CanGoToNextPage) ActivePane.Viewer.NextPage(); e.Handled = true; }
        else if (e.Key == Key.Escape) { CloseFlyouts(); HideBars(); e.Handled = true; }
        else if (e.Key == Key.F11) { ToggleFullScreen(); e.Handled = true; }
    }

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _previousWindowStyle = WindowStyle;
            _previousWindowState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = _previousWindowStyle;
            WindowState = _previousWindowState;
        }
        _isFullScreen = !_isFullScreen;
    }
}
