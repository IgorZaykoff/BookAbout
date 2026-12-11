// Проверяет отказ до обращения к модели при ошибке исходных диапазонов. Контрольные случаи различают
// допустимые вариации и потерю основания для утверждения.

using System.Text.Json;
using BookForm;
using static BookForm.ExperimentRetellingPlan;

internal static class SourcePreflightChecks
{
    internal static async Task Run(string root)
    {
        var passed=new List<string>();
        void Check(string name,bool value)
        {
            if(!value)throw new InvalidDataException(name);
            passed.Add(name);
        }
        const string source="📚 Начало. Измерено 150 мг, масса 1,5 кг. Финиш. Финиш.";
        string path=Path.Combine(root,"plan.json");
        var bad=new ExperimentEntities.Mention(0,9,"Измерено 150 мг");
        var check=new SourcePreflight(source);
        var fixedQuote=check.Resolve(bad,0,source.Length,"A");
        Check("unique quote repaired with reader UTF-16 offsets",source[fixedQuote.Start..fixedQuote.End]==bad.Quote);
        int pos=source.IndexOf("Финиш",StringComparison.Ordinal);
        Check("repeated exact quote with correct address kept",check.Resolve(new(pos,pos+5,"Финиш"),0,source.Length,"B").Start==pos);
        Plan Make(ExperimentEntities.Mention cite)=>new(0,source.Length,50,0,0,[new(1,"Глава",0,source.Length,
            [new("A",[new("A","thesis",false,"Масса 15 мг.","","","",null,[cite],[])])])]);
        var plan=SourcePreflight.PreparePlan(Make(bad),source,path);
        Check("repaired plan is persisted",ResultStore.Read<Plan>(path).Sections[0].Groups[0].Items[0].Evidence[0]==fixedQuote);
        Check("writer receives numeric discrepancy with cited item",plan.Sections[0].Groups[0].Items[0].Reason.Contains("15мг"));
        using(var audit=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"source-preflight.json"))))
            Check("wrong number warned independently of repairing link",audit.RootElement.GetProperty("QuantityWarnings").GetInt32()==1);
        foreach(string quote in new[]{"Финиш","Чужой отрывок"})
        {
            bool refused=false;
            try{SourcePreflight.PreparePlan(Make(new(0,2,quote)),source,path);}
            catch(InvalidDataException){refused=true;}
            Check("ambiguous or absent literal refused: "+quote,refused);
        }
        var bounds=new FragmentBoundaries.Plan([], [new(0,1,-1,12)],[],[]);
        int resolutions=0;
        var flow=new FragmentThesisWorkflow((s,t)=>{resolutions++;return Task.FromResult(s);},(_,_,_)=>throw new Exception("LLM called"));
        bool stopped=false;
        try{await flow.Draft(source,bounds,root,"fixture",null!,null!,null!,default);}
        catch(InvalidDataException){stopped=true;}
        Check("normal fragment route stops before model resolution or calls",stopped&&resolutions==0);
        Check("quantity token boundaries",SourcePreflight.UnconfirmedFigures("15 мг","150 мг").SequenceEqual(["15мг"]));
        Check("wrong unit detected",SourcePreflight.UnconfirmedFigures("150 кг","150 мг").Length==1);
        Check("same family across local Gemma sizes",
            WorkModelSelection.Family("@gemma4:12b",[])==WorkModelSelection.Family("gemma-4-26b-a4b-it-qat",[]));
        Check("catalog architecture wins over display name",
            WorkModelSelection.Family("custom-local",[new("custom-local","Local"){Architecture="qwen35"}])=="qwen35");
        ResultStore.Text(Path.Combine(root,"50","timing.json"),"{");
        Check("unreadable timing report cannot block the saved book",SceneRunSelection.ReadTimings(root,"50").Count==0);
        Check("decimal, currency and percent normalized",SourcePreflight.UnconfirmedFigures("1.5 кг, $80, 20%","1,5 кг, 80 долларов, 20 процентов").Length==0);
        Check("matching terms cannot erase a negation",!ReadingEvidence.Represented("Результат исследования подтвердил исходное предположение.","Результат исследования не подтвердил исходное предположение."));
        Check("condition has a governing clause",ReadingEvidence.WithCondition("Врачи конкурируют.","При наличии выбора.")=="Врачи конкурируют при наличии выбора.");
        Check("elliptical conditional belongs to the original question",
            ReadingEvidence.AnswersOriginalQuestion("Только в том случае, если путь закрыт.","Когда нужен обход? Только в том случае, если путь закрыт.") &&
            !ReadingEvidence.AnswersOriginalQuestion("Только если путь закрыт.","Речь шла о другой дороге."));
        SourceNeighbours.Passage[] passages=[new(1,0,11,"Голубой маяк"),new(2,12,21,"Рыжая выдра"),new(3,22,36,"Сигнал кораблю"),new(4,37,55,"Сигнал кораблю завтра")];
        var hybrid=new SourceNeighbours(passages,[[1,0],[0,1],[1,0],[1,0]],"fixture");
        Check("earlier synonym found via vectors, no lookup into future",hybrid.Earlier(3)?.Id==1&&hybrid.Earlier(1)==null);
        var lexical=await SourceNeighbours.Build(passages,root,null,default);
        Check("without embedder no fabricated semantic link",lexical.Earlier(3)==null);
        var unrelated=passages.Select((p,i)=>p with {Text=new[]{"Синий фонарь","Листопад осенью","Берег моря","Лунный кратер"}[i]}).ToArray();
        async Task<int?> CachedNeighbour(string model,float[][] vectors)
        {
            string cache=Path.Combine(root,"embeddings",ResultStore.Hash("raw-window-v1|"+model));
            for(int i=0;i<unrelated.Length;i++)
            {
                string key=ResultStore.Hash(unrelated[i].Text);
                ResultStore.Write(Path.Combine(cache,key+".json"),new CachedEmbedding(model,key,vectors[i]));
            }
            var index=await SourceNeighbours.Build(unrelated,root,model,default);
            return index.Earlier(4)?.Id;
        }
        int? first=await CachedNeighbour("fixture-A",[[1,0],[0,1],[1,0],[1,0]]);
        int? second=await CachedNeighbour("fixture-B",[[0,1],[1,0],[1,0],[1,0]]);
        Check("same text uses chosen embedding model's cached vectors",first==1 && second==2);
        var map=SceneMapping.Graph([new(1,"Письмо",[],"","",1),new(2,"Секрет",[],"","",3){SetupId=1},new(3,"Встреча",[],"","",2){SetupId=4}]);
        Check("setup link distinct from cause, impossible future link dropped",map.Links.Count(l=>l.Kind=="завязка")==1&&map.Links.Any(l=>l.Kind=="завязка"&&l.From==1&&l.To==2));
        const string line="Он положил письмо под тяжёлый камень у дороги, оглянулся и скрылся за воротами.";
        Check("accidental pasted echo removed; intentional author repetition retained",
            RetellingSeam.RemoveEcho(line+"\n"+line,line)==line && RetellingSeam.RemoveEcho(line+"\n"+line,line+" "+line)==line+"\n"+line);
        const string start="Моряки вошли в опустевший зал.",end="Через минуту капитан закрыл дверь.";
        const string key="Радист передал капитану запечатанный пакет.";
        string draft=start+"\n"+end,original=start+"\n"+key+"\n"+end;
        var repair=SceneSourceRepair.Find(draft,original,"Пропущен поступок радиста: он передал капитану пакет.",120);
        Check("review-supported detail restored in source order",repair!=null && repair.Apply().Replace("\n\n","\n")==original);
        Check("unrelated finding or insufficient budget cannot add a passage",
            SceneSourceRepair.Find(draft,original,"Пропущена прогулка по острову.",120)==null &&
            SceneSourceRepair.Find(draft,original,"Пропущен пакет радиста.",12)==null);
        const string cue="– Я принёс вам ответ, – сказал посол.",question="– Когда откроют ворота?",reply="– В полдень, – ответила стражница.";
        var exchange=SceneSourceRepair.Find(cue+"\n"+end,string.Join("\n",cue,question,reply,end),
            $"Пропущен диалог вокруг реплики «{cue}».",160);
        Check("keep original question and reply together beside the cited line",
            exchange!=null && exchange.Passage.Contains(question) && exchange.Passage.Contains(reply));
        int[] budgets=ReadingEvidence.DigestBudgets([1,1,10,18]);
        Check("denser span gets more space within same total",budgets.Sum()==14400&&budgets[0]<budgets[2]&&budgets[2]<budgets[3]&&budgets.All(n=>n is >=2400 and <=4800));
        ResultStore.Write(Path.Combine(root,"verified.json"),passed);
        Console.WriteLine($"{passed.Count} source and meaning checks passed.");
    }
}
