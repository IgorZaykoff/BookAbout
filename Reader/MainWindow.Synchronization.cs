// Связывает абзацы и страницы двух панелей. При переходе координаты пересчитываются через индекс
// источников после разметки страниц.

using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RetellsMello.Fb2Reader.TwoPages;

public partial class MainWindow
{
    public Func<string, bool, Task>? ParagraphAction { get; set; }
    private Paragraph[] leftOrder=[],rightOrder=[];
    private readonly Dictionary<Paragraph,Paragraph[]> toLeft=new(),toRight=new();
    private bool syncing,queued;
    private readonly Dictionary<ReaderSide,int> synchronizedPages=new();
    public string SynchronizationStatus { get; private set; } = "";
    public string? LastSynchronizationTarget {get;private set;}
    public string? LastOpenError {get;private set;}
    public int CurrentPage(ReaderSide side)=>(side==ReaderSide.Left?_left:_right).Viewer.MasterPageNumber;
    // Синхронизация оперирует абзацами отображённого документа. Порядок обхода должен совпадать с
    // направлением чтения.
    private static IEnumerable<Paragraph> Paragraphs(BlockCollection blocks){foreach(var b in blocks){if(b is Paragraph p)yield return p;else if(b is Section section){foreach(var p2 in Paragraphs(section.Blocks))yield return p2;}else if(b is Table table){foreach(var row in table.RowGroups.SelectMany(g=>g.Rows))foreach(var cell in row.Cells)foreach(var p3 in Paragraphs(cell.Blocks))yield return p3;}}}
    // Готовит соответствие отображённых элементов адресам оригинала. После новой пагинации индекс
    // используется для навигации в обе стороны.
    private void BuildSynchronizationIndex(){
        toLeft.Clear();toRight.Clear();synchronizedPages.Clear();
        leftOrder=_left.Viewer.Document is FlowDocument left?Paragraphs(left.Blocks).ToArray():[];
        rightOrder=_right.Viewer.Document is FlowDocument right?Paragraphs(right.Blocks).ToArray():[];
        foreach(var p in leftOrder){p.MouseLeftButtonDown-=Source_MouseLeftButtonDown;p.MouseLeftButtonDown+=Source_MouseLeftButtonDown;}
        var leftIndices=leftOrder.Select((p,i)=>(p,i)).ToDictionary(x=>x.p,x=>x.i);
        var rightIndices=rightOrder.Select((p,i)=>(p,i)).ToDictionary(x=>x.p,x=>x.i);
        var reverse=new Dictionary<Paragraph,List<Paragraph>>();
        foreach(var (id,link) in _traceByThesis){
            if(!_right.ParagraphsById.TryGetValue(id,out var p))continue;
            var menu = new System.Windows.Controls.ContextMenu();
            string? role = link.Role switch
            {
                "thesis" => "Тезис", "example" => "Пример", "evidence" => "Доказательство",
                "condition" => "Условие", "definition" => "Определение", "counterargument" => "Возражение", _ => null
            };
            if (role != null || !string.IsNullOrWhiteSpace(link.ClaimNote) || link.SourceEdited)
            {
                var info = new System.Windows.Controls.MenuItem { Header = "О тезисе и его источнике" };
                info.Click += (_,_) => MessageBox.Show(this, string.Join("\n\n", new[] { role, link.ClaimNote,
                    link.SourceEdited ? "Абзац правили вручную. Ссылка ведёт к месту, указанному в исходной версии." : null }
                    .Where(s => !string.IsNullOrWhiteSpace(s))), "О фрагменте");
                menu.Items.Add(info);
            }
            foreach (bool compare in new[] { false, true })
            {
                var item = new System.Windows.Controls.MenuItem { Header = compare ? "Сравнить это место" : "Исправить абзац" };
                item.Click += async (_,_) => { if (ParagraphAction != null) await ParagraphAction(id,compare); };
                menu.Items.Add(item);
            }
            menu.Opened += (_,_) =>
            {
                foreach (var item in menu.Items.Cast<System.Windows.Controls.MenuItem>().TakeLast(2))
                    item.Visibility = ParagraphAction == null ? Visibility.Collapsed : Visibility.Visible;
            };
            p.ContextMenu = menu;
            var targets=link.SourceIds.Where(_traceSourceParagraphs.ContainsKey).Select(s=>_traceSourceParagraphs[s]).Distinct().OrderBy(p=>leftIndices.GetValueOrDefault(p)).ToArray();
            if(targets.Length==0)continue;toLeft[p]=targets;
            foreach(var target in targets){if(!reverse.TryGetValue(target,out var list))reverse[target]=list=[];list.Add(p);}
        }
        foreach(var (p,targets) in reverse)toRight[p]=targets.Distinct().OrderBy(p=>rightIndices.GetValueOrDefault(p)).ToArray();
    }
    private void Source_MouseLeftButtonDown(object sender,MouseButtonEventArgs e){if(sender is Paragraph p&&_traceManifest!=null){SetActive(ReaderSide.Left);SynchronizeParagraph(ReaderSide.Left,p);e.Handled=true;}}
    private void QueueSynchronization(PaneState pane){
        if(_traceManifest==null||pane.Side!=_activeSide||syncing||queued)return;
        queued=true;Dispatcher.BeginInvoke(()=>{queued=false;if(!IsVisible||_traceManifest==null||syncing)return;
            var active=ActivePane;if(synchronizedPages.GetValueOrDefault(active.Side,-1)==active.Viewer.MasterPageNumber)return;var position=GetCurrentPagePosition(active);if(position==null)return;
            var order=active.Side==ReaderSide.Left?leftOrder:rightOrder;
            var paragraph=position.Paragraph??order.FirstOrDefault(p=>p.ContentEnd.CompareTo(position)>=0);
            if(paragraph!=null)SynchronizeParagraph(active.Side,paragraph);
        },DispatcherPriority.Background);
    }
    // Called by page turns, text clicks, contents/search navigation and resize pagination.
    private void SynchronizeParagraph(ReaderSide side,Paragraph anchor){
        if(syncing||_traceManifest==null)return;
        void SelectReview(Paragraph? right)
        {
            var id=reviewFragment==null || right==null ? null :
                _right.ParagraphsById.FirstOrDefault(pair=>ReferenceEquals(pair.Value,right)).Key;
            selectedReviewFragment=id!=null && _traceByThesis.TryGetValue(id,out var trace)? trace.FragmentId:null;
            SemanticReview.IsEnabled=selectedReviewFragment!=null;
        }
        SelectReview(side==ReaderSide.Right ? anchor : null);
        synchronizedPages[side]=CurrentPage(side);
        var map=side==ReaderSide.Left?toRight:toLeft;var sourceOrder=side==ReaderSide.Left?leftOrder:rightOrder;
        var target=side==ReaderSide.Left?_right:_left;bool approximate=false;
        if(!map.TryGetValue(anchor,out var targets)){
            if(map.Count==0){SynchronizationStatus="Для этого текста нет подтверждённых связей с оригиналом. Синхронизация недоступна.";return;}
            int index=Array.IndexOf(sourceOrder,anchor);
            // Cover and title pages stay together; do not mistake them for omitted prose.
            var sourcePane=side==ReaderSide.Left?_left:_right;
            if(ReferenceEquals(anchor,sourcePane.BookTitleParagraph)||ReferenceEquals(anchor,sourcePane.AuthorParagraph)){
                syncing=true;try{target.Viewer.FirstPage();ClearTraceHighlights();SynchronizationStatus="Оригинал слева · пересказ справа. Синхронизация по содержанию.";}finally{syncing=false;}return;
            }
            var nearest=sourceOrder.Select((p,i)=>(Paragraph:p,Index:i)).Where(x=>map.ContainsKey(x.Paragraph)).MinBy(x=>Math.Abs(x.Index-index));
            targets=map[nearest.Paragraph];approximate=true;
        }
        syncing=true;
        try{
            ClearTraceHighlights();Highlight(anchor,Color.FromRgb(80,55,20),Color.FromRgb(255,232,179));
            foreach(var p in targets)Highlight(p,Color.FromRgb(85,35,70),Color.FromRgb(255,232,179));
            var destination=targets[0];LastSynchronizationTarget=target.ParagraphsById.FirstOrDefault(p=>ReferenceEquals(p.Value,destination)).Key;
            if (side==ReaderSide.Left && !approximate) SelectReview(destination);
            if(target.Viewer.Document is IDocumentPaginatorSource document&&document.DocumentPaginator is DynamicDocumentPaginator paginator){
                int page=paginator.GetPageNumber(destination.ContentStart)+1;
                if(page>0&&target.Viewer.MasterPageNumber!=page)target.Viewer.GoToPage(page);
            }
            SynchronizationStatus=approximate?(side==ReaderSide.Left?"Этот участок пропущен в пересказе: показан ближайший связанный фрагмент.":"У абзаца нет подтверждённой ссылки: показан ближайший связанный фрагмент оригинала."):
                $"Связь по содержанию · связанных фрагментов: {targets.Length}. Слева — оригинал, справа — пересказ.";
        }finally{syncing=false;}
    }
    public bool NavigateToAnchor(ReaderSide side,string id){
        var pane=side==ReaderSide.Left?_left:_right;if(!pane.ParagraphsById.TryGetValue(id,out var p))return false;
        SetActive(side);if(pane.Viewer.Document is IDocumentPaginatorSource doc&&doc.DocumentPaginator is DynamicDocumentPaginator paginator)pane.Viewer.GoToPage(paginator.GetPageNumber(p.ContentStart)+1);
        SynchronizeParagraph(side,p);return true;
    }
    private void LeftPage_MouseWheel(object sender,MouseWheelEventArgs e){TurnPage(ReaderSide.Left,e.Delta<0);e.Handled=true;}
    private void RightPage_MouseWheel(object sender,MouseWheelEventArgs e){TurnPage(ReaderSide.Right,e.Delta<0);e.Handled=true;}
    public void TurnPage(ReaderSide side,bool forward){SetActive(side);var viewer=ActivePane.Viewer;if(forward)viewer.NextPage();else viewer.PreviousPage();}
}
