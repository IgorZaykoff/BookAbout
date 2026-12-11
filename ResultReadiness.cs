// Проверяет, какие признаки завершения есть у сохранённой редакции. Для переходов между частями
// учитывает, актуальна ли проверка после правки соседнего текста.

namespace BookForm;

public static class ResultReadiness
{
    public static bool TransitionsCurrent(RetellingResult r){RetellingPart? previous=null;foreach(var part in r.Parts){
        if(part.PredecessorHash is {} hash&&hash!=RetellingContinuity.Hash(previous))return false;previous=part;}return true;}
    public static bool Ready(RetellingResult? r) => r?.Mode==ThesisEdition.Mode?ThesisEdition.Ready(r):r?.Mode==Nonfiction.Mode?Nonfiction.Ready(r):r?.Mode==QuickAbout.Mode?QuickAbout.Ready(r):r is {Complete:true, Integrity.Complete:true, Integrity.Passed:true}
        && TransitionsCurrent(r) && r.Completed==r.Total && r.Parts.Length>0 && r.Parts.All(p=>p.IntegrityVerified)
        && (r.Mode=="about" || RetellingProtocol.InRange(r.Mode,r.Actual,r.Target) || r.VolumeApproval?.Applies(r)==true ||
            r.Version==SceneRetelling.Version && r.ReviewShortening>0 && r.Actual>0 && r.Actual<r.Target &&
            RetellingProtocol.InRange(r.Mode,r.Actual+r.ReviewShortening,r.Target))
        && CurrentFragmentVerification(r)
        && (r.Mode!="about" || LiteraryAbout.CurrentVerification(r));
    public static bool CurrentFragmentVerification(RetellingResult r)=>r.Version!=SignificanceProtocol.Version||r.Mode=="about"||r.IntegrityPolicy==FragmentProtocol.VerificationPolicy;
    public static string Status(RetellingResult r) => NonfictionUnchecked.IsResult(r) ? NonfictionUnchecked.Status(r) : r.Version==LiteraryAbout.Version&&!LiteraryAbout.CurrentVerification(r)
        ? "Перепроверить" : !CurrentFragmentVerification(r)||!TransitionsCurrent(r)?"Перепроверить":Ready(r)?"Готов":r.Integrity?.Complete==true?"Есть замечания":r.Parts.Length>0?"Черновик":"Подготовка";
}
