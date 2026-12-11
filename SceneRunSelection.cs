// Связывает книгу, процент, способ и профиль с папкой сохранённого сценового пересказа. Указатель
// выбора отделяет нужную редакцию от соседних запусков.

namespace BookForm;

// The same book, route and model selection must locate the same checkpoints from the work tab,
// run dashboard and processing command, including editions created before prompt editing existed.
internal sealed record SceneRunSelection(string BookFolder, string Mode, bool Significance, bool Compact,
    string Choice, string Profile)
{
    internal static Dictionary<string,double> ReadTimings(string run,string mode)
    {
        string path=Path.Combine(run,mode,"timing.json");
        if(!File.Exists(path))return [];
        try
        {
            using var doc=System.Text.Json.JsonDocument.Parse(ResultStore.ReadText(path));
            if(!doc.RootElement.TryGetProperty("Seconds",out var seconds) || seconds.ValueKind!=System.Text.Json.JsonValueKind.Object)
                throw new InvalidDataException("Нет таблицы длительностей этапов.");
            var result=new Dictionary<string,double>();
            foreach(var item in seconds.EnumerateObject())
                if(item.Value.ValueKind==System.Text.Json.JsonValueKind.Number && item.Value.TryGetDouble(out double n) && double.IsFinite(n) && n>=0)
                    result[item.Name]=n;
            return result;
        }
        catch(Exception e) when(e is IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or UnauthorizedAccessException)
        { AppLog.Write("scene.timing.unreadable",new {path},e);return []; }
    }
    private string Pointer => Path.Combine(BookFolder,"chunks",SceneRetelling.Version,"selected",
        ResultStore.Hash(Choice + Significance + Mode + (Compact ? SceneRetelling.CompactMethod : "") + Profile) + ".json");

    internal string Select(string model)
    {
        ResultStore.Write(Pointer,model);
        return SceneRetelling.Folder(BookFolder,Significance,model,Compact,Profile);
    }

    internal string? SavedFolder() => File.Exists(Pointer)
        ? SceneRetelling.Folder(BookFolder,Significance,ResultStore.Read<string>(Pointer),Compact,Profile) : null;

    internal sealed record Saved(string Folder, RetellingResult? Result, int Parts);

    // Указатель хранит выбор модели для данной редакции. Готовый результат и каталог отдельных написанных
    // частей отражают разные стадии возобновления.
    internal Saved? Restore()
    {
        string? folder = SavedFolder();
        if (folder == null || !Directory.Exists(folder) && !Directory.Exists(SceneRetelling.WritingFolder(folder))) return null;
        string edition = Path.Combine(folder, Mode);
        string result = Path.Combine(edition,"result.json");
        if (File.Exists(result)) return new(folder,LibraryCatalog.ReadResult(result),0);
        string parts = Path.Combine(SceneRetelling.WritingFolder(folder),Mode,"parts");
        return new(folder,null,Directory.Exists(parts) ? Directory.EnumerateFiles(parts,"*.json").Count() : 0);
    }

    internal static bool Ready(RetellingResult? result,bool auditActors) =>
        ResultReadiness.Ready(result) && (!auditActors || SceneRetelling.ActorAuditCompleted(result));

    // Для старых редакций дополнительно сверяет сохранённую сюжетную рецензию. Наличие result.json ещё не
    // подтверждает применение предложенной смысловой правки.
    internal static bool CanReuse(RetellingResult? result,bool auditActors,string edition)
    {
        if (!Ready(result,auditActors)) return false;
        string legacyReview = Path.Combine(edition,"review.json");
        string plan = Path.Combine(edition,"plan.json");
        if (result!.PlotCorrectionsApplied || !File.Exists(legacyReview) || !File.Exists(plan)) return true;
        var quotas = ResultStore.Read<int[]>(plan);
        var findings = ResultStore.Read<SceneRetelling.Finding[]>(legacyReview);
        return !findings.Any(f => f != null && f.Id > 0 && f.Id <= quotas.Length &&
            !string.IsNullOrWhiteSpace(f.Correction) && f.Correction.Trim().Length <= quotas[f.Id-1] * .87);
    }
}
