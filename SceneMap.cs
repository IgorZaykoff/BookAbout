// Готовит карту сцен по последовательным участкам исходника. В дальнейшем номера сцен служат общим
// адресом для плана, написания и проверки.

using System.Text.RegularExpressions;
using System.Text.Json;

namespace BookForm;

internal sealed record Scene(int Id, IndexedSentence[] Lines, string Chapter, bool Heading)
{
    public int Start => Lines[0].Start;
    public int End => Lines[^1].End;
}
internal sealed record SceneNote(int Id, string Event, string[] Actors, string Thread, string Consequence, int Weight)
{
    public string[] EventIds {get;init;}=[];
    public int CauseId {get;init;}
    public int SetupId {get;init;}
    public string? Perspective { get; init; }
    public string[] Aliases {get;init;}=[];
}
internal sealed record SceneLink(int From, int To, string Kind, string Label);
internal sealed record SceneMap(SceneNote[] Scenes, SceneLink[] Links);

internal static partial class SceneMapping
{
    internal static Scene[] Split(BookTextIndex index)
    {
        var scenes = new List<Scene>();
        var lines = new List<IndexedSentence>();
        string chapter = "";
        void Flush(bool heading = false)
        {
            if (lines.Count == 0) return;
            scenes.Add(new(scenes.Count + 1, lines.ToArray(), chapter, heading));
            lines.Clear();
        }
        foreach (var p in index.Paragraphs)
        {
            if (p.Heading || p.Chapter != chapter || lines.Count > 0 && p.End - lines[0].Start > 2200) Flush();
            chapter = p.Chapter;
            foreach (int n in p.SentenceNumbers)
            {
                var line = index.Sentences[n - 1];
                if (lines.Count > 0 && line.End - lines[0].Start > 2500) Flush();
                lines.Add(line);
            }
            if (p.Heading) Flush(true);
        }
        Flush();
        return scenes.ToArray();
    }

    internal static Scene[][] Pack(Scene[] scenes, int limit)
    {
        var batches = new List<Scene[]>();
        var current = new List<Scene>();
        foreach (var scene in scenes)
        {
            if (current.Count > 0 && (current[0].Chapter != scene.Chapter || scene.End-current[0].Start > limit))
            {
                batches.Add(current.ToArray());
                current.Clear();
            }
            current.Add(scene);
        }
        if (current.Count > 0) batches.Add(current.ToArray());
        return batches.ToArray();
    }

    // Old cards are scoped to this book. Verify every quoted line before admitting a card.
    internal static Dictionary<int, SceneNote> Import(string bookFolder, string text, Scene[] scenes, CancellationToken token)
    {
        var chunks = Path.Combine(bookFolder, "chunks");
        var result = new Dictionary<int, SceneNote>();
        if (!Directory.Exists(chunks)) return result;
        var starts = scenes.Select(s => s.Start).ToArray();
        var contributions = new Dictionary<int, List<RetellingCard>>();
        var seen = new HashSet<(int,int)>();
        foreach (var chunk in Directory.EnumerateDirectories(chunks))
        foreach (var method in new[]{"retelling-significance","retelling"})
        {
            string directory = Path.Combine(chunk, method);
            if (!Directory.Exists(directory)) continue;
            foreach (var run in Directory.EnumerateDirectories(directory).OrderDescending())
            {
                var preparation = Path.Combine(run,"preparation");
                if (!Directory.Exists(preparation)) continue;
                foreach (var file in Directory.EnumerateFiles(preparation,"*.json"))
                {
                    token.ThrowIfCancellationRequested();
                    RetellingCard card;
                    try { card = ResultStore.Read<RetellingCard>(file); }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException) { continue; }
                    if (card.Work?.Lines is not {Length:>0} lines || string.IsNullOrWhiteSpace(card.Synopsis)) continue;
                    var range = (lines[0].Start,lines[^1].End);
                    if (seen.Contains(range) || lines.Any(l => l.Start<0 || l.End>text.Length || l.End<=l.Start ||
                        !text.AsSpan(l.Start,l.End-l.Start).Trim().SequenceEqual(l.Text.AsSpan().Trim()))) continue;
                    seen.Add(range);
                    int pos = Array.BinarySearch(starts,range.Start);
                    if (pos < 0) pos = Math.Max(0,~pos-1);
                    // Keep only source-grounded facts. Split cards may cross a scene boundary.
                    for (;pos<scenes.Length && scenes[pos].Start<range.End;pos++)
                    {
                        var scene=scenes[pos];
                        var facts=(card.Facts??[]).Where(f=>f.Evidence is {Length:>0} evidence && evidence.All(n=>n>=scene.Lines[0].Number && n<=scene.Lines[^1].Number)).ToArray();
                        if (facts.Length==0 && !(scene.Start<=range.Start && range.End<=scene.End)) continue;
                        if (!contributions.TryGetValue(scene.Id,out var list)) contributions[scene.Id]=list=[];
                        list.Add(card with { Synopsis=facts.Length>0?string.Join(" ", facts.Select(f=>f.Text)):card.Synopsis, Facts=facts });
                    }
                }
            }
        }
        foreach(var scene in scenes.Where(s=>contributions.ContainsKey(s.Id)))
        {
            var cards=contributions[scene.Id];
            string summary=string.Join(" ",cards.Select(c=>c.Synopsis));
            var names=Names().Matches(summary).Select(m=>m.Value).GroupBy(x=>x).OrderByDescending(g=>g.Count()).Select(g=>g.Key).Take(3).ToArray();
            var facts=cards.SelectMany(c=>c.Facts).ToArray();
            var events=facts.SelectMany(f=>f.Events??[]).Distinct().ToArray();
            int weight=facts.Any(f=>f.Level==25 && f.Kind is "plot" or "motive")?5:facts.Any(f=>f.Level<=50)?3:1;
            string consequence=facts.FirstOrDefault(f=>f.Kind is "outcome" or "consequence")?.Text??"";
            result[scene.Id]=new(scene.Id,summary[..Math.Min(700,summary.Length)],names,"",consequence,weight){EventIds=events};
        }
        return result;
    }

    [GeneratedRegex(@"(?<=\p{Ll}[ ,])\p{Lu}\p{Ll}{2,}")]
    private static partial Regex Names();

    internal static SceneMap Graph(SceneNote[] notes)
    {
        var links = new List<SceneLink>();
        var previous = new Dictionary<(string,string),int>();
        var known=new HashSet<int>();
        var aliases=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var note in notes)
        {
            foreach(string alias in note.Aliases??[])
            {
                string[] pair=alias.Split('=',2,StringSplitOptions.TrimEntries);
                if(pair.Length==2 && pair.All(n=>n.Length>0) && (note.Actors.Contains(pair[1],StringComparer.OrdinalIgnoreCase) || note.Actors.Contains(pair[0],StringComparer.OrdinalIgnoreCase)))
                    aliases.TryAdd(pair[0],pair[1]);
            }
            if(known.Contains(note.CauseId))links.Add(new(note.CauseId,note.Id,"причина","Причина события"));
            if(known.Contains(note.SetupId))links.Add(new(note.SetupId,note.Id,"завязка","Ранняя деталь получает продолжение"));
            known.Add(note.Id);
            void Link(string kind,string label)
            {
                if (string.IsNullOrWhiteSpace(label)) return;
                var key=(kind,label.Trim().ToUpperInvariant());
                if(previous.TryGetValue(key,out int from)) links.Add(new(from,note.Id,kind,label));
                previous[key]=note.Id;
            }
            foreach(var name in note.Actors.Where(n=>!string.IsNullOrWhiteSpace(n)).Select(n=>aliases.GetValueOrDefault(n,n)).Distinct(StringComparer.OrdinalIgnoreCase)) Link("герой",name);
            Link("сюжетная линия",note.Thread);
            foreach(string id in note.EventIds) Link("упоминание события",id);
        }
        return new(notes,links.ToArray());
    }
}
