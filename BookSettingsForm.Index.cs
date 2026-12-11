namespace BookForm;

public partial class BookSettingsForm
{
    private BookTextIndex? textIndex;
    private int textIndexRead;
    private int?[] paragraphChunks = [], sentenceChunks = [];
    private readonly TabControl indexTabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage chunksTab = new("Чанки"), paragraphsTab = new("Абзацы"), sentencesTab = new("Предложения");
    private readonly DataGridView paragraphGrid = IndexGrid(), sentenceGrid = IndexGrid();
    private PagedIndex paragraphPages = null!, sentencePages = null!;
    private readonly Label readingLocation = new() { Dock = DockStyle.Top, Height = 30, AutoEllipsis = true,
        ForeColor = Color.FromArgb(75, 95, 120) };

    private static DataGridView IndexGrid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
        MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White,
        BorderStyle = BorderStyle.FixedSingle
    };

    private void InitializeTextIndexViews(SplitContainer split)
    {
        chunksTab.Controls.Add(chunkGrid); paragraphsTab.Controls.Add(paragraphGrid); sentencesTab.Controls.Add(sentenceGrid);
        indexTabs.TabPages.AddRange([chunksTab, paragraphsTab, sentencesTab]);
        InitializeBlockView();
        split.Panel1.Controls.Add(indexTabs);
        split.Panel2.Controls.Add(readingLocation);
        void Column(DataGridView grid, string name, string title, int weight)
        {
            grid.Columns.Add(name, title); grid.Columns[name]!.FillWeight = weight;
            grid.Columns[name]!.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        Column(paragraphGrid, "number", "Абзац №", 60); Column(paragraphGrid, "chunk", "Чанк №", 60);
        Column(paragraphGrid, "sentences", "Предложения №", 100); Column(paragraphGrid, "text", "Текст", 230);
        Column(sentenceGrid, "number", "Предл. №", 65); Column(sentenceGrid, "paragraph", "Абзац №", 60);
        Column(sentenceGrid, "chunk", "Чанк №", 60); Column(sentenceGrid, "text", "Текст", 265);
        paragraphGrid.CurrentCellChanged += (_, _) => { if (indexTabs.SelectedTab == paragraphsTab) ShowIndexedSelection(); };
        sentenceGrid.CurrentCellChanged += (_, _) => { if (indexTabs.SelectedTab == sentencesTab) ShowIndexedSelection(); };
        paragraphPages = new(paragraphsTab, paragraphGrid); sentencePages = new(sentencesTab, sentenceGrid);
        indexTabs.SelectedIndexChanged += (_, _) => ShowIndexedSelection();
    }

    private static string Snippet(string text, int start, int end) => text[start..Math.Min(end, start + 160)].Replace('\n', ' ').Trim();
    private static string NumberRange(int[] numbers) => numbers.Length == 0 ? "—" : numbers.Length == 1 ? numbers[0].ToString() : $"{numbers[0]}–{numbers[^1]}";

    private void ResetTextIndexViews(BookDocument book)
    {
        indexTabs.SelectedTab = chunksTab;
        textIndex = TextIndex.For(book);
        paragraphChunks = new int?[textIndex.Paragraphs.Length]; sentenceChunks = new int?[textIndex.Sentences.Length];
        paragraphPages.Reset(textIndex.Paragraphs.Length, i => {
            var p = textIndex.Paragraphs[i]; return [p.Number, (object?)paragraphChunks[i] ?? "—", NumberRange(p.SentenceNumbers), Snippet(book.Text,p.Start,p.End)];
        });
        sentencePages.Reset(textIndex.Sentences.Length, i => {
            var s = textIndex.Sentences[i]; return [s.Number, s.ParagraphNumber, (object?)sentenceChunks[i] ?? "—", Snippet(book.Text,s.Start,s.End)];
        });
        paragraphsTab.Text = $"Абзацы ({textIndex.Paragraphs.Length})";
        sentencesTab.Text = $"Предложения ({textIndex.Sentences.Length})";
        readingLocation.Text = "Сквозная нумерация по всей книге";
        paragraphGrid.Invalidate(); sentenceGrid.Invalidate();
    }

    private async Task<bool> RestoreTextIndexViews(BookDocument book, string bookFolder)
    {
        int read=++textIndexRead,run=processingRun;
        textIndex=null;logicalIndex=null;paragraphChunks=[];sentenceChunks=[];
        paragraphPages.Reset(0,_=>[]);sentencePages.Reset(0,_=>[]);blockPages.Reset(0,_=>[]);
        paragraphsTab.Text="Абзацы";sentencesTab.Text="Предложения";blocksTab.Text="Блоки";readingLocation.Text="";
        var restored=await Task.Run(()=>{
            TextIndex.For(book); // Warm the existing per-book cache before publishing rows.
            try{return (Logical:(LogicalBlockIndex?)LogicalBlocks.Load(bookFolder,book),Error:(Exception?)null);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException){return (Logical:(LogicalBlockIndex?)null,Error:error);}
        },lifetime.Token);
        if(IsDisposed||Disposing||read!=textIndexRead||run!=processingRun||!ReferenceEquals(book,LoadedBook))return false;
        ResetTextIndexViews(book);
        if(restored.Logical!=null)ShowLogicalBlocks(restored.Logical);
        if(restored.Error!=null)throw new InvalidDataException("Не удалось восстановить смысловые блоки: "+restored.Error.Message,restored.Error);
        return true;
    }

    private void LinkChunkInView(TextChunk chunk)
    {
        if (textIndex == null) return;
        var link = TextIndex.Link(textIndex, chunk);
        foreach (int number in link.ParagraphNumbers)
        {
            paragraphChunks[number - 1] = chunk.Number;
            paragraphPages.Update(number - 1, 1, chunk.Number);
        }
        foreach (int number in link.SentenceNumbers)
        {
            sentenceChunks[number - 1] = chunk.Number;
            sentencePages.Update(number - 1, 2, chunk.Number);
        }
    }

    private void ShowIndexedSelection()
    {
        if (LoadedBook == null || textIndex == null) return;
        if (indexTabs.SelectedTab == eventsTab || indexTabs.SelectedTab == retellingTab) return;
        if (indexTabs.SelectedTab == blocksTab) { ShowBlockSelection(); return; }
        if (indexTabs.SelectedTab == kinshipTab) { ShowKinshipEvidence(); return; }
        if (indexTabs.SelectedTab == chunksTab)
        {
            ShowChunk(chunkGrid.SelectedRows.Count > 0 ? chunkGrid.SelectedRows[0].Tag as TextChunk : null); return;
        }
        if (indexTabs.SelectedTab == paragraphsTab && paragraphPages.SelectedIndex is int pIndex)
        {
            var p = textIndex.Paragraphs[pIndex];
            readingLocation.Text = $"Абзац №{p.Number} · Предложения №{NumberRange(p.SentenceNumbers)} · Чанк {paragraphChunks[pIndex]?.ToString() ?? "не создан"}";
            ShowTextRange(p.Start, p.End);
        }
        else if (indexTabs.SelectedTab == sentencesTab && sentencePages.SelectedIndex is int sIndex)
        {
            var s = textIndex.Sentences[sIndex];
            readingLocation.Text = $"Предложение №{s.Number} · Абзац №{s.ParagraphNumber} · В абзаце №{s.NumberInParagraph} · Чанк {sentenceChunks[sIndex]?.ToString() ?? "не создан"}";
            ShowTextRange(s.Start, s.End);
        }
    }

    private void ShowTextRange(int start, int end)
    {
        if (LoadedBook == null) return;
        chunkPreview.Rtf = BookFormatting.ToRtf(LoadedBook, start, end);
        chunkPreview.Select(0, 0); chunkPreview.ScrollToCaret();
    }
}
