using System.Text.RegularExpressions;

namespace BookForm;

internal static class RetellingSeam
{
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
