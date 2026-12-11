// Готовит опубликованный результат к чтению и сверке с оригиналом. Ридер получает ссылки на фрагменты
// вместе с текстом редакции.

using RetellsMello.Fb2Reader.TwoPages;

namespace BookForm;

public partial class BookSettingsForm
{
    private async Task<bool> RunWorkspaceLiterary(CancellationToken batch = default)
    {
        if (ThesisStageBusy(batch) || batch.IsCancellationRequested || dirtyEdition || bookLoading || LoadedBook is not { } book ||
            editionPath == null || fragmentSession?.Writer is not { Length: > 0 } writer ||
            writer != FragmentWriter) return false;
        var workflow = CreateFragmentWorkflow();
        var work = draftWork;
        var limits = FragmentTextLimits.Current;
        string folder = Path.GetDirectoryName(Path.GetDirectoryName(editionPath)!)!;
        string root = ResultStore.DefaultRoot;
        return await RunFragmentAction("Литературная редактура", batch, async (progress, token) =>
        {
            using var guard = ThesisProcessing.Acquire(root);
            return await workflow.Literary(book, folder, writer, work, limits, batch.CanBeCanceled, progress, token);
        });
    }

    private Func<ReaderPackage?>? CaptureLiteraryPackage()
    {
        if (LoadedBook is not { } book || editionPath == null || fragmentSession?.Writer is not { Length: > 0 } writer)
            return null;
        string folder = Path.GetDirectoryName(Path.GetDirectoryName(editionPath)!)!;
        var work = draftWork;
        string edited = preparationText.Text;
        var limits = FragmentTextLimits.Current;
        return () => FragmentThesisWorkflow.BuildLiteraryPackage(folder, book, edited, writer, work, default, limits).Package;
    }

    private async Task OpenLiteraryReader()
    {
        if (LoadedBook is not {} book || editionPath == null || fragmentSession?.Writer is not {Length:>0} writer ||
            draftWork.Length==0 || openingReader || dirtyEdition) return;

        string bookFolder = Path.GetDirectoryName(Path.GetDirectoryName(editionPath)!)!;
        var work = draftWork;
        string edited = preparationText.Text;
        string? selected = work.ElementAtOrDefault(seamGrid.CurrentRow?.Index ?? 0)?.Input.Part.Id;
        openingReader = true;
        MainWindow? window = null;
        try
        {
            var (readings,package) = await Task.Run(() => FragmentThesisWorkflow.BuildLiteraryPackage(bookFolder, book, edited, writer,
                work, lifetime.Token), lifetime.Token);
            if (IsDisposed || Disposing) return;
            if (package == null)
            {
                seamStatus.Text = "Результат появится после приёмки первого литературного фрагмента.";
                return;
            }
            window = new MainWindow(false);
            new System.Windows.Interop.WindowInteropHelper(window){Owner=Handle};
            System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(window);
            var area = Screen.FromControl(this).WorkingArea;
            window.Width = Math.Min(1600,area.Width);
            window.Height = Math.Min(1000,area.Height);
            var reader = window;
            readerWindows.Add(reader);
            reader.Closed += (_,_) => readerWindows.Remove(reader);
            reader.Show();
            if (!reader.OpenTracePackage(package.OriginalPath,package.RetellingPath,package.ManifestPath,showError:false))
                throw new InvalidDataException(reader.LastOpenError ?? "Не удалось связать оригинал и пересказ.");
            var byId = readings.ToDictionary(item => item.Result.Id);
            reader.SetSemanticReview(id =>
            {
                var item = byId[id];
                string Text(NonfictionPassage passage) => string.Join("\n\n",passage.Blocks.Select(block => block.Text));
                var input = new FragmentSemanticReview.Texts(item.Fragment.Book.Text,Text(item.Fragment.Passage),Text(item.Result));
                SemanticReviewDialog.Show(reader,item.Result.Title,token => FragmentSemanticReview.Check(input,token));
            });
            var manifest = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
            if (manifest.Links.FirstOrDefault(link => link.FragmentId == selected) is {} location)
                reader.NavigateToAnchor(ReaderSide.Right,location.ThesisId);
        }
        catch (Exception error)
        {
            window?.Close();
            if (!IsDisposed) seamStatus.Text = "Результат. " + AppLog.Redact(error.Message);
            AppLog.Write("fragment.result.open.failed",error:error);
        }
        finally { openingReader = false; }
    }
}
