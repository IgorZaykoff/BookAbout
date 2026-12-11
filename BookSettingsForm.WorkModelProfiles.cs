// Связывает профиль и лимит платных запросов с конкретным маршрутом. Переопределения пользователя
// сохраняются вместе с этим выбором.

using System.Text.Json;

namespace BookForm;

public partial class BookSettingsForm
{
    private static readonly string[] WorkProfileLabels = ["Экономный","Сбалансированный","Качество"];
    private readonly Dictionary<BookWorkRoute,WorkModelSelection> workModels = new();
    private readonly ComboBox fictionProfile = ProfileSelector(), thesisProfile = ProfileSelector();
    private readonly NumericUpDown fictionPaidLimit = PaidLimitEditor(), thesisPaidLimit = PaidLimitEditor();
    private readonly Label fictionModelSummary = new() { AutoSize=true }, thesisModelSummary = new() { AutoSize=true };
    private readonly AsyncLocal<WorkModelRun?> activeThesisModels = new();
    private bool paintingWorkModels;
    private bool UseWorkProfiles => persistSession || explicitWorkProfile || desktop!=null;
    private bool explicitWorkProfile;

    private BookWorkRoute FictionWorkRoute => SignificanceMethod ? BookWorkRoute.Significance : BookWorkRoute.CompactPlan;
    private BookWorkRoute ThesisWorkRoute => CurrentThesisMethod == ThesisMethod.Graph
        ? preferFastGraph ? BookWorkRoute.FastGraph : BookWorkRoute.FullGraph
        : preferFastFragments ? BookWorkRoute.FragmentDigest : BookWorkRoute.FullFragments;
    private WorkModelSelection WorkSelection(BookWorkRoute route) => workModels.GetValueOrDefault(route) ?? WorkModelSelection.Default(route);
    private static ComboBox ProfileSelector() => new() { DropDownStyle=ComboBoxStyle.DropDownList, Width=142, AccessibleName="Профиль моделей" };
    private static NumericUpDown PaidLimitEditor() => new() { Minimum=1, Maximum=50000, Width=83, ThousandsSeparator=true, AccessibleName="Лимит платных запросов за запуск" };
    private string WorkModelPath => Path.Combine(ResultStore.DefaultRoot,"work-model-profiles.json");

    private void SaveWorkModels()
    {
        if (!persistSession) return;
        try { ResultStore.Write(WorkModelPath, workModels); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { AppLog.Write("work.models.save.failed", error: e); }
    }

    // Хранит выбор в контексте конкретного маршрута. Независимые настройки художественных и
    // научно-популярных работ не должны подменять друг друга.
    private void SetWorkSelection(BookWorkRoute route, WorkModelSelection selection)
    {
        workModels[route] = selection;
        SaveWorkModels();
        PaintFictionModels();
        PaintThesisModels();
        refreshGraphActions?.Invoke();
        if (route == BookWorkRoute.FullFragments) SelectFragmentWriter(FragmentWriter);
        UpdateFragmentActions();
    }

    private void LoadWorkModels()
    {
        if (!persistSession || !File.Exists(WorkModelPath)) return;
        try
        {
            foreach(var (route, settings) in ResultStore.Read<Dictionary<BookWorkRoute,WorkModelSelection>>(WorkModelPath))
                if(Enum.IsDefined(route) && settings!=null && Enum.IsDefined(settings.Profile)) workModels[route]=settings;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        { AppLog.Write("work.models.load.failed",error:e); }
    }

    private void WireWorkModels(ComboBox selector,NumericUpDown limit,Func<BookWorkRoute> route,Action refresh)
    {
        selector.Items.AddRange(WorkProfileLabels);
        void Changed()
        {
            if(paintingWorkModels || selector.SelectedIndex<0)return;
            explicitWorkProfile=true;
            var selectedRoute = route();
            workModels[selectedRoute] = WorkSelection(selectedRoute) with
            { Profile = (WorkModelProfile)selector.SelectedIndex, PaidLimit = (int)limit.Value };
            SaveWorkModels();
            refresh();
            keyPanel.Visible=true;
        }
        selector.SelectedIndexChanged+=(_,_)=>Changed();
        limit.ValueChanged+=(_,_)=>Changed();
    }

    private void PaintWorkModels(ComboBox selector,NumericUpDown limit,Label summary,BookWorkRoute route,bool editable)
    {
        if(selector.Items.Count==0)return;
        var value=WorkSelection(route);
        paintingWorkModels=true;
        try
        {
            selector.SelectedIndex=(int)value.Profile;
            selector.Enabled=editable;
            limit.Value=Math.Clamp(value.PaidLimit,(int)limit.Minimum,(int)limit.Maximum);
            limit.Enabled=editable && value.UsesLuna(route);
            summary.Text=value.Summary(route);
        }
        finally { paintingWorkModels=false; }
    }

    private void PaintFictionModels() =>
        PaintWorkModels(fictionProfile,fictionPaidLimit,fictionModelSummary,FictionWorkRoute,!pipelineRunning && !retellingRunning && SceneRetelling.Supports(RetellingMode));
    private void PaintThesisModels()
    {
        PaintWorkModels(thesisProfile,thesisPaidLimit,thesisModelSummary,ThesisWorkRoute,ThesisRouteSelected && !ThesisWorkspaceBusy);
        thesisModelSummary.Visible=ThesisRouteSelected;
    }

    private WorkModelRun OpenWorkModels(BookWorkRoute route) =>
        new(route,WorkSelection(route),workProfileHttp,apiKey.Text,ResolveThesisWriter);

    private IDisposable? BeginThesisModels()
    {
        if(!UseWorkProfiles)return null;
        var previous=activeThesisModels.Value;
        var models=OpenWorkModels(ThesisWorkRoute);
        activeThesisModels.Value=models;
        return new WorkModelScope(()=>{activeThesisModels.Value=previous;models.Dispose();});
    }

    private sealed class WorkModelScope(Action close) : IDisposable
    {
        public void Dispose()=>close();
    }

    private string FragmentWriter => UseWorkProfiles
        ? WorkSelection(BookWorkRoute.FullFragments).Identity(BookWorkRoute.FullFragments)
        : thesisChoices[(int)ThesisMethod.Fragments].Key;
}
