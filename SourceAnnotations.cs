using System.Text.RegularExpressions;

namespace BookForm;

// Source references belong in structured metadata, not in reader-facing prose.
// Strip only a terminal bracket group consisting entirely of exact, declared IDs.
// Never remove prose, unknown references, quotations, or ordinary parentheticals.
internal static class SourceAnnotations
{
    internal static string Clean(string text,IEnumerable<string> sources)
    {
        var known=sources.Where(s=>s.Contains(':')&&!s.Any(char.IsWhiteSpace)).ToHashSet(StringComparer.Ordinal);
        if(known.Count==0)return text;
        while(true){
            var match=Regex.Match(text,@"\s*(?:\((?<ids>[^()\r\n]+)\)|\[(?<ids>[^\[\]\r\n]+)\])\s*$");
            if(!match.Success)return text;
            var ids=match.Groups["ids"].Value.Split([',',';'],StringSplitOptions.TrimEntries);
            if(ids.Length==0||ids.Any(id=>!known.Contains(id)))return text;
            text=text[..match.Index].TrimEnd();
        }
    }
}
