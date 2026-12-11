// Подбирает из оригинала предложения в подтверждение утверждения. При выборе отрывка учитывает
// необходимость сохранить условие или предпосылку.

using System.Text.RegularExpressions;

namespace BookForm;

internal static class ReadingEvidence
{
    // A later qualification can reverse an earlier statement even across a paragraph boundary.
    internal static readonly Regex Qualification = new(
        @"^(?:(?:но|и|а)\s+)?(?:в действительности|на самом деле|впрочем|позднее (?:выяснилось|оказалось)|однако (?:позднее|впоследствии))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string[] Sentences(string text) => Regex.Split(text.Trim(),@"(?<=[.!?…])\s+(?=[(«А-ЯЁA-Z–—])|(?<=[.!?…][»”])\s+(?=[(«А-ЯЁA-Z–—])|\r?\n+")
        .Select(s=>s.Trim()).Where(s=>s.Length>0).ToArray();

    internal static string Complete(string text)
    {
        text=text.Trim();
        return text.Length==0 || ".!?…»”".Contains(text[^1]) ? text : text+".";
    }

    internal static string Excerpt(string text,int limit)=>text.Length<=limit?text:
        text[..(limit/2-1)]+"…"+text[^(limit/2)..];

    internal static bool DependsOnPremise(string text)=>Qualification.IsMatch(text.TrimStart(' ','(')) &&
        Regex.IsMatch(text,@"\b(это|этот|эта|этим|такое)\b",RegexOptions.IgnoreCase);

    internal static bool ConditionalAnswer(string text)=>Regex.IsMatch(text.TrimStart(),
        @"^(?:только|лишь)\s+(?:в том случае,\s*)?если\b",RegexOptions.IgnoreCase);

    internal static bool AnswersOriginalQuestion(string answer,string excerpt)
    {
        if(!ConditionalAnswer(answer))return false;
        var at=excerpt.IndexOf(answer.Trim().TrimEnd('.'),StringComparison.OrdinalIgnoreCase);
        return at>0 && excerpt[..at].TrimEnd().EndsWith('?');
    }

    internal static string WithCondition(string claim,string condition)
    {
        claim=claim.Trim();condition=condition.Trim().TrimEnd('.').Trim();
        if(condition.Length==0 || claim.Contains(condition,StringComparison.OrdinalIgnoreCase))return Complete(claim);
        if(Regex.IsMatch(condition,@"^(?:при|без|в случае|несмотря на|с уч[её]том|в контексте|с точки зрения)\s",RegexOptions.IgnoreCase)
            && !claim.EndsWith('?') && !claim.EndsWith('!'))
            return Complete(claim.TrimEnd('.')+" "+char.ToLowerInvariant(condition[0])+condition[1..]);
        return Complete(claim)+" Уточнение: "+Complete(condition);
    }

    internal static bool Represented(string text,string source)
    {
        static HashSet<string> Terms(string value)=>Regex.Matches(value.ToLowerInvariant().Replace('ё','е'),@"[\p{L}\d]{4,}")
            .Select(m=>m.Value[..Math.Min(6,m.Length)]).ToHashSet();
        if(text.Contains(source,StringComparison.OrdinalIgnoreCase))return true;
        var terms=Terms(source);
        // A matching topic does not preserve a negation or the author's degree of certainty.
        string[] markers=[@"\bне\b|\bнет\b", @"\bлишь\b|\bтолько\b", @"скорее всего|возможно|вероятн|предполож|может быть|быть может"];
        return Sentences(text).Any(s=> {
            var present=Terms(s);
            return terms.Count>0 && terms.Count(present.Contains)>=Math.Ceiling(terms.Count*.65)
                && markers.All(m=>!Regex.IsMatch(source,m,RegexOptions.IgnoreCase)||Regex.IsMatch(s,m,RegexOptions.IgnoreCase));
        });
    }

    internal static string[] Anchors(string source,int limit)
    {
        var lines=Sentences(source);
        return lines.Select((text,i)=>(text,i,score:
            (Qualification.IsMatch(text.TrimStart('('))?4:0)+
            (Regex.IsMatch(text,@"\b(кажется|вероятно|возможно|может быть|если бы|быть может|тем не менее|наверное)\b",RegexOptions.IgnoreCase)?2:0)+
            (SourcePreflight.Figures(text).Length>0?1:0)))
            .Where(v=>v.score>0 && v.text.Length<=380).OrderByDescending(v=>v.score).ThenBy(v=>v.i)
            .Take(limit).OrderBy(v=>v.i).Select(v=>v.text).ToArray();
    }

    internal static object Voice(SourceNeighbours.Passage[] passages)
    {
        var samples=passages.Where(p=>p.Text.Length>=80).ToArray();
        if(samples.Length==0)return Array.Empty<string>();
        var positions=new[]{0,samples.Length/2,samples.Length-1}.Distinct();
        return positions.Select(i=>{
            var text=samples[i].Text;
            var lines=text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
            var lengths=Sentences(text).Select(s=>s.Length).Order().ToArray();
            return new {source=samples[i].Id,dialogueShare=Math.Round(lines.Count(s=>s[0] is '–' or '—')/(double)lines.Length,2),
                medianSentenceCharacters=lengths[lengths.Length/2],firstPersonForms=Regex.Matches(text,@"\b(я|мы|мне|мною|нас|нам)\b",RegexOptions.IgnoreCase).Count,
                questions=text.Count(c=>c=='?'),exclamations=text.Count(c=>c=='!')};
        }).ToArray();
    }

    internal static int[] DigestBudgets(double[] densities)
    {
        if(densities.Length==0)return [];
        double mean=densities.Average(),spread=densities.Max(d=>Math.Abs(d-mean));
        if(spread==0)return densities.Select(_=>3600).ToArray();
        var budgets=densities.Select(d=>(int)Math.Clamp(Math.Round(3600+1200*(d-mean)/spread),2400,4800)).ToArray();
        int remainder=3600*budgets.Length-budgets.Sum(),step=Math.Sign(remainder);
        foreach(int i in Enumerable.Range(0,budgets.Length))
        {
            if(remainder==0)break;
            if(budgets[i]+step is <2400 or >4800)continue;
            budgets[i]+=step;remainder-=step;
        }
        return budgets;
    }
}
