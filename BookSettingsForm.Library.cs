// Заполняет полку книг и список версий переработки. Открытие оригинала и экспорт выбранного результата
// используют разные записи каталога.

using System.Diagnostics;
namespace BookForm;

public partial class BookSettingsForm
{
    readonly TabControl mainTabs=new(){Dock=DockStyle.Fill};
    readonly TabPage workPage=new("Художественный пересказ"),libraryPage=new("Библиотека");
    readonly DataGridView libraryBooks=IndexGrid(),libraryVariants=IndexGrid();
    readonly TextBox librarySearch=new(){Width=320,PlaceholderText="Название или автор"};
    readonly TextBox libraryStageDetails=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,BorderStyle=BorderStyle.FixedSingle,BackColor=Color.FromArgb(250,249,245)};
    readonly RichTextBox libraryAboutText=new(){Dock=DockStyle.Fill,ReadOnly=true,Font=new Font("Georgia",12),BackColor=Color.FromArgb(255,253,247),BorderStyle=BorderStyle.FixedSingle,DetectUrls=false};
    readonly Label libraryAboutStatus=new(){Dock=DockStyle.Top,Height=44,AutoEllipsis=true,ForeColor=Color.FromArgb(60,80,105)};
    string? libraryAboutKey="";int libraryAboutRead;
    Task libraryAboutLoading=Task.CompletedTask;
    readonly Label libraryStatus=new(){Dock=DockStyle.Fill,AutoEllipsis=true,Text="Выберите книгу — ниже появятся её сохранённые варианты."};
    readonly Button libraryRefresh=new(){Text="Обновить",AutoSize=true},libraryOpenBook=new(){Text="Открыть книгу",AutoSize=true},libraryOpenText=new(){Text="Открыть текст",AutoSize=true},libraryOpenFolder=new(){Text="Папка варианта",AutoSize=true};
    readonly Button libraryDeleteVariant=new(){Text="Удалить вариант",AutoSize=true},libraryDeleteBook=new(){Text="Удалить книгу со всеми вариантами",AutoSize=true};
    readonly Button libraryExportBook = new() {
        Text = "Экспорт книги…", AutoSize = true, FlatStyle = FlatStyle.Flat,
        BackColor = Color.FromArgb(25, 92, 153), ForeColor = Color.White, UseVisualStyleBackColor = false
    };
    readonly HashSet<string> exportSelection = new(StringComparer.Ordinal);
    const string ExportColumn = "includeInExport";
    bool changingLibrary;
    bool LibraryBusy=>ThesisWorkspaceBusy||!browse.Enabled||changingLibrary||refreshingLibrary||chunkRunning||kinshipRunning||eventRunning||retellingRunning||refreshing;
    LibraryIndex libraryIndex=new([],[],[]);
    bool refreshingLibrary,updatingLibrary;
    LibraryBook? SelectedLibraryBook=>libraryBooks.CurrentRow?.Tag as LibraryBook;
    LibraryVariant? SelectedLibraryVariant=>libraryVariants.CurrentRow?.Tag as LibraryVariant;

    void InitializeLibrary()
    {
        SuspendLayout();
        var controls=Controls.Cast<Control>().Where(c=>c!=processingStatus).Select(c=>(Control:c,c.Bounds,c.Anchor)).ToArray();
        var before=ClientSize;workPage.BackColor=BackColor;workPage.AutoScroll=true;workPage.AutoScrollMinSize=new(800,820);
        mainTabs.TabPages.AddRange([workPage,libraryPage]);Controls.Add(mainTabs);mainTabs.BringToFront();processingStatus.BringToFront();
        ResumeLayout(true);mainTabs.PerformLayout();workPage.Size=mainTabs.DisplayRectangle.Size;
        workPage.SuspendLayout();
        foreach(var item in controls){item.Control.Anchor=AnchorStyles.Top|AnchorStyles.Left;workPage.Controls.Add(item.Control);var bounds=item.Bounds;
            if(item.Anchor.HasFlag(AnchorStyles.Right)){int dx=workPage.ClientSize.Width-before.Width;if(item.Anchor.HasFlag(AnchorStyles.Left))bounds.Width=Math.Max(1,bounds.Width+dx);else bounds.X+=dx;}
            if(item.Anchor.HasFlag(AnchorStyles.Bottom)){int dy=workPage.ClientSize.Height-before.Height;if(item.Anchor.HasFlag(AnchorStyles.Top))bounds.Height=Math.Max(100,bounds.Height+dy);else bounds.Y+=dy;}
            item.Control.Bounds=bounds;item.Control.Anchor=item.Anchor;}
        workPage.ResumeLayout(true);
        libraryPage.Padding=new(16);libraryPage.BackColor=BackColor;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4};
        layout.RowStyles.Add(new(SizeType.Absolute,56));layout.RowStyles.Add(new(SizeType.Absolute,38));layout.RowStyles.Add(new(SizeType.Percent,100));layout.RowStyles.Add(new(SizeType.Absolute,30));
        layout.Controls.Add(new Label{Text="Библиотека",Font=new Font(Font.FontFamily,20,FontStyle.Bold),Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,0);
        var toolbar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};toolbar.Controls.AddRange([librarySearch,libraryRefresh,libraryOpenBook,libraryDeleteBook]);layout.Controls.Add(toolbar,0,1);
        var split=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Size=new(1400,800),SplitterDistance=260,Panel1MinSize=120,Panel2MinSize=220};
        var booksGroup=new GroupBox{Text="Исходные книги",Dock=DockStyle.Fill,Padding=new(8)};booksGroup.Controls.Add(libraryBooks);split.Panel1.Controls.Add(booksGroup);
        var variantsGroup=new GroupBox{Text="Варианты выбранной книги",Dock=DockStyle.Fill,Padding=new(8)};
        var detail=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3};detail.RowStyles.Add(new(SizeType.Absolute,36));detail.RowStyles.Add(new(SizeType.Percent,100));detail.RowStyles.Add(new(SizeType.Absolute,130));
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};actions.Controls.AddRange([libraryExportBook,libraryOpenText,libraryOpenFolder,libraryDeleteVariant]);detail.Controls.Add(actions,0,0);detail.Controls.Add(libraryVariants,0,1);detail.Controls.Add(libraryStageDetails,0,2);
        variantsGroup.Controls.Add(detail);split.Panel2.Controls.Add(variantsGroup);
        var body=new SplitContainer{Dock=DockStyle.Fill,Size=new(1400,800),SplitterDistance=770,Panel1MinSize=440,Panel2MinSize=280};
        body.Panel1.Controls.Add(split);
        var aboutGroup=new GroupBox{Text="О чём эта книга",Dock=DockStyle.Fill,Padding=new(8)};
        aboutGroup.Controls.Add(libraryAboutText);aboutGroup.Controls.Add(libraryAboutStatus);body.Panel2.Controls.Add(aboutGroup);
        layout.Controls.Add(body,0,2);layout.Controls.Add(libraryStatus,0,3);libraryPage.Controls.Add(layout);
        void Columns(DataGridView grid,params (string Name,string Title,int Weight)[] columns){foreach(var c in columns){int i=grid.Columns.Add(c.Name,c.Title);grid.Columns[i].FillWeight=c.Weight;grid.Columns[i].MinimumWidth=60;}grid.AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.None;grid.RowTemplate.Height=36;}
        Columns(libraryBooks,("title","Книга",220),("author","Автор",160),("length","Знаков",70),("count","Вариантов",60),("source","Исходный файл",290));
        Columns(libraryVariants,("method","Путь обработки",150),("mode","Результат",115),("models","Модели этапов",330),("state","Состояние",105),("length","Знаков",65),("date","Дата и время",140),("cost","Стоимость API, USD",110));
        libraryVariants.ReadOnly = false;
        foreach (DataGridViewColumn column in libraryVariants.Columns) column.ReadOnly = true;
        var exportColumn = new DataGridViewCheckBoxColumn {
            Name = ExportColumn, HeaderText = "В FB2", AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            Width = 58, SortMode = DataGridViewColumnSortMode.NotSortable,
            ToolTipText = "Включить этот вариант в экспорт книги"
        };
        libraryVariants.Columns.Add(exportColumn);
        libraryVariants.CurrentCellDirtyStateChanged += (_, _) => {
            if (libraryVariants.IsCurrentCellDirty && libraryVariants.CurrentCell is DataGridViewCheckBoxCell)
                libraryVariants.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        libraryVariants.CellValueChanged += (_, e) => {
            if (updatingLibrary || e.RowIndex < 0 || e.ColumnIndex != exportColumn.Index) return;
            var row = libraryVariants.Rows[e.RowIndex];
            if (row.Tag is not LibraryVariant variant) return;
            if (row.Cells[e.ColumnIndex].Value is true) exportSelection.Add(variant.Id);
            else exportSelection.Remove(variant.Id);
        };
        libraryExportBook.Click += async (_, _) => await ExportLibraryBookAsync();
        libraryVariants.DefaultCellStyle.WrapMode=DataGridViewTriState.True;libraryVariants.RowTemplate.Height=54;
        mainTabs.SelectedIndexChanged+=async(_,_)=>{if(mainTabs.SelectedTab==libraryPage&&desktop==null)await RefreshLibraryAsync();};
        libraryRefresh.Text="Восстановить индекс";libraryRefresh.Click+=async(_,_)=>await RefreshLibraryAsync(true);librarySearch.TextChanged+=(_,_)=>ShowLibraryBooks();
        libraryBooks.CurrentCellChanged+=(_,_)=>{if(!updatingLibrary)ShowLibraryVariants();};libraryVariants.CurrentCellChanged+=(_,_)=>{if(!updatingLibrary)ShowLibraryDetails();};
        libraryOpenBook.Click+=async(_,_)=>await OpenLibraryBookAsync();libraryBooks.CellDoubleClick+=async(_,e)=>{if(e.RowIndex>=0)await OpenLibraryReaderBookAsync();};
        libraryOpenText.Click+=async(_,_)=>await OpenLibraryTextAsync();libraryVariants.CellDoubleClick+=async(_,e)=>{if(e.RowIndex>=0&&e.ColumnIndex!=exportColumn.Index)await OpenLibraryTextAsync();};
        libraryOpenText.Text="Читать рядом";libraryOpenBook.Text="Обработать книгу";
        FormClosed+=(_,_)=>{foreach(var viewer in readerWindows.ToArray())viewer.Close();};
        libraryOpenFolder.Click+=(_,_)=>{if(SelectedLibraryVariant is {} v)try{
            string fb2=LibraryCatalog.Resolve(ResultStore.DefaultRoot,Path.Combine("books",v.BookId,"reader",v.Id));
            string folder=v.ResultFile.Length>0&&File.Exists(Path.Combine(fb2,"retelling.fb2"))?fb2:LibraryCatalog.Resolve(ResultStore.DefaultRoot,v.RunFolder);
            if(Directory.Exists(folder))Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});else libraryStatus.Text="Папка недоступна; сохранённый текст можно открыть кнопкой «Читать рядом».";
        }catch(Exception e)when(e is IOException or InvalidDataException or System.ComponentModel.Win32Exception){libraryStatus.Text=e.Message;}};
        libraryDeleteVariant.Click+=async(_,_)=>await DeleteLibraryVariantAsync();libraryDeleteBook.Click+=async(_,_)=>await DeleteLibraryBookAsync();
        FormClosing+=(_,e)=>{if(changingLibrary)e.Cancel=true;};
        ShowLibraryDetails();
    }
    // Чтение каталога и публикация списка разделены. При обновлении важны выбранный объект и жизненный
    // цикл открытого окна.
    internal async Task RefreshLibraryAsync(bool rebuild=false)
    {
        if(refreshingLibrary||changingLibrary)return;refreshingLibrary=true;libraryRefresh.Enabled=false;libraryStatus.Text="Читаю сохранённую библиотеку…";
        try{var index=await Task.Run(()=>Fb2Export.ConvertLibrary(ResultStore.DefaultRoot,rebuild?LibraryCatalog.Scan(ResultStore.DefaultRoot,lifetime.Token):LibraryCatalog.LoadIndex(ResultStore.DefaultRoot,lifetime.Token),lifetime.Token),lifetime.Token);if(IsDisposed)return;libraryIndex=index;ShowLibraryBooks();
            libraryStatus.Text=$"Книг: {index.Books.Length}. Сохранённых вариантов: {index.Variants.Length}."+(index.Warnings.Length>0?$" Замечаний при чтении и экспорте: {index.Warnings.Length}. Подробности — при открытии книги.":"");
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or OperationCanceledException){if(!IsDisposed)libraryStatus.Text="Не удалось обновить библиотеку: "+AppLog.Redact(e.Message);}
        finally{refreshingLibrary=false;if(!IsDisposed){libraryRefresh.Enabled=true;ShowLibraryDetails();await libraryAboutLoading;}}
    }
    internal void ShowLibraryBooks()
    {
        if(updatingLibrary)return;string? selected=SelectedLibraryBook?.Id;updatingLibrary=true;
        try{libraryBooks.Rows.Clear();string term=librarySearch.Text.Trim();foreach(var b in libraryIndex.Books.Where(b=>term.Length==0||(b.Title+" "+b.Author).Contains(term,StringComparison.CurrentCultureIgnoreCase))){int i=libraryBooks.Rows.Add(b.Title,b.Author,b.Characters.ToString("N0"),libraryIndex.Variants.Count(v=>v.BookId==b.Id),b.SourcePath);libraryBooks.Rows[i].Tag=b;}
            var row=libraryBooks.Rows.Cast<DataGridViewRow>().FirstOrDefault(r=>(r.Tag as LibraryBook)?.Id==selected);if(row!=null)libraryBooks.CurrentCell=row.Cells[0];
        }finally{updatingLibrary=false;}ShowLibraryVariants();
    }
    // Для выделенной книги отделяет разные варианты результата. Выбор редакции определяет дальнейшее
    // чтение или экспорт.
    void ShowLibraryVariants()
    {
        string? selected=SelectedLibraryVariant?.Id;updatingLibrary=true;
        try{libraryVariants.Rows.Clear();if(SelectedLibraryBook is {} book)foreach(var v in libraryIndex.Variants.Where(v=>v.BookId==book.Id&&(LibraryCatalog.IsThesisAttempt(v)||(v.Status=="Готов"||v.UncheckedResult==true)&&v.ResultFile.Length>0))){
            string models=string.Join("; ",v.Stages.Where(s=>s.Model.Length>0).GroupBy(s=>LibraryCatalog.StageLabel(s)).Select(g=>g.Key+" ("+string.Join(", ",g.Select(s=>s.Title.ToLowerInvariant()))+")"));
            bool exportable = v.Status == "Готов" && v.ResultFile.Length > 0;
            int i=libraryVariants.Rows.Add(v.Mode==QuickAbout.Mode?"Знакомство без графов":LibraryCatalog.MethodLabel(v.Method),LibraryCatalog.ModeLabel(v),models.Length>0?models:"Модели не записаны",v.Status+(v.VolumeNote.Length>0?" · объём согласован":""),v.Characters>0?v.Characters.ToString("N0"):"—",v.UpdatedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"),RetellingAccounting.CostLabel(v.Cost),exportable&&exportSelection.Contains(v.Id));libraryVariants.Rows[i].Tag=v;libraryVariants.Rows[i].Cells["models"].ToolTipText=models;libraryVariants.Rows[i].Cells["cost"].ToolTipText=v.Cost is {} cost?cost.Scope+" Зафиксировано: "+cost.CompletedUtc.ToLocalTime().ToString("g")+(cost.Complete?"":" Есть ответы без полного учёта стоимости."):"Для этого результата стоимость при создании не записывалась.";
            libraryVariants.Rows[i].Cells[ExportColumn].ReadOnly = !exportable;
            if(v.Status=="Готов")libraryVariants.Rows[i].Cells["state"].Style.ForeColor=Color.FromArgb(35,105,65);
        }var row=libraryVariants.Rows.Cast<DataGridViewRow>().FirstOrDefault(r=>(r.Tag as LibraryVariant)?.Id==selected);if(row!=null)libraryVariants.CurrentCell=row.Cells[0];
        }finally{updatingLibrary=false;}ShowLibraryDetails();
    }
    void ShowLibraryDetails()
    {
        bool busy=LibraryBusy;
        libraryExportBook.Enabled = SelectedLibraryBook != null && !busy;
        libraryOpenBook.Enabled=SelectedLibraryBook!=null&&!busy;libraryOpenFolder.Enabled=SelectedLibraryVariant!=null;libraryOpenText.Enabled=SelectedLibraryVariant is {ResultFile.Length:>0};
        libraryOpenFolder.Text=SelectedLibraryVariant is {ResultFile.Length:>0}?"Папка FB2":"Папка варианта";
        libraryDeleteBook.Enabled=SelectedLibraryBook!=null&&!busy;libraryDeleteVariant.Enabled=SelectedLibraryVariant!=null&&!busy;
        libraryStageDetails.Text=SelectedLibraryVariant is {} v?string.Join(Environment.NewLine,
            new[]{v.VolumeNote,v.AttemptParameters,v.AttemptStep}.Where(text=>text.Length>0).Concat(
                v.Stages.Select(s=>s.Title+": "+LibraryCatalog.StageLabel(s)))):"Выберите вариант. Здесь показаны модели каждого этапа; неизвестные модели старых запусков не подставляются автоматически.";
        _=RefreshLibraryAboutAsync();
    }
    internal async Task ExportLibraryBookAsync(string? destination = null)
    {
        if (LibraryBusy || SelectedLibraryBook is not { } book) return;
        libraryVariants.EndEdit();
        var selected = libraryVariants.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Cells[ExportColumn].Value is true).Select(row => (LibraryVariant)row.Tag!).ToArray();
        if (destination == null)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string title = new(book.Title.Take(100).Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            if (title.Length > 0 && char.IsHighSurrogate(title[^1])) title = title[..^1];
            using var dialog = new SaveFileDialog
            {
                Title = "Экспорт книги и отмеченных вариантов",
                Filter = "Оригинал и тезисы (*.thesis)|*.thesis|" + BookConverters.ExportFilter,
                FilterIndex = selected.Length == 1 || selected.Length == 0 && SelectedLibraryVariant is { Status: "Готов", ResultFile.Length: > 0 } ? 1 : 2,
                FileName = "BookAbout — " + title.Trim().TrimEnd('.'),
                AddExtension = true,
                OverwritePrompt = true
            };
            if (Directory.Exists(exportFolder.Text)) dialog.InitialDirectory = exportFolder.Text;
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            destination = dialog.FileName;
        }
        string path = destination;
        bool thesis = ThesisPackage.Matches(path);
        var thesisVariant = selected.Length == 1 ? selected[0] : SelectedLibraryVariant;
        if (thesis && (selected.Length > 1 || thesisVariant is not { Status: "Готов", ResultFile.Length: > 0 }))
        {
            libraryStatus.Text = "Для тезис-файла отметьте один готовый вариант книги.";
            return;
        }
        if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(book.SourcePath), StringComparison.OrdinalIgnoreCase))
        {
            libraryStatus.Text = "Выберите другое имя для экспорта. Этот файл — исходная книга.";
            return;
        }
        SetLibraryChanging(true);
        libraryStatus.Text = "Экспортирую книгу " + Path.GetExtension(path).TrimStart('.').ToUpperInvariant() + "…";
        try
        {
            await Task.Run(() =>
            {
                if (thesis) ThesisPackage.Export(ResultStore.DefaultRoot, book, thesisVariant!, path, lifetime.Token);
                else BookConverters.ExportBook(ResultStore.DefaultRoot, book, selected, path, lifetime.Token);
            }, lifetime.Token);
            libraryStatus.Text = "Книга экспортирована: " + path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or System.Xml.XmlException or ArgumentException or OperationCanceledException)
        {
            libraryStatus.Text = "Не удалось экспортировать книгу: " + AppLog.Redact(ex.Message);
            AppLog.Write("book.format.export.failed", error: ex);
        }
        finally
        {
            if (!IsDisposed) SetLibraryChanging(false);
        }
    }
    internal Task RefreshLibraryAboutAsync()
    {
        var selected=SelectedLibraryVariant;
        var candidates=libraryIndex.Variants.Where(v=>v.BookId==SelectedLibraryBook?.Id&&v.Mode is "about" or QuickAbout.Mode&&v.ResultFile.Length>0).OrderByDescending(v=>v.UpdatedUtc).ToArray();
        var about=selected is {Mode:"about" or QuickAbout.Mode,ResultFile.Length:>0}&&selected.BookId==SelectedLibraryBook?.Id?selected:
            candidates.FirstOrDefault(v=>v.RunFolder==selected?.RunFolder&&v.Status=="Готов")??
            candidates.FirstOrDefault(v=>v.RunFolder==selected?.RunFolder)??
            candidates.FirstOrDefault(v=>v.Status=="Готов")??candidates.FirstOrDefault();
        string? key=about==null?null:about.Id+"|"+about.SnapshotFile+"|"+about.UpdatedUtc.Ticks;
        if(key==libraryAboutKey)return libraryAboutLoading;
        libraryAboutKey=key;int read=++libraryAboutRead;libraryAboutText.Clear();
        if(about==null){libraryAboutStatus.Text="";return libraryAboutLoading=Task.CompletedTask;}
        libraryAboutStatus.Text="Загружаю сохранённый рассказ…";
        return libraryAboutLoading=LoadLibraryAboutAsync(about,read);
    }
    async Task LoadLibraryAboutAsync(LibraryVariant variant,int read)
    {
        try{
            var result=await Task.Run(()=>LibraryCatalog.OpenResult(ResultStore.DefaultRoot,variant),lifetime.Token);
            if(IsDisposed||read!=libraryAboutRead)return;
            if(result.Mode is not ("about" or QuickAbout.Mode)||result.BookId!=variant.BookId)throw new InvalidDataException("Сохранённый рассказ не соответствует выбранной книге.");
            libraryAboutText.Text=result.Text;libraryAboutText.Select(0,0);libraryAboutText.ScrollToCaret();
            var writer=variant.Stages.FirstOrDefault(s=>s.Key=="writing");
            libraryAboutStatus.Text=LibraryCatalog.MethodLabel(variant.Method)+(writer==null?"":" · "+LibraryCatalog.StageLabel(writer))+" · "+variant.Status+$" · {result.Actual:N0} знаков";
            if(result.Mode==QuickAbout.Mode)libraryAboutStatus.Text=$"Быстрый обзор · {QuickAbout.Volume(result)}"+
                (writer==null?"":" · "+LibraryCatalog.StageLabel(writer));
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException){
            if(IsDisposed||read!=libraryAboutRead)return;
            libraryAboutText.Clear();libraryAboutStatus.Text="Не удалось прочитать рассказ: "+AppLog.Redact(e.Message);
        }
    }
    async Task OpenLibraryBookAsync()
    {
        if(SelectedLibraryBook is not {} b)return;
        if(LibraryBusy){libraryStatus.Text="Дождитесь завершения текущей обработки, прежде чем открывать другую книгу.";return;}
        await LoadBookAsync(LibraryCatalog.Resolve(ResultStore.DefaultRoot,Path.Combine(b.Folder,"book.json")),true);if(!IsDisposed)mainTabs.SelectedTab=preparationPage;
    }
    private readonly List<RetellsMello.Fb2Reader.TwoPages.MainWindow> readerWindows=[];
    private bool openingReader;
    async Task OpenLibraryReaderBookAsync(){
        if(SelectedLibraryBook is not {} book)return;
        var variant=libraryIndex.Variants.Where(v=>v.BookId==book.Id&&v.ResultFile.Length>0&&v.Characters>0).OrderByDescending(v=>v.Status=="Готов").ThenByDescending(v=>v.UpdatedUtc).FirstOrDefault();
        await OpenReaderAsync(book,variant);
    }
    async Task OpenLibraryTextAsync(){
        if(SelectedLibraryVariant is not {ResultFile.Length:>0} variant)return;
        var book=libraryIndex.Books.FirstOrDefault(b=>b.Id==variant.BookId);if(book==null)return;
        await OpenReaderAsync(book,variant);
    }
    internal async Task OpenReaderAsync(LibraryBook book,LibraryVariant? variant,RetellingResult? readerResult=null){
        if(openingReader)return;openingReader=true;libraryStatus.Text="Открываю оригинал и пересказ…";
        RetellsMello.Fb2Reader.TwoPages.MainWindow? view=null;
        try{
            var package=await Task.Run(()=>{
                if(variant==null)return new ReaderPackage(Fb2Export.EnsureOriginal(ResultStore.DefaultRoot,book),"","",[]);
                if(variant.Mode==Nonfiction.Mode && variant.Method != ReaderEditions.Method)readerResult??=LibraryCatalog.OpenResult(ResultStore.DefaultRoot,variant);
                return Fb2Export.Ensure(ResultStore.DefaultRoot,variant,readerResult);
            },lifetime.Token);
            if(IsDisposed||Disposing)return;
            view = CreateReaderWindow(book.Id);
            if(variant==null)view.OpenBookFromPath(RetellsMello.Fb2Reader.TwoPages.ReaderSide.Left,package.OriginalPath,false);
            else if(!view.OpenTracePackage(package.OriginalPath,package.RetellingPath,package.ManifestPath,showError:false)){string error=view.LastOpenError??"Не удалось связать тексты.";view.Close();throw new InvalidDataException(error);}
            if (variant is { Status: "Готов" } reading)
                view.ParagraphAction = (id, compare) => OpenEditionTools(book, reading, compare, id);
            if (variant != null && LibraryCatalog.IsThesisAttempt(variant))
                view.Title = book.Title + " · " + LibraryCatalog.MethodLabel(variant.Method) + " · " +
                    string.Join(" / ", variant.Stages.Select(LibraryCatalog.StageLabel)) + " · " +
                    variant.UpdatedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") +
                    (variant.Status == "Готов" ? "" : " · " + variant.Status);
            if (variant!=null && readerResult?.Nonfiction is {LiteraryPolicy:NonfictionLiteraryPass.Policy} literary)
                EnablePublishedReview(view,variant,literary);
            libraryStatus.Text=package.Warnings.Length>0?string.Join(" ",package.Warnings):variant==null?"Оригинал открыт. Сохранённых пересказов пока нет." :variant.Mode==ThesisEdition.Mode?"Слева — оригинал, справа — тезисы с опорами. Переходы связаны по абзацам.":"Слева — оригинал, справа — пересказ. Перелистывание и переходы синхронизированы по содержанию.";
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or System.Xml.XmlException or OperationCanceledException or InvalidOperationException or System.Windows.Markup.XamlParseException){view?.Close();if(!IsDisposed)libraryStatus.Text="Ридер: "+AppLog.Redact(e.Message);AppLog.Write("reader.open.failed",error:e);}
        finally{openingReader=false;}
    }

    // Пакет открывается как связанная пара документов. Время жизни распакованных ресурсов должно
    // охватывать всё окно чтения.
    internal async Task OpenThesisFileAsync(string path)
    {
        if (openingReader) return;
        openingReader = true;
        ThesisPackage? package = null;
        RetellsMello.Fb2Reader.TwoPages.MainWindow? view = null;
        try
        {
            package = await Task.Run(() => ThesisPackage.Open(ResultStore.DefaultRoot, path, lifetime.Token), lifetime.Token);
            if (IsDisposed || Disposing) return;
            view = CreateReaderWindow(path);
            var files = package.Files;
            if (!view.OpenTracePackage(files.OriginalPath, files.RetellingPath, files.ManifestPath, showError: false))
                throw new InvalidDataException(view.LastOpenError ?? "Не удалось связать тексты.");
            var owned = package;
            view.Closed += (_, _) => owned.Dispose();
            package = null;
            view.Title = Path.GetFileNameWithoutExtension(path) + " · BookAbout";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or OperationCanceledException or System.Windows.Markup.XamlParseException)
        {
            view?.Close();
            if (!IsDisposed && !Disposing && error is not OperationCanceledException)
            {
                string message = "Не удалось открыть тезис-файл. " + AppLog.Redact(error.Message);
                if (desktop != null) desktop.Inform(message);
                else libraryStatus.Text = message;
                AppLog.Write("reader.thesis.open.failed", error: error);
            }
        }
        finally
        {
            package?.Dispose();
            openingReader = false;
        }
    }

    private RetellsMello.Fb2Reader.TwoPages.MainWindow CreateReaderWindow(string tag)
    {
        var view = new RetellsMello.Fb2Reader.TwoPages.MainWindow(persistSession) { Tag = tag };
        new System.Windows.Interop.WindowInteropHelper(view) { Owner = Handle };
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(view);
        var area = Screen.FromControl(this).WorkingArea;
        view.Width = Math.Min(1600, area.Width);
        view.Height = Math.Min(1100, area.Height);
        readerWindows.Add(view);
        view.Closed += (_, _) => readerWindows.Remove(view);
        view.Show();
        return view;
    }
}
