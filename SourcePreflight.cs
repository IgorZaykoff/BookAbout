// Проверяет, что материал и адреса происхождения пригодны для дальнейшего запроса. Ошибка на этом шаге
// останавливает работу до обращения к модели.

using System.Text.RegularExpressions;
using Evidence = BookForm.ExperimentEntities.Mention;
using Plan = BookForm.ExperimentRetellingPlan.Plan;

namespace BookForm;

// Offsets use the same UTF-16 positions as the reader. The original is authoritative.
internal sealed class SourcePreflight(string original,string? auditPath=null)
{
    internal sealed record Finding(string Item,string Kind,string Detail);
    private readonly List<Finding> findings = [];
    private int inspected, inspectedClaims, repaired;
    private InvalidDataException Reject(string item,string reason)
    {
        findings.Add(new(item,"invalid-source",reason));
        if(auditPath!=null)Save(auditPath);
        return new InvalidDataException(reason);
    }
    private static readonly Regex Quantities = new(
        @"(?<![\p{L}\d])(?<prefix>[$€₽])?\s*(?<n>[−-]?\d+(?:[ \u00a0\u202f]\d{3}(?!\d))*(?:[.,]\d+)?)(?:[ \u00a0\u202f]*(?<unit>%|процент(?:а|ов|ы)?|доллар(?:а|ов|ы)?|рубл(?:ь|я|ей|и)|евро|лет|год(?:а|ов)?|км|кг|мг|см|мм|мл|кВт|°[CС]|[$€₽])(?!\p{L}))?(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static string[] Figures(string text) => Quantities.Matches(text)
        .Select(m => {
            string number=Regex.Replace(m.Groups["n"].Value,@"\s+","").Replace(',','.').Replace('−','-');
            string unit=(m.Groups["prefix"].Value+m.Groups["unit"].Value).ToLowerInvariant();
            if(unit.StartsWith("процент"))unit="%";
            else if(unit.StartsWith("доллар"))unit="$";
            else if(unit.StartsWith("рубл"))unit="₽";
            else if(unit=="евро")unit="€";
            else if(unit=="лет" || unit.StartsWith("год"))unit="год";
            return number+unit;
        }).Distinct().ToArray();
    // Сверяет числовые признаки утверждения с доступной цитатой. Неподтверждённое число выносится в
    // результат проверки до формирования запроса.
    internal static string[] UnconfirmedFigures(string claim,string evidence) =>
        Figures(claim).Except(Figures(evidence),StringComparer.Ordinal).ToArray();

    // Проверяет диапазон в координатах конкретного оригинала при получении текста свидетельства. Случайная
    // подстановка пустой строки здесь скрыла бы ошибку источника.
    internal string Slice(int start,int end,string item)
    {
        inspected++;
        if (start < 0 || end > original.Length || end <= start || original.AsSpan(start,end-start).IsWhiteSpace())
            throw Reject(item,$"Источник «{item}»: пустой или неверный диапазон {start}–{end}. Запрос по нему не отправлен.");
        return original[start..end];
    }

    internal Evidence Resolve(Evidence? cite,int lower,int upper,string item)
    {
        inspected++;
        if (cite == null || string.IsNullOrWhiteSpace(cite.Quote) || lower<0 || upper>original.Length || upper<=lower)
            throw Reject(item,$"Источник «{item}»: нет проверяемой цитаты.");
        if (cite.Start>=lower && cite.End<=upper && cite.End>cite.Start &&
            original.AsSpan(cite.Start,cite.End-cite.Start).SequenceEqual(cite.Quote)) return cite;
        var scope=original.AsSpan(lower,upper-lower);
        int at=scope.IndexOf(cite.Quote,StringComparison.Ordinal);
        if (at<0 || scope[(at+1)..].Contains(cite.Quote,StringComparison.Ordinal))
            throw Reject(item,$"Источник «{item}»: точная цитата отсутствует или встречается несколько раз. Запрос по ней не отправлен.");
        repaired++;
        findings.Add(new(item,"reanchored",$"{cite.Start}–{cite.End} → {lower+at}–{lower+at+cite.Quote.Length}"));
        return new(lower+at,lower+at+cite.Quote.Length,cite.Quote);
    }

    // Проверяет тезис вместе с теми фрагментами, которые названы его основаниями. Обнаруженные
    // несоответствия связываются с проверяемым утверждением.
    internal string[] InspectClaim(string id,string text,string evidence)
    {
        inspectedClaims++;
        var unmatched=UnconfirmedFigures(text,evidence);
        if (unmatched.Length>0) findings.Add(new(id,"quantity","Сверить с оригиналом: "+string.Join(", ",unmatched)));
        return unmatched;
    }

    internal void Save(string file) => ResultStore.Write(file,new {Checked=inspected,Claims=inspectedClaims,Reanchored=repaired,
        InvalidSources=findings.Count(f=>f.Kind=="invalid-source"),QuantityWarnings=findings.Count(f=>f.Kind=="quantity"),Findings=findings});

    internal static Plan PreparePlan(Plan plan,string original,string path)
    {
        var audit=Path.Combine(Path.GetDirectoryName(path)!,"source-preflight.json");
        var check=new SourcePreflight(original,audit);
        var sections=plan.Sections.Select(s=>s with {Groups=s.Groups.Select(g=>g with {Items=g.Items.Select(i=>{
            var sources=i.Evidence.Select(e=>check.Resolve(e,plan.SourceStart,plan.SourceEnd,i.Id)).ToArray();
            if (sources.Length==0) throw check.Reject(i.Id,$"У элемента «{i.Id}» нет источника для генерации.");
            var figures=check.InspectClaim(i.Id,i.Meaning+" "+i.Conditions,string.Join("\n",sources.Select(e=>e.Quote)));
            string reason=i.Reason;
            if(figures.Length>0)
            {
                string notice="Числа без буквального совпадения в цитате: "+string.Join(", ",figures)+".";
                if(!reason.Contains(notice,StringComparison.Ordinal))reason=(reason+" "+notice).Trim();
            }
            return i with { Reason=reason,Evidence=sources,Links=i.Links.Select(l=>l with {
                Evidence=check.Resolve(l.Evidence,plan.SourceStart,plan.SourceEnd,l.Id)}).ToArray() };
        }).ToArray()}).ToArray()}).ToArray();
        var verified=plan with {Sections=sections};
        check.Save(audit);
        if (check.repaired>0) ResultStore.Write(path,verified);
        return verified;
    }

    internal static ExperimentEntities.Result PrepareRegistry(ExperimentEntities.Result registry,string text,string file)
    {
        var audit=Path.Combine(Path.GetDirectoryName(file)!,"entity-source-preflight.json");
        var check=new SourcePreflight(text,audit);
        var result=registry with {Entities=registry.Entities.Select(e=>e with {
            Mentions=e.Mentions.Select(m=>check.Resolve(m,0,registry.SourceEnd,e.Id)).ToArray()}).ToArray()};
        check.Save(audit);
        if(check.repaired>0)ResultStore.Write(file,result);
        return result;
    }

    internal static ExperimentDependencyGraph.Graph PrepareGraph(ExperimentDependencyGraph.Graph graph,string text,int end,string file)
    {
        var audit=Path.Combine(Path.GetDirectoryName(file)!,"graph-source-preflight.json");
        var check=new SourcePreflight(text,audit);
        var result=graph with {Nodes=graph.Nodes.Select(n=>{
            var quote=check.Resolve(n.Evidence,0,end,n.Id);
            check.InspectClaim(n.Id,n.Text+" "+n.Conditions,quote.Quote);
            return n with {Evidence=quote};
        }).ToArray(),Edges=graph.Edges.Select(e=>e with {
            Evidence=check.Resolve(e.Evidence,0,end,e.From+" → "+e.Needs)}).ToArray()};
        check.Save(audit);
        if(check.repaired>0)ResultStore.Write(file,result);
        return result;
    }

    internal static RetellingCard[] PrepareCards(RetellingCard[] cards,string text,string folder)
    {
        string audit=Path.Combine(folder,"source-preflight.json");
        var check=new SourcePreflight(text,audit);
        var verified=cards.Select(card=>
        {
            int initial=check.findings.Count;
            var lines=card.Work.Lines.ToDictionary(l=>l.Sentence);
            foreach(var l in lines.Values)
                if (!check.Slice(l.Start,l.End,card.Key).Equals(l.Text,StringComparison.Ordinal))
                    throw check.Reject(card.Key,$"Карточка {card.Key}, предложение {l.Sentence}: сохранённый текст отличается от оригинала.");
            var facts=card.Facts.Select(f=>
            {
                var valid=f.Evidence.Where(lines.ContainsKey).Distinct().ToArray();
                if (valid.Length!=f.Evidence.Length || valid.Length==0)
                    check.findings.Add(new(f.Id,"reference","Неподтверждённые номера исключены. Сверка покрытия получит исходный текст."));
                check.InspectClaim(f.Id,f.Text,string.Join(" ",valid.Select(n=>lines[n].Text)));
                return f with {Evidence=valid};
            }).Where(f=>f.Evidence.Length>0).ToArray();
            var notices=check.findings.Skip(initial).Select(f=>$"{card.Key} · {f.Item}: {f.Detail}");
            return card with {Facts=facts,Warnings=card.Warnings.Concat(notices).Distinct().ToArray()};
        }).ToArray();
        check.Save(audit);
        return verified;
    }
}
