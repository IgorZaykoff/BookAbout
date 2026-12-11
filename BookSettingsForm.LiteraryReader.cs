// Открывает смысловую проверку опубликованного фрагмента из ридера. Рабочая редакция подходит для
// сравнения только при совпадении источника и состава её блоков.

using RetellsMello.Fb2Reader.TwoPages;

namespace BookForm;

public partial class BookSettingsForm
{
    readonly Button readLiterary = new() { Text = "Результат", AutoSize = true, Enabled = false };
    readonly Button editLiterary = new() { Text = "3. Литературная редактура", AutoSize = true, Enabled = false };

    static void EnablePublishedReview(MainWindow reader, LibraryVariant variant, NonfictionDocument document)
    {
        var sources = document.Sources.ToDictionary(s=>s.Id);
        var parts = document.SemanticParts?.ToDictionary(p=>p.Id);
        var passages = document.Passages.ToDictionary(p=>p.Id);
        reader.SetSemanticReview(id =>
        {
            var passage = passages[id];
            var part = parts?.GetValueOrDefault(id);
            string label = part==null ? passage.Title : $"Абзацы {part.FirstParagraph}–{part.LastParagraph}";
            SemanticReviewDialog.Show(reader,label,async token =>
            {
                string folder=Path.GetDirectoryName(LibraryCatalog.Resolve(ResultStore.DefaultRoot,variant.ResultFile))!;
                string reviewPath=NonfictionWork.Snapshot(folder,NonfictionWorkStage.Review);
                var reviewed = File.Exists(reviewPath)
                    ? (await Task.Run(()=>LibraryCatalog.ReadResult(reviewPath),token)).Nonfiction : null;
                var revision = reviewed?.SourceHash == document.SourceHash
                    ? reviewed?.Passages.FirstOrDefault(p=>p.Id==id && p.Blocks.Select(b=>b.Id).ToHashSet().SetEquals(passage.Blocks.Select(b=>b.Id))) : null;
                string Show(NonfictionPassage p)=>string.Join("\n\n",ReaderThesisLayout.Blocks(p).Select(x=>x.Block.Text));
                var input = new FragmentSemanticReview.Texts(string.Concat(NonfictionLiteraryPass.SourceRows(passage,sources,part).Select(s=>s.Text)),
                    revision==null?null:Show(revision),Show(passage));
                return await FragmentSemanticReview.Check(input,token);
            });
        });
    }
}
