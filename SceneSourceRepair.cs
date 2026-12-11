// Подбирает исходный материал для исправления ссылки сцены. Поиск сравнивает признаки самой сцены с
// текстом доступных фрагментов.

using System.Text.RegularExpressions;

namespace BookForm;

// A reviewer sometimes identifies a real omission but returns the entire original as
// its correction. Reuse a short, locatable original passage only when the finding supports it.
internal static class SceneSourceRepair
{
    internal sealed record Proposal(string Draft,int Position,string Passage,double Score)
    {
        public string Apply() => (Draft[..Position].TrimEnd()+"\n\n"+Passage+"\n\n"+Draft[Position..].TrimStart()).Trim();
    }

    static HashSet<string> Terms(string text) => Regex.Matches(text.ToLowerInvariant().Replace('ё','е'),@"\p{L}{3,}")
        .Select(m=>m.Value[..Math.Min(4,m.Length)]).Where(w=>w is not ("это" or "этот" or "того" or "что" or "как" or "его" or "ему" or "уже" or "для" or "был" or "было" or "они" or "она" or "толь")).ToHashSet();

    internal static Proposal? Find(string draft,string original,string problem,int limit)
    {
        if(limit<45 || !Regex.IsMatch(problem,@"удал|пропу[сщ]|упу[сщ]|опу[сщ]|отсутств|утра[чт]|потер|лиш[её]н|выпал",RegexOptions.IgnoreCase))return null;
        var lines=ReadingEvidence.Sentences(original);
        var quotes=Regex.Matches(problem,"[«“‘'\"]([^»”’'\"]{12,180})[»”’'\"]").Select(m=>m.Groups[1].Value.Trim()).ToArray();
        var cited=lines.Select((s,i)=>(s,i)).Where(x=>quotes.Any(q=>x.s.Contains(q,StringComparison.OrdinalIgnoreCase)
            && draft.Contains(q,StringComparison.OrdinalIgnoreCase))).Select(x=>x.i).ToArray();
        var words=Terms(problem);
        bool dialogue=Regex.IsMatch(problem,"диалог|реплик|разговор|вопрос|ответ",RegexOptions.IgnoreCase);
        var locations=lines.Select(s=>s.Length<12?-1:draft.LastIndexOf(s,StringComparison.Ordinal)).ToArray();
        Proposal? best=null;
        for(int i=0;i<lines.Length;i++)
        {
            if(locations[i]>=0 || ReadingEvidence.Represented(draft,lines[i]))continue;
            string passage="";
            for(int j=i;j<Math.Min(i+3,lines.Length);j++)
            {
                if(locations[j]>=0 || ReadingEvidence.Represented(draft,lines[j]))break;
                bool paragraphBreak=j>i && original.Contains(lines[j-1]+"\n"+lines[j],StringComparison.Ordinal);
                passage+=j==i?lines[j]:(paragraphBreak?"\n":" ")+lines[j];
                if(passage.Length>limit)break;
                var matched=Terms(passage).Intersect(words).ToArray();
                // A cited reply may need the adjacent question or answer for its meaning.
                double adjacency=cited.Any(k=>k==i-1||k==j+1)?1.5:0;
                // Keep a missing question and the following speaker's reply together
                // when the reviewer explicitly identified the neighbouring line of dialogue.
                bool exchange=dialogue && j==i+1 && lines[i].EndsWith('?') &&
                    lines[i][0] is '–' or '—' && lines[j][0] is '–' or '—' && cited.Any(k=>Math.Abs(k-i)<=2);
                if(!exchange && matched.Length<2 && (adjacency==0 || matched.Length==0))continue;
                double score=matched.Length+adjacency+(exchange?6:0);
                if(best!=null && score<=best.Score)continue;
                int next=Array.FindIndex(locations,j+1,loc=>loc>=0);
                int previous=i==0?-1:Array.FindLastIndex(locations,i-1,loc=>loc>=0);
                int position=next>=0?locations[next]:previous<0?-1:locations[previous]+lines[previous].Length;
                if(position<0 || previous>=0 && position<locations[previous]+lines[previous].Length)continue;
                best=new(draft,position,passage,score);
            }
        }
        return best;
    }
}
