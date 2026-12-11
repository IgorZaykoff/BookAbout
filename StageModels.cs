// Описывает этапы обработки и допустимые привязки моделей. Валидация профиля применяется и при
// восстановлении ранее сохранённых настроек.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace BookForm;

public sealed record StageDefinition(string Id,string Group,string Title,int Difficulty,string Description);
public sealed record StageModelChoice(string Provider,string Model,int Parallelism)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ContextTokens {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int OutputTokens {get;init;}
}
public sealed record DifficultyGroup(int Difficulty,string Title,string Purpose);
public sealed record StageModelPreset(string Key,string Name,StageModelChoice Choice);
public sealed record StageModelProfile(int Version,bool Enabled,Dictionary<string,StageModelChoice> Stages)
{
    public StageModelProfile Snapshot()=>this with{Stages=new(Stages)};
    public StageModelChoice For(string stage)=>Stages.TryGetValue(stage,out var value)?value:StageModels.Defaults().Stages[stage];
    public string Signature(string group)=>ResultStore.Hash(JsonSerializer.Serialize(StageModels.ForGroup(group).Select(s=>new{s.Id,Choice=For(s.Id)})))[..20];
    public bool IsDefault=>Enabled&&StageModels.All.All(s=>For(s.Id)==StageModels.Defaults().For(s.Id));
    public void AssignDifficulty(int difficulty,StageModelChoice choice){foreach(var s in StageModels.AtDifficulty(difficulty))Stages[s.Id]=choice;}
    public StageModelChoice? DifficultyChoice(int difficulty){var choices=StageModels.AtDifficulty(difficulty).Select(s=>For(s.Id)).Distinct().ToArray();return choices.Length==1?choices[0]:null;}
    public void Validate(){
        if(Version is not (1 or 2)||Stages==null)throw new InvalidDataException("Неизвестный формат настроек этапов.");
        foreach(var stage in StageModels.All){
            if(!Stages.TryGetValue(stage.Id,out var choice)||choice==null)throw new InvalidDataException("Отсутствуют настройки этапа: "+stage.Title);
            if((choice.Provider != "LM Studio" && !(choice.Provider == "GPT API" && choice.Model == StageModels.Luna))||string.IsNullOrWhiteSpace(choice.Model)||choice.Parallelism<1||choice.Parallelism>4)
                throw new InvalidDataException("Проверьте модель и число потоков: "+stage.Title);
            if(choice.Model.StartsWith('@')&&choice.Provider!="LM Studio")throw new InvalidDataException("Выбор семейства с @ доступен только для LM Studio.");
            int context=choice.ContextTokens==0?StoryProtocol.Capacity:choice.ContextTokens,output=choice.OutputTokens==0?StoryProtocol.OutputLimit:choice.OutputTokens;
            if(choice.ContextTokens<0||choice.OutputTokens<0||context>StoryProtocol.Capacity||output<1024||output>StoryProtocol.OutputLimit||context-output-KinshipModel.SafetyTokens<1024)
                throw new InvalidDataException("Некорректный бюджет контекста/ответа: "+stage.Title);
        }
    }
}

public static class StageModels
{
    public const string Luna="gpt-6-luna",Terra="gpt-6.1-terra";
    internal static void RequireCloudLuna(string provider, string model)
    {
        if (provider != "openai" || model != Luna)
            throw new InvalidOperationException($"Облачная модель {provider}/{model} запрещена. Разрешены Luna и локальные модели LM Studio.");
    }
    public static readonly DifficultyGroup[] DifficultyGroups=[
        new(3,"Простые · ★★★","Формат и разметка; минимум смысловых решений."),
        new(5,"Средние · ★★★★★","Извлечение и сжатие фактов; сохранение деталей."),
        new(6,"Сложные · ★★★★★★","Связи, значимость и связный текст."),
        new(7,"Особо ответственные · ★★★★★★★","Общая интерпретация и контроль качества.")
    ];
    public static readonly StageModelPreset[] Presets=[
        new("local4","Gemma 4 · 4B — локально",new("LM Studio","@gemma4:4b",3)),
        new("local12","Gemma 4 · 12B — локально",new("LM Studio","@gemma4:12b",3)),
        new("local26","Gemma 4 · 26B — локально",RecommendedChoice("LM Studio","@gemma4:26b")),
        new("luna","Luna — OpenAI API",new("GPT API",Luna,3))
    ];
    public static readonly StageDefinition[] All=[
        new("dialogue","preparation","Границы диалогов",3,"Реплики, авторские вставки и смена говорящего."),
        new("characters","characters","Герои и отношения",5,"Имена, роли, местоимения и подтверждённые отношения."),
        new("identities","characters","Неоднозначности персонажей",6,"Один человек или разные; не объединять без основания."),
        new("importance","characters","Главные персонажи",5,"Значимость для сюжета, а не частота упоминаний."),
        new("events","events","События и причинные связи",6,"События, планы, воспоминания, причины и время — один запрос."),
        new("event-identities","events","Неоднозначности событий",6,"Повторное упоминание или отдельное событие."),
        new("event-digest","events","Сжатие наблюдений",5,"Сохранить все части, финал и существенные зависимости."),
        new("understanding","events","Общая интерпретация книги",7,"Связать начало и финал, мотивы и поздние раскрытия."),
        new("source-check","events","Проверка вопросов по оригиналу",7,"Разрешить существенные сомнения по точным свидетельствам."),
        new("notes","retelling","Карточки эпизодов",5,"Факты, мотивы, детали и адреса источников."),
        new("outline","retelling","Общий смысловой план",5,"Сжатие карточек без потери предпосылок."),
        new("ratings","retelling","Оценки значимости",6,"Что можно убрать и какие смыслы необходимо сохранить."),
        new("writing","retelling","Написание пересказа",6,"Связная проза для 25 / 50 / 75 процентов."),
        new("editing","retelling","Исправление и объём",6,"Исправлять замечания, сохраняя верные факты и связи."),
        new("verification","retelling","Смысловая проверка и ответственные исправления",7,"Проверка содержания, переходов, времени и причинности; одна ответственная правка, если обычная редактура не устранила смысловые ошибки."),
        new("literary-plan","retelling","Литературная оценка",7,"Язык, интонация, композиция и обоснованный читательский вывод."),
        new("literary-write","retelling","Написание «О чём эта книга»",6,"Обзор на основании оценки, без спойлеров."),
        new("literary-audit","retelling","Проверка литературного обзора",7,"Факты, обоснованность суждений, косвенные спойлеры."),
        new("copy-edit","retelling","Финальная редактура обзора",5,"Убрать повторы и уложить уже проверенные мысли в объём."),
        new("nf-extract","nonfiction","Научпоп: полный реестр тезисов",5,"Утверждения, условия, определения и учёт исходных фрагментов."),
        new("nf-links","nonfiction","Научпоп: аргументы и связи",6,"Совместные основания, причинность, ограничения и определения."),
        new("nf-write","nonfiction","Научпоп: связное изложение",6,"Полные тезисы, пояснения и увлекательные переходы."),
        new("nf-verify","nonfiction","Научпоп: независимая проверка",7,"Проверка источников, пропусков, аргументов и каждой части текста."),
        new("json-repair","shared","Восстановление формата ответа",3,"Только формат; исходные смысловые решения сохраняются.")
    ];
    public static IEnumerable<StageDefinition> ForGroup(string group)=>All.Where(s=>s.Group==group||s.Group=="shared"||group=="characters"&&s.Id=="dialogue");
    public static IEnumerable<StageDefinition> AtDifficulty(int difficulty)=>All.Where(s=>s.Difficulty==difficulty);
    public static StageModelProfile Defaults(){
        return new(2,true,All.ToDictionary(s=>s.Id,s=>Presets.Single(p=>p.Key==(s.Difficulty switch{3=>"local4",5=>"local12",_=>"luna"})).Choice));
    }
    public static StageModelProfile Upgrade(StageModelProfile saved){
        if(saved.Stages==null)throw new InvalidDataException("Отсутствуют настройки этапов.");
        var defaults=Defaults();var expanded=saved with{Stages=new(saved.Stages)};
        // Profiles saved before nonfiction have no entries for its stages.
        foreach(var stage in All.Where(s=>s.Group=="nonfiction"))expanded.Stages.TryAdd(stage.Id,defaults.For(stage.Id));
        var legacy=LegacyDefaults();
        if(saved.Version==1&&saved.Enabled&&All.All(s=>expanded.For(s.Id)==(s.Group=="nonfiction"?defaults:legacy).For(s.Id)))return defaults;
        foreach (var (id, choice) in expanded.Stages.ToArray())
            if (choice != null && choice.Provider != "LM Studio") expanded.Stages[id] = choice.Provider == "GPT API" ? choice with { Model = Luna } : defaults.For(id);
        expanded.Validate();
        return expanded with{Version=2};
    }
    internal static StageModelProfile UpgradeSettings(StageModelProfile saved)
    {
        var profile = Upgrade(saved);
        var defaults = Defaults();
        foreach (var stage in All.Where(stage => profile.For(stage.Id).Provider == "Ollama"))
            profile.Stages[stage.Id] = defaults.For(stage.Id);
        return profile;
    }
    private static StageModelProfile LegacyDefaults(){
        StageModelChoice local=new("LM Studio","@gemma4:12b",3),small=new("LM Studio","@gemma4:4b",3),cloud=new("Ollama","gemma4:31b",1),terra=new("GPT API","gpt-6.1-terra",2);
        return new(1,true,All.ToDictionary(s=>s.Id,s=>s.Id switch{
            "dialogue"=>small,
            "characters" or "importance" or "notes" or "outline" or "event-digest" or "copy-edit"=>local,
            "events" or "event-identities" or "ratings" or "writing" or "literary-write" or "editing"=>cloud,
            "json-repair"=>small,
            _=>terra}));
    }
    public static StageModelChoice[] Suggestions(string provider)=>provider switch{
        "LM Studio"=>[new(provider,"@gemma4:4b",3),new(provider,"@gemma4:12b",3),RecommendedChoice(provider,"@gemma4:26b"),new(provider,"@qwen3.8:9b",3)],
        "Ollama"=>[new(provider,"gemma4:31b",1),new(provider,"gpt-oss:20b",1),new(provider,"gpt-oss:200b",1)],
        _=>[new(provider,Luna,3)]};
    public static string Title(string model)=>model.StartsWith('@')?model[1..].Replace(':',' ')+" — выбрать из каталога":model;
    public static StageModelChoice RecommendedChoice(string provider,string model)=>provider=="LM Studio"&&IsFamily(model,"@gemma4:26b")
        ?new(provider,model,1){ContextTokens=16384,OutputTokens=4096}
        :new(provider,model,provider=="Ollama"?1:provider=="GPT API"&&model==Terra?2:3);
    internal static bool IsFamily(string model,string selector){
        if(model==selector)return true;
        try{Resolve(selector,[new(model,model)]);return true;}catch(InvalidDataException){return false;}
    }

    // Conservative task admission, independent of catalogue availability and saved assignments.
    // Unknown families are not recommended merely because an endpoint lists them.
    public static bool EligibleForDifficulty(StageModelChoice choice,int difficulty){
        if(!DifficultyGroups.Any(g=>g.Difficulty==difficulty))return false;
        if(choice.Provider=="GPT API")return choice.Model == Luna;
        if(choice.Provider=="Ollama")return false;
        if(choice.Provider!="LM Studio")return false;
        foreach(var (selector,ceiling) in new[]{("@gemma4:4b",3),("@gemma4:12b",5),("@gemma4:26b",6),("@qwen3.8:9b",5)}){
            if(IsFamily(choice.Model,selector))return difficulty<=ceiling;
        }
        return false;
    }
    public static string Classify(string system){
        string p=system.TrimStart();
        if(p==NonfictionPartAudit.BlockReviewPrompt)return "nf-verify";
        if(p==NonfictionBlockDraft.RepairPrompt || p==NonfictionBlockDraft.RowDraftPrompt || p.StartsWith(NonfictionBlockDraft.Prompt,StringComparison.Ordinal))return "nf-extract";
        if(p==NonfictionUnchecked.Prompt)return "nf-write";
        if(p.StartsWith(NonfictionLiteraryPass.PromptPrefix,StringComparison.Ordinal))return "nf-write";
        if(p is NonfictionParts.BoundaryPrompt or NonfictionParts.BoundaryReviewPrompt or FragmentBoundaries.ReviewPrompt ||
            p.StartsWith(NonfictionPartReading.ReadPromptPrefix,StringComparison.Ordinal) ||
            p.StartsWith(NonfictionPartReading.MissingRowsInstruction,StringComparison.Ordinal))return "nf-extract";
        if(p is NonfictionPartReading.ReviewPrompt or NonfictionPartAudit.Prompt or NonfictionPartAudit.RetryPrompt or NonfictionPartAudit.DoubtPrompt)return "nf-verify";
        if(p.StartsWith(NonfictionProtocol.Prefix+"LOCAL_EDITOR_V",StringComparison.Ordinal))return "nf-write";
        if(p.StartsWith(NonfictionProtocol.Prefix)){if(p.StartsWith(NonfictionProtocol.Prefix+"EXTRACT_V"))return "nf-extract";if(p.StartsWith(NonfictionProtocol.Prefix+"LINK_V"))return "nf-links";if(p.StartsWith(NonfictionProtocol.Prefix+"WRITE_V"))return "nf-write";return "nf-verify";}
        if(p.StartsWith("BOOK_FRAGMENT_GRAPH")||p.StartsWith("BOOK_FRAGMENT_LINKS")||p.StartsWith("BOOK_FRAGMENT_PROJECT"))return "source-check";
        if(p.StartsWith("BOOK_FRAGMENT_FINISH_"))return p.StartsWith("BOOK_FRAGMENT_FINISH_CHECK")?"verification":"editing";
        if(p.StartsWith("BOOK_FRAGMENT_AUDIT")||p.StartsWith("BOOK_FRAGMENT_FIDELITY"))return "verification";
        if(p.StartsWith("BOOK_FRAGMENT_EDIT"))return "editing";
        if(p.StartsWith("BOOK_RETELLING_REPAIR")&&p.Contains(MaterialRetellingReview.CriticalCorrectionMarker,StringComparison.Ordinal))return "verification";
        if(p.StartsWith("BOOK_SIGNIFICANCE_FRAGMENT_REPAIR"))return "verification";
        if(p.StartsWith("BOOK_SIGNIFICANCE_EDIT",StringComparison.Ordinal)){
            if(p.Contains("\n"+MaterialRetellingReview.CriticalCorrectionMarker+"\n",StringComparison.Ordinal))return "verification";
            if(p.Contains(MaterialRetellingReview.CorrectionGuidance,StringComparison.Ordinal)||p.Contains(RetellingVolume.Guidance,StringComparison.Ordinal))return "editing";
        }
        if(p.StartsWith("BOOK_JSON_REPAIR"))return "json-repair";
        if(p.StartsWith("STORY_DIALOGUE"))return "dialogue";
        if(p.StartsWith("STORY_IDENTITIES"))return "identities";
        if(p.StartsWith("STORY_IMPORTANCE"))return "importance";
        if(p.StartsWith("STORY_DELTA")||p.StartsWith("STORY_FACT_CHECK"))return "characters";
        if(p.StartsWith("STORY_EVENT_IDENTITY"))return "event-identities";
        if(p.StartsWith("STORY_EVENTS"))return "events";
        if(p.StartsWith("STORY_EVENT_UNDERSTANDING_DIGEST"))return "event-digest";
        if(p.StartsWith("STORY_EVENT_UNDERSTANDING_SYNTHESIS"))return "understanding";
        if(p.StartsWith("STORY_EVENT_UNDERSTANDING_MERGE"))return "understanding";
        if(p.StartsWith("STORY_EVENT_UNDERSTANDING_FINALIZE"))return "understanding";
        if(p.StartsWith("STORY_EVENT_UNDERSTANDING_VERIFY"))return "source-check";
        if(p.StartsWith("BOOK_QUICK_ABOUT"))return "literary-write";
        if(p.StartsWith("BOOK_SIGNIFICANCE_LITERARY_PLAN"))return "literary-plan";
        if(p.StartsWith("BOOK_SIGNIFICANCE_LITERARY_WRITE"))return "literary-write";
        if(p.StartsWith("BOOK_SIGNIFICANCE_LITERARY_AUDIT"))return "literary-audit";
        if(p.StartsWith("BOOK_SIGNIFICANCE_LITERARY_COPY_EDIT"))return "copy-edit";
        if(p.StartsWith("BOOK_RETELLING_PLAN_COVERAGE"))return "verification";
        if(p.StartsWith("BOOK_RETELLING_PREPARE"))return "notes";
        if(p.StartsWith("BOOK_SIGNIFICANCE_RATE"))return "ratings";
        if(p.StartsWith("BOOK_RETELLING_DIGEST")||p.StartsWith("BOOK_RETELLING_OUTLINE")||p.StartsWith("BOOK_SIGNIFICANCE_ABOUT_PLAN"))return "outline";
        if(p.StartsWith("BOOK_RETELLING_REPAIR")||p.StartsWith("BOOK_SIGNIFICANCE_ABOUT_REPAIR"))return "editing";
        if(p.StartsWith("BOOK_RETELLING_WRITE")||p.StartsWith("BOOK_SIGNIFICANCE_EDIT")||p.StartsWith("BOOK_RETELLING_ABOUT")||p.StartsWith("BOOK_SIGNIFICANCE_ABOUT_GROUND")||p.StartsWith("BOOK_SIGNIFICANCE_ABOUT_WRITE"))return "writing";
        if(p.StartsWith("BOOK_RETELLING_MATERIAL")||p.StartsWith("BOOK_RETELLING_INTEGRITY")||p.StartsWith("BOOK_RETELLING_FINAL")||p.StartsWith("BOOK_RETELLING_REVIEW")||p.StartsWith("BOOK_SIGNIFICANCE_ABOUT_AUDIT"))return "verification";
        throw new InvalidDataException("Не назначена модель для протокола: "+p.Split('\n')[0]);
    }
    public static string Resolve(string selector,IEnumerable<ModelOption> models){
        if(!selector.StartsWith('@'))return selector;
        string[] parts=selector[1..].Split(':');
        if(parts.Length!=2||string.IsNullOrWhiteSpace(parts[0])||string.IsNullOrWhiteSpace(parts[1]))throw new InvalidDataException("Неверное название семейства модели: "+selector);
        string Normalize(string s)=>Regex.Replace(s.ToLowerInvariant(),"[^a-z0-9]","");
        var matches=models.Where(m=>Normalize(m.Id+" "+m.Name).Contains(Normalize(parts[0]))&&Regex.IsMatch(m.Id+" "+m.Name,@"(?<![a-z0-9])(?:e)?"+Regex.Escape(parts[1])+@"(?![a-z0-9])",RegexOptions.IgnoreCase)).ToArray();
        if(matches.Length!=1)throw new InvalidDataException(matches.Length==0?"Модель "+Title(selector)+" не найдена в LM Studio. Проверьте подключение в «Настройки → Группы сложности».":"Найдено несколько вариантов "+Title(selector)+". Выберите нужный вариант кнопкой «Другая модель для группы» в настройках.");
        return matches[0].Id;
    }
}
