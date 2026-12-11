// Описывает переходы рабочего процесса и восстановление его состояния. Причина остановки и запрошенное
// действие участвуют в выборе следующего шага.

namespace BookForm;

public enum WorkflowPhase { Book, Preparation, Characters, Events, Selection, Writing, Verification, Ready }

public sealed class WorkflowState
{
    public static readonly string[] Names = ["Книга", "Подготовка", "Герои и связи", "События", "Отбор содержания", "Написание", "Проверка", "Готовый текст"];
    public HashSet<WorkflowPhase> Saved { get; } = [];
    public WorkflowPhase? Current { get; private set; }
    public bool Running { get; private set; }
    public bool NeedsReview { get; private set; }
    public string Route { get; private set; } = "Здесь виден весь путь до готового пересказа.";
    public void Restore(IEnumerable<WorkflowPhase> saved, string variant, bool differentVariant = false, bool needsReview = false)
    {
        Saved.Clear(); Saved.UnionWith(saved); Current = needsReview ? WorkflowPhase.Verification : null; Running = false; NeedsReview = needsReview;
        Route = differentVariant ? $"Другой пересказ: {variant}. Возврат к отбору → написанию → проверке; сохранённые данные используются повторно."
            : needsReview ? "Проверка завершена с замечаниями. Черновик сохранён; готового пересказа пока нет."
            : Saved.Contains(WorkflowPhase.Ready) ? "Текст прошёл проверку и готов к чтению."
            : "✓ Сохранено    ● Выполняется    ○ Впереди. После написания текст обязательно проходит проверку.";
    }
    public void Move(WorkflowPhase phase)
    {
        if (phase == WorkflowPhase.Ready) return; // Readiness must come from the validated result.
        if (Current == WorkflowPhase.Verification && phase == WorkflowPhase.Writing)
            Route = "↶ Проверка → написание: доработка текста по замечаниям; затем повторная проверка.";
        if (phase >= WorkflowPhase.Selection)
        {
            for (int i = (int)WorkflowPhase.Selection; i < (int)phase; i++) Saved.Add((WorkflowPhase)i);
            for (int i = (int)phase; i <= (int)WorkflowPhase.Ready; i++) Saved.Remove((WorkflowPhase)i);
        }
        Current = phase; Running = true; NeedsReview = false;
    }
    public void Stop(bool ready, bool needsReview = false)
    {
        Running = false; NeedsReview = !ready && needsReview;
        if (ready) { Saved.UnionWith(Enum.GetValues<WorkflowPhase>()); Current = WorkflowPhase.Ready; Route = "Текст прошёл проверку и готов к чтению."; }
        else if (NeedsReview) { Current = WorkflowPhase.Verification; Route = "Проверка завершена с замечаниями. Черновик сохранён; готового пересказа пока нет."; }
        else Route = "Операция остановлена или завершён отдельный этап. Готовые данные сохранены; весь пересказ ещё не готов.";
    }
    public static ProcessingProgress Request(string stage)
    {
        if(stage.StartsWith("nonfiction-")){var nfPhase=stage.StartsWith("nonfiction-audit-")?WorkflowPhase.Verification:stage.StartsWith("nonfiction-extract-")?WorkflowPhase.Characters:stage.StartsWith("nonfiction-links-")?WorkflowPhase.Events:WorkflowPhase.Writing;return new("Научпоп: "+(nfPhase==WorkflowPhase.Verification?"проверка":nfPhase==WorkflowPhase.Characters?"извлечение тезисов":nfPhase==WorkflowPhase.Events?"аргументы и связи":"изложение"),0,0,nfPhase){Step=stage.Split('-')[1],RequestId=Guid.NewGuid().ToString("N"),Activity=ProcessingActivity.Started};}
        if(stage.StartsWith("fragment-",StringComparison.Ordinal)){
            var (fragmentStep,fragmentTitle,fragmentPhase)=stage switch{
                var s when s.StartsWith("fragment-graph-links")=>("fragment-links","Проверка межсценовых предпосылок",WorkflowPhase.Selection),
                var s when s.StartsWith("fragment-graph")=>("fragment-graph","Проверка опор по оригиналу",WorkflowPhase.Selection),
                var s when s.StartsWith("fragment-project")=>("fragment-project","Смысловой бюджет сокращения",WorkflowPhase.Selection),
                var s when s.StartsWith("fragment-fidelity")=>("fragment-fidelity","Проверка утверждений и ролей",WorkflowPhase.Verification),
                var s when s.StartsWith("fragment-audit")=>("fragment-audit","Проверка смыслового покрытия",WorkflowPhase.Verification),
                var s when s.StartsWith("fragment-edit-volume")=>("fragment-volume","Сокращение до заданного объёма",WorkflowPhase.Writing),
                var s when s.StartsWith("fragment-edit-repair")=>("fragment-repair","Адресное исправление текста",WorkflowPhase.Writing),
                _=>("fragment-edit","Сжатие исходных фрагментов",WorkflowPhase.Writing)};
            return new(fragmentTitle,0,0,fragmentPhase){Step=fragmentStep,RequestId=Guid.NewGuid().ToString("N"),Activity=ProcessingActivity.Started};
        }
        var phase = stage.Contains("audit", StringComparison.Ordinal) || stage.Contains("review", StringComparison.Ordinal) || stage.StartsWith("final-", StringComparison.Ordinal)
            ? WorkflowPhase.Verification : stage.Contains("write", StringComparison.Ordinal) || stage.Contains("repair", StringComparison.Ordinal) || stage.Contains("edit", StringComparison.Ordinal)
            ? WorkflowPhase.Writing : WorkflowPhase.Selection;
        string step = phase == WorkflowPhase.Verification ? "review" : phase == WorkflowPhase.Writing ? "write" :
            stage.StartsWith("plan-coverage-", StringComparison.Ordinal) ? "plan-coverage" :
            stage.StartsWith("prepare-", StringComparison.Ordinal) ? "prepare" :
            stage.StartsWith("outline-", StringComparison.Ordinal) || stage.StartsWith("digest-", StringComparison.Ordinal) ? "outline" :
            stage.StartsWith("rate-", StringComparison.Ordinal) ? "rate" : "selection";
        string title = step switch { "plan-coverage" => "Проверка покрытия плана", "prepare" => "Подготовка эпизодов", "outline" => "Общий обзор книги", "rate" => "Оценка значимости",
            "write" => "Написание и редактура текста", "review" => "Проверка текста", _ => "Отбор содержания" };
        if(stage.Contains("revision",StringComparison.Ordinal))title=phase==WorkflowPhase.Verification?"Исправление замечаний: шаг 2/2 — проверка текста":"Исправление замечаний: шаг 1/2 — редакция текста";
        else if(stage=="about-literary-plan")title="План литературного рассказа о книге";
        return new(title, 0, 0, phase) { Step = step, RequestId = Guid.NewGuid().ToString("N"), Activity = ProcessingActivity.Started };
    }
}
