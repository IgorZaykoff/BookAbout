// Согласует удаление из библиотеки с текущим выбором в интерфейсе. После удаления открытой книги
// сбрасывает связанные с ней контролы.

namespace BookForm;

public partial class BookSettingsForm
{
    void SetLibraryChanging(bool value)
    {
        changingLibrary=value;workPage.Enabled=!value;libraryBooks.Enabled=libraryVariants.Enabled=librarySearch.Enabled=!value;
        libraryRefresh.Enabled=!value&&!refreshingLibrary;ShowLibraryDetails();
    }
    async Task DeleteLibraryVariantAsync()
    {
        if(LibraryBusy||SelectedLibraryVariant is not {} variant)return;
        string title=SelectedLibraryBook?.Title??"Книга";
        string question=$"Удалить выбранный вариант книги «{title}»?\n\n{LibraryCatalog.MethodLabel(variant.Method)} · {LibraryCatalog.ModeLabel(variant)}\nСохранён {variant.UpdatedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} · {variant.Characters:N0} знаков\n\nДругие варианты останутся доступны.";
        if(MessageBox.Show(this,question,"Удалить вариант",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        await ChangeLibraryAsync(()=>LibraryCatalog.DeleteVariant(ResultStore.DefaultRoot,variant.Id),()=>{
            if(LoadedBook!=null&&ResultStore.BookId(LoadedBook)==variant.BookId){RestoreRetelling();RestoreWorkflow();}
        },"Вариант удалён.");
    }
    async Task DeleteLibraryBookAsync()
    {
        if(LibraryBusy||SelectedLibraryBook is not {} book)return;
        int count=libraryIndex.Variants.Count(v=>v.BookId==book.Id);
        if(MessageBox.Show(this,$"Удалить книгу «{book.Title}» и все её варианты ({count})?\n\nИз библиотеки будут удалены сохранённая книга, результаты и промежуточные данные. Исходный файл книги на диске останется.","Удалить книгу со всеми вариантами",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        await ChangeLibraryAsync(()=>LibraryCatalog.DeleteBook(ResultStore.DefaultRoot,book),()=>{
            foreach(var viewer in OwnedForms.Where(f=>f.Tag is string id&&id==book.Id).ToArray())viewer.Close();
            foreach(var viewer in readerWindows.Where(w=>w.Tag is string id&&id==book.Id).ToArray())viewer.Close();
            if(LoadedBook!=null&&ResultStore.BookId(LoadedBook)==book.Id)ClearDeletedLibraryBook();
        },"Книга и все её варианты удалены.");
    }
    async Task ChangeLibraryAsync(Action remove,Action updateView,string success)
    {
        SetLibraryChanging(true);libraryStatus.Text="Удаляю выбранные данные…";string? error=null;
        try{await Task.Run(remove);if(!IsDisposed)updateView();}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException){error="Не удалось завершить удаление: "+AppLog.Redact(e.Message);}
        finally{if(!IsDisposed)SetLibraryChanging(false);}
        if(IsDisposed)return;await RefreshLibraryAsync();libraryStatus.Text=error??success;
    }
    internal void ClearDeletedLibraryBook()
    {
        LoadedBook=null;BookPath="";bookLunaStatus.Visible=false;fictionCost.Text="";ResetKinshipView();resultsFolder=null;openResults.Enabled=false;
        loadingEdition = true;
        try
        {
            preparationText.Clear();
            editionPath = null;
            fragmentSession = null;
            dirtyEdition = false;
            ResetBoundaries();
        }
        finally { loadingEdition = false; }
        chunkGrid.Rows.Clear();chunkPreview.Clear();textIndex=null;logicalIndex=null;paragraphChunks=[];sentenceChunks=[];
        paragraphPages.Reset(0,_=>[]);sentencePages.Reset(0,_=>[]);blockPages.Reset(0,_=>[]);
        paragraphsTab.Text="Абзацы";sentencesTab.Text="Предложения";blocksTab.Text="Блоки";readingLocation.Text="";
        bookStatus.Text="Книга не выбрана.";chunkStatus.Text=ChunkIdle;RestoreWorkflow();if(persistSession)SaveSettings();
    }
}
