using RetellsMello.Fb2Reader.TwoPages;
using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    readonly Button readLiterary = new() { Text = "Результат", AutoSize = true, Enabled = false };
    readonly Button editLiterary = new() { Text = "3. Литературная редактура", AutoSize = true, Enabled = false };
    internal sealed record LiteraryReading(string Rtf, FragmentSemanticReview.Texts Texts, bool CanCheck = true);

    internal static LiteraryReading? ReadLiteraryFragment(string title, string author, string writer, FragmentDrafts.Work work)
    {
        var fragment = FragmentThesisWorkflow.PrepareLiteraryFragment(title,author,writer,work);
        if (fragment == null) return null;
        var passage = fragment.Passage;
        string id = passage.Id;
        string original = fragment.Book.Text;
        string? path = fragment.Paths.Concat(fragment.LegacyPaths).FirstOrDefault(File.Exists);
        bool rejected = path==null;
        path ??= fragment.Paths.Select(p => Path.ChangeExtension(p,"rejected.json")).FirstOrDefault(File.Exists);
        if (path==null) return null;
        string reason = rejected ? "Ответ отклонён по порогу объёма." : "Не удалось восстановить структуру сохранённого ответа.";
        string raw = ResultStore.ReadText(path);
        if (rejected)
        {
            var saved = JsonSerializer.Deserialize<JsonElement>(raw);
            if (saved.ValueKind==JsonValueKind.Object && saved.TryGetProperty("Answer",out var answer))
            {
                if (!saved.TryGetProperty("Id",out var owner) || owner.GetString()!=id) return null;
                raw = answer.GetString() ?? "";
                if(saved.TryGetProperty("Reason",out var message)) reason=message.GetString() ?? reason;
            }
        }
        NonfictionLiteraryPass.Reply? reply;
        try { reply=RetellingProtocol.Parse<NonfictionLiteraryPass.Reply>(raw); }
        catch (JsonException) { reply=null; }
        var arranged = ReaderThesisLayout.Blocks(passage).ToArray();
        string before = string.Join("\n\n", arranged.Select(x => x.Block.Text));
        if (reply?.Blocks==null || reply.Blocks.Any(b=>b==null || string.IsNullOrWhiteSpace(b.Id) || string.IsNullOrWhiteSpace(b.Text)) ||
            reply.Blocks.Length!=arranged.Length || !reply.Blocks.Select(b=>b.Id).ToHashSet().SetEquals(arranged.Select(x=>x.Block.Id)))
            return new(NonfictionReaderForm.FormatBlocks([("", "context",reason+"\n\n"+raw)]),new(original,before,raw),false);
        var text = reply.Blocks.ToDictionary(b => b.Id,b => b.Text);
        var byId = arranged.ToDictionary(x => x.Block.Id);
        var published = reply.Order is { } order && order.Length == byId.Count && byId.Keys.ToHashSet().SetEquals(order)
            ? order.Select(id => byId[id]) : arranged;
        var blocks = published.Select(x => (x.Group,Role:x.Block.DetailRole ?? x.Block.Kind,Text:text[x.Block.Id])).ToArray();
        var displayed = rejected ? blocks.Prepend(("", "context", reason)).ToArray() : blocks;
        return new(NonfictionReaderForm.FormatBlocks(displayed),new(original,before,string.Join("\n\n",blocks.Select(x => x.Text))));
    }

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
