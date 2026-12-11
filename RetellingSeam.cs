// Убирает повторы на стыке двух соседних частей. Работа со стыком ограничивает область, в которой
// меняется собранный текст.

using System.Text.RegularExpressions;

namespace BookForm;

internal static class RetellingSeam
{
    internal static string RemoveEcho(string draft,string original)
    {
        var lines=Regex.Split(draft,@"\r?\n");
        var kept=new List<string>();
        string previous="";
        foreach(string line in lines)
        {
            string clean=line.Trim();
            if(clean.Length>=60 && previous.EndsWith(clean,StringComparison.Ordinal))
            {
                int at=original.IndexOf(clean,StringComparison.Ordinal);
                if(at>=0 && original.IndexOf(clean,at+1,StringComparison.Ordinal)<0)continue;
            }
            if(clean.Length>0)previous=clean;
            kept.Add(line);
        }
        string cleanDraft=kept.Count==lines.Length?draft:string.Join("\n",kept).TrimEnd();
        var sentences=ReadingEvidence.Sentences(original).Concat(ReadingEvidence.Sentences(cleanDraft))
            .Where(s=>s.Length>=24 && s.Length<=400 && s.Count(char.IsWhiteSpace)>=3)
            .Distinct().OrderByDescending(s=>s.Length);
        foreach(string sentence in sentences)
        {
            int source=original.IndexOf(sentence,StringComparison.Ordinal);
            if(source<0 || original.IndexOf(sentence,source+1,StringComparison.Ordinal)>=0)continue;
            int at=cleanDraft.IndexOf(sentence,StringComparison.Ordinal);
            while(at>=0 && cleanDraft.IndexOf(sentence,at+sentence.Length,StringComparison.Ordinal)>=0)
            {
                // Remove only an independent quotation or sentence, never an embedded
                // reference in a different utterance. Keep its later, source-backed occurrence.
                int left=at-1;
                while(left>=0 && char.IsWhiteSpace(cleanDraft[left]))left--;
                if(left>=0 && cleanDraft[left] is not ('.' or '!' or '?' or '…' or ':' or '»'))break;
                cleanDraft=cleanDraft.Remove(at,sentence.Length);
                at=cleanDraft.IndexOf(sentence,at,StringComparison.Ordinal);
            }
        }
        return cleanDraft==draft?draft:Regex.Replace(cleanDraft.Trim(),@"[^\S\r\n]{2,}"," ").Trim();
    }
    internal static string TrimDuplicate(string prose, string retained, string original)
    {
        if (prose.Length == 0 || retained.Length == 0) return prose;
        const string boundary = @"(?<=[.!?])\s+";
        string first = Regex.Split(retained.TrimStart(),boundary)[0].TrimEnd();
        string last = Regex.Split(prose.TrimEnd(),boundary)[^1].TrimStart();
        if (first.Length < 50 || !last.Equals(first,StringComparison.Ordinal) ||
            !prose.TrimEnd().EndsWith(first,StringComparison.Ordinal)) return prose;
        int source = original.IndexOf(first,StringComparison.Ordinal);
        if (source < 0 || original.IndexOf(first,source + first.Length,StringComparison.Ordinal) >= 0) return prose;
        string clean = prose.TrimEnd()[..^first.Length].TrimEnd();
        return clean.Length == 0 ? prose : clean;
    }
}
