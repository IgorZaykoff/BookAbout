// Сопоставляет имена, формы слов и признаки факта в исходном тексте. Эти проверки ограничивают
// применение предложенных моделью изменений.

using System.Text.Json;
using System.Text.RegularExpressions;
namespace BookForm;

public sealed record StoryFactIssue(string Id,string Work,string Kind,string Reason,string Observation)
{
    public string Verdict {get;init;}="pending";
    public string ReviewReason {get;init;}="";
}

// Conservative admission to the confirmed graph. Unsupported observations are retained
// separately, never silently rewritten into facts or recycled as established prompt memory.
public static class StoryFactSafety
{
    public const string Version="source-admission-v8";
    static readonly Regex Words=new(@"[\p{L}\p{M}]+",RegexOptions.Compiled);
    static string[] Tokens(string text)=>Words.Matches(text.ToLowerInvariant().Replace('ё','е')).Select(m=>m.Value).ToArray();
    static string Stem(string w){foreach(string ending in new[]{"ами","ями","ого","ему","ому","яя","ая","ым","им","ах","ях","ой","ей","ом","ем","а","я","у","ю","ы","и","е"})if(w.EndsWith(ending,StringComparison.Ordinal)&&w.Length-ending.Length>=3)return w[..^ending.Length];return w;}
    static bool Word(string a,string b)=>a==b || Stem(a)==Stem(b);
    public static bool ContainsName(string text,string name)
    {
        var a=Tokens(text);var b=Tokens(name);if(b.Length==0)return false;
        for(int i=0;i+b.Length<=a.Length;i++)if(b.Select((w,n)=>Word(w,a[i+n])).All(x=>x))return true;
        return false;
    }
    static bool SameName(string a,string b)=>ContainsName(a,b)&&ContainsName(b,a);
    static bool Cue(string text,string pattern)=>Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static bool Generic(string name)=>Cue(name.Trim(),@"^(он|она|они|человек|мужчина|женщина|девушка|мальчик|девочка|мать|отец|брат|сестра|друг|доктор|врач|man|woman|he|she|doctor|mother|father)$");
    static bool Proper(string name)=>!string.IsNullOrWhiteSpace(name)&&char.IsUpper(name.Trim()[0])&&!Generic(Tokens(name).FirstOrDefault()??"");
    static bool NeedsBridge(string a,string b)=>Proper(a)&&Proper(b)&&!ContainsName(a,b)&&!ContainsName(b,a);
    static bool NameBridge(string a,string b,StoryWork work)
    {
        if(!NeedsBridge(a,b))return true;
        var left=Tokens(a);var right=Tokens(b);
        foreach(var paragraph in work.Lines.Concat(work.Context).Concat(work.FactContext??[]).GroupBy(l=>l.Paragraph)){
            var words=Tokens(string.Join(" ",paragraph.OrderBy(l=>l.Start).Select(l=>l.Text)));
            int[] Starts(string[] name)=>Enumerable.Range(0,Math.Max(0,words.Length-name.Length+1)).Where(i=>name.Select((w,n)=>Word(w,words[i+n])).All(v=>v)).ToArray();
            foreach(int x in Starts(left))foreach(int y in Starts(right)){
                int start=x<y?x+left.Length:y+right.Length,end=Math.Max(x,y);
                if(end<start||end-start>24)continue;
                string middle=string.Join(" ",words[start..end]);
                if(Cue(middle,@"\b(он же|она же|они же|настоящее имя|по прозвищу|под именем|извест\w* (как|под)|называли|звали|зовут|называл\w* себя|назвал\w* себя|представил\w* как|also known as|aka)\b"))return true;
                int first=Math.Min(x,y);string prefix=string.Join(" ",words[Math.Max(0,first-3)..first]);
                if(Cue(prefix,@"\b(настоящее имя|real name)$")&&end-start<=3)return true;
            }
        }
        return false;
    }

    public static StoryWork Scope(StoryWork work,string input)
    {
        using var doc=JsonDocument.Parse(input);var ids=new List<string>();
        if(doc.RootElement.TryGetProperty("known",out var known)&&known.ValueKind==JsonValueKind.Array)
            foreach(var p in known.EnumerateArray()){
                if((p.TryGetProperty("Id",out var id)||p.TryGetProperty("id",out id))&&id.ValueKind==JsonValueKind.String)ids.Add(id.GetString()!);
            }
        return work with{KnownIds=ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()};
    }

    internal static bool GenderFits(KinshipTerm term,string subject,string reference)
    {
        bool Fits(string expected,string actual)=>expected is not ("male" or "female")||actual is not ("male" or "female")||expected==actual;
        return Fits(term.Gender,subject)&&Fits(term.ReferenceGender,reference);
    }
    internal static (StoryDelta Delta,StoryFactIssue[] Issues) Admit(KinshipGraph graph,StoryDelta delta,StoryWork work,KinshipDictionary dictionary)
    {
        var issues=new List<StoryFactIssue>();
        string FactId(string kind,object value)=>"f"+ResultStore.Hash(work.Key+"|"+kind+"|"+JsonSerializer.Serialize(value))[..20];
        bool Confirmed(string kind,object value)=>(work.FactVerdicts??[]).Any(v=>v.Id==FactId(kind,value)&&v.Verdict=="supported"&&v.Evidence.Length>0&&v.Evidence.All(n=>work.Lines.Concat(work.Context).Concat(work.FactContext??[]).Any(l=>l.Sentence==n)));
        void Hold(string kind,object value,string reason){string raw=JsonSerializer.Serialize(value);string id=FactId(kind,value);var verdict=(work.FactVerdicts??[]).FirstOrDefault(v=>v.Id==id);issues.Add(new(id,work.Key,kind,reason,raw){Verdict=verdict?.Verdict??(kind=="id"?"rejected":"pending"),ReviewReason=verdict?.Reason??""});}
        var original=(graph.SourceCharacters.Length>0?graph.SourceCharacters:graph.Characters).ToDictionary(p=>p.Id,p=>p with{
            Aliases=p.Aliases.Concat(graph.AliasFacts.Where(a=>a.CharacterId==p.Id&&a.Certainty=="explicit"&&a.Scope=="global").Select(a=>a.Text)).Distinct().ToArray()},StringComparer.Ordinal);
        var known=(work.KnownIds??original.Keys.ToArray()).ToHashSet(StringComparer.Ordinal);
        string Canon(string id){var seen=new HashSet<string>();while(seen.Add(id)&&graph.Redirects.FirstOrDefault(r=>r.SourceId==id) is {} redirect)id=redirect.CanonicalId;return id;}
        var duplicate=(delta.Characters??[]).Where(p=>p!=null).GroupBy(p=>p.Id??"",StringComparer.Ordinal).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.Ordinal);
        var all=work.Lines.Concat(work.Context).GroupBy(l=>l.Sentence).ToDictionary(g=>g.Key,g=>string.Join(" ",g.Select(l=>l.Text)));
        var current=work.Lines.Select(l=>l.Sentence).ToHashSet();
        string Evidence(int[]? ids)=>string.Join(" ",(ids??[]).Distinct().Where(all.ContainsKey).Select(n=>all[n]));
        bool Valid(int[]? ids,bool requireCurrent=true)=>ids is {Length:>0}&&ids.All(all.ContainsKey)&&(!requireCurrent||ids.Any(current.Contains));
        string[] Names(KinshipCharacter p){
            var names=p.Aliases.Append(p.Name).Where(n=>!Generic(n)).Distinct().ToList();
            var tokens=Tokens(p.Name);
            // A unique first name is a normal short form, not a new nickname. Do not
            // shorten descriptive designations such as "Синяя Раковина" to an adjective.
            if(tokens.Length>1&&!Cue(tokens[0],@"(ая|яя|ый|ий|ой)$")&&
                !original.Values.Any(other=>other.Id!=p.Id&&Tokens(other.Name).FirstOrDefault() is {} first&&Word(first,tokens[0])))names.Add(tokens[0]);
            return names.ToArray();
        }
        bool Named(string text,KinshipCharacter p)=>Names(p).Any(n=>ContainsName(text,n));
        bool Present(string text,string name)=>!string.IsNullOrWhiteSpace(name)&&ContainsName(text,name);
        var ambiguousAttribution=new HashSet<string>(StringComparer.Ordinal);
        var people=new List<StoryPerson>();var rejected=new HashSet<string>(duplicate,StringComparer.Ordinal);
        foreach(var supplied in delta.Characters??[]){
            var p=supplied;
            if(p==null)continue;
            if(string.IsNullOrWhiteSpace(p.Id)||duplicate.Contains(p.Id)){Hold("id",p,"Повторный или пустой ID: все записи с этим ID оставлены вне графа.");continue;}
            bool local=Regex.IsMatch(p.Id,@"^n[1-9][0-9]*$");
            if(!local&&(!known.Contains(p.Id)||!original.ContainsKey(p.Id))){rejected.Add(p.Id);Hold("id",p,"Постоянный ID отсутствовал в снимке запроса; новый ID должен иметь вид n1, n2…");continue;}
            if(p.Kind!="person")continue;
            if(!Valid(p.Mentions)){rejected.Add(p.Id);Hold("person",p,"Нужны допустимые адреса упоминаний в текущем тексте.");continue;}
            string quote=Evidence(p.Mentions);var old=original.GetValueOrDefault(p.Id);
            string establishedName=old==null?p.Name:Proper(old.Name)?old.Name:Names(old).FirstOrDefault(Proper)??old.Name;
            if(old!=null&&!Names(old).Any(n=>SameName(n,p.Name))&&!SameName(p.Name,old.Name)&&(!Confirmed("name",p)||!NameBridge(establishedName,p.Name,work))){
                Hold("name",p,"Новое имя нельзя присвоить существующему ID без отдельного подтверждения.");
                // An edge using this supplied ID inherits the unresolved attribution.
                // A separate affirmative relation verdict cannot repair a wrong endpoint.
                rejected.Add(p.Id);
                continue;
            }
            bool anchored=old==null?Present(quote,p.Name):Named(quote,old)||Present(quote,old.Name);
            if(!anchored&&!Confirmed("person",p)&&!Confirmed("name",p)){Hold("person",p,"Указанные предложения не содержат надёжного обозначения этого героя; требуется разрешение кореференции.");continue;}
            var aliases=new List<StoryAlias>();
            if(old!=null&&Confirmed("name",p))aliases.Add(new(p.Name,"name","global",p.Mentions));
            foreach(var alias in p.Aliases??[]){
                if(alias==null)continue;
                string text=Evidence(alias.Evidence);
                if(!Valid(alias.Evidence)||(!Present(text,alias.Text)&&!Confirmed("alias",alias))){Hold("alias",alias,"Псевдоним отсутствует в указанном текущем источнике.");continue;}
                var other=original.Values.Where(x=>Canon(x.Id)!=Canon(p.Id)&&Names(x).Any(n=>SameName(n,alias.Text))).ToArray();
                if(other.Length>0){if(NeedsBridge(establishedName,alias.Text))ambiguousAttribution.Add(p.Id);Hold("alias",new{Person=p.Id,Alias=alias},"Обозначение принадлежит другому герою; требуется самостоятельное доказательство тождества.");continue;}
                bool existing=SameName(alias.Text,p.Name)||(old!=null&&Names(old).Any(n=>SameName(n,alias.Text)));
                bool anchor=Present(text,p.Name)||(old!=null&&Named(text,old));
                bool role=alias.Kind is "role" or "kinship" or "address";
                if(!existing&&(!Confirmed("alias",new{Person=p.Id,Alias=alias})||!NameBridge(establishedName,alias.Text,work))){if(NeedsBridge(establishedName,alias.Text))ambiguousAttribution.Add(p.Id);Hold("alias",new{Person=p.Id,Alias=alias},"Нет прямого основания привязать новое обозначение именно к этому герою.");continue;}
                aliases.Add(role?alias with{Scope=$"scene:{work.Key}"}:alias);
            }
            people.Add(p with{Aliases=aliases.ToArray()});
        }
        // Even a filtered update may reference an established person, except an ID whose
        // attribution itself was invalid. A fresh local ID needs an admitted character.
        var visible=original.Where(x=>known.Contains(x.Key)&&!rejected.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
        foreach(var p in people)visible[p.Id]=new(p.Id,p.Name,p.Gender is "male" or "female"?p.Gender:original.GetValueOrDefault(p.Id)?.Gender??"unknown",[]){Aliases=(original.GetValueOrDefault(p.Id)?.Aliases??[]).Concat(p.Aliases.Where(a=>a.Scope=="global").Select(a=>a.Text)).Distinct().ToArray()};
        bool Endpoints(string a,string b)=>a!=b&&visible.ContainsKey(a)&&visible.ContainsKey(b);
        var identities=new List<StoryIdentity>();
        foreach(var d in delta.Identities??[]){
            if(d==null)continue;
            if(!Endpoints(d.Left,d.Right)||!Valid(d.Evidence,false)){Hold("identity",d,"Неизвестные/неоднозначные ID или недопустимое основание тождества.");continue;}
            string IdentityName(KinshipCharacter person)=>Proper(person.Name)?person.Name:Names(person).FirstOrDefault(Proper)??person.Name;
            if(d.Decision=="same"&&!NameBridge(IdentityName(visible[d.Left]),IdentityName(visible[d.Right]),work)){
                Hold("identity",d,"Разные собственные имена: в оригинале нет связующего обозначения; одного решения проверяющей модели недостаточно.");continue;
            }
            if(d.Decision=="same"&&graph.Relations.Any(r=>r.Status=="explicit"&&(r.TermId.StartsWith("parent")||r.TermId.StartsWith("child")||r.TermId.StartsWith("sibling")||r.TermId.StartsWith("spouse"))&&
                ((Canon(r.SubjectId)==Canon(d.Left)&&Canon(r.ObjectId)==Canon(d.Right))||(Canon(r.SubjectId)==Canon(d.Right)&&Canon(r.ObjectId)==Canon(d.Left))))){
                Hold("identity",d,"Подтверждённая семейная связь различает участников; объединение требует разрешения противоречия.");continue;
            }
            string text=Evidence(d.Evidence);
            if(d.Decision is "same" or "different"&&!Confirmed("identity",d)){Hold("identity",d,"Решение о тождестве требует отдельной проверки по оригиналу.");continue;}
            identities.Add(d);
        }
        var relations=new List<StoryRelation>();
        foreach(var r in delta.Relations??[]){
            if(r==null)continue;
            if(!Endpoints(r.Subject,r.Object)||!dictionary.Terms.TryGetValue(r.TermId??"",out var term)||!Valid(r.Evidence)){
                Hold("relation",r,"Неоднозначные ID, неизвестный термин или недопустимые адреса связи.");continue;
            }
            if(!GenderFits(term,visible[r.Subject].Gender,visible[r.Object].Gender)){Hold("relation",r,"Пол участников противоречит направлению/определению термина; утверждение не может быть принято без исправления.");continue;}
            if(ambiguousAttribution.Contains(r.Subject)||ambiguousAttribution.Contains(r.Object)){Hold("relation",r,"Конфликт собственного имени участника в этой порции; требуется восстановление по оригиналу.");continue;}
            if(!Confirmed("relation",r)){Hold("relation",r,"Смысл, участники и направление связи требуют отдельной проверки по оригиналу.");continue;}
            relations.Add(r);
        }
        return (new(people.ToArray(),relations.ToArray(),identities.ToArray()),issues.ToArray());
    }

}
