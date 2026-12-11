// Открывает выбранный этап научпопа рядом с оригиналом. Выбор строки таблицы переводится в выделение
// источника и список свидетельств.

using System.Text;

namespace BookForm;

// Source offsets always address the imported immutable component, never displayed labels.
public sealed class NonfictionReaderForm:Form
{
    readonly BookDocument book;readonly NonfictionDocument document;
    readonly NonfictionClaim[] reading;
    readonly RichTextBox original=new(){Dock=DockStyle.Fill,ReadOnly=true,HideSelection=false,Font=new("Georgia",12),BackColor=Color.FromArgb(255,253,247)};
    readonly RichTextBox exposition=new(){Dock=DockStyle.Fill,ReadOnly=true,Font=new("Georgia",12),BackColor=Color.FromArgb(255,253,247)};
    readonly RichTextBox shortReading=new(){Dock=DockStyle.Fill,ReadOnly=true,Font=new("Georgia",12),BackColor=Color.FromArgb(255,253,247)};
    readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    readonly TabPage shortTab=new("Короткое чтение"),textTab=new("Связное изложение");
    readonly DataGridView evidence=Grid(),theses=Grid(),relations=Grid();
    readonly ComboBox component=new(){Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList};
    readonly Label status=new(){Dock=DockStyle.Bottom,Height=48,Padding=new(6),AutoEllipsis=true};
    sealed record ReadingSpan(int Start,int End,NonfictionBlock Block,string[] Sources);
    readonly List<ReadingSpan> positions=[],shortPositions=[];
    readonly Dictionary<string,(int Start,int Length)> sourceSpans=[];
    internal string? SelectedSourceId {get;private set;}
    internal string SelectedOriginal=>original.SelectedText;
    static DataGridView Grid()=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=false,RowHeadersVisible=false,AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders,DefaultCellStyle=new(){WrapMode=DataGridViewTriState.True}};
    public NonfictionReaderForm(BookDocument book, NonfictionDocument document) : this(book, document, null, true) { }

    internal NonfictionReaderForm(BookDocument book, NonfictionDocument document, NonfictionWorkStage? stage, bool hasSnapshot)
    {
        if(document.BookId!=ResultStore.BookId(book)||document.SourceHash!=NonfictionSourceIndex.Fingerprint(book))throw new InvalidDataException("Тезисы относятся к другой редакции оригинала.");
        NonfictionSourceIndex.Validate(book,document.Sources);this.book=book;this.document=document;
        Text=book.Title+(stage.HasValue ? " — " + NonfictionWork.Label(stage.Value) : " — тезисы и источники");Size=new(1400,900);MinimumSize=new(900,650);StartPosition=FormStartPosition.CenterParent;
        var split=new SplitContainer{Dock=DockStyle.Fill,Size=new(1380,850),SplitterDistance=600,Panel1MinSize=280,Panel2MinSize=400};Controls.Add(split);Controls.Add(status);
        var projected=Nonfiction.Project(document,book.Text.Length);
        if (stage.HasValue)
            Controls.Add(new Label
            {
                Dock = DockStyle.Top, Height = 38, Padding = new(6), BackColor = Color.FromArgb(231, 240, 234),
                Text = $"Слева — оригинал. Справа — {NonfictionWork.Label(stage.Value).ToLowerInvariant()}."
            });
        else if(!Nonfiction.Ready(projected))Controls.Add(new Label{Dock=DockStyle.Top,Height=52,Padding=new(6),
            BackColor=Color.FromArgb(255,236,202),Text=document.Policy==Nonfiction.GraphPolicy
                ? "Архив прежней обработки. Для проверенных смысловых частей запустите новую обработку книги."
                : "Черновик. "+string.Join(" ",projected.Warnings.Take(2)),AutoEllipsis=true});
        component.Items.AddRange(["Основной текст","Примечания"]);component.SelectedIndexChanged+=(_,_)=>RenderOriginal();
        split.Panel1.Controls.Add(original);split.Panel1.Controls.Add(component);component.SelectedIndex=0;
        var right=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Size=new(760,850),SplitterDistance=570};split.Panel2.Controls.Add(right);
        right.Panel1.Controls.Add(tabs);right.Panel2.Controls.Add(evidence);
        bool hasShortReading=stage == null && Nonfiction.HasShortReading(document);
        if(stage.HasValue) textTab.Text = "Рабочий материал";
        if(hasShortReading){
            shortTab.Controls.Add(shortReading);
            shortTab.Controls.Add(new Label{Dock=DockStyle.Top,AutoSize=true,Padding=new(6),Text=document.SemanticParts == null ? "Основные тезисы и опоры для чтения подряд." : "Проверенные тезисы. Подводки, примеры и оговорки доступны в полном изложении."});
            tabs.TabPages.Add(shortTab);
        }
        textTab.Controls.Add(exposition);var thesisTab=new TabPage("Полный реестр тезисов");thesisTab.Controls.Add(theses);var graphTab=new TabPage("Аргументы и связи");graphTab.Controls.Add(relations);tabs.TabPages.AddRange([textTab,thesisTab,graphTab]);
        tabs.SelectedTab=hasShortReading?shortTab:textTab;
        evidence.Columns.Add("address","Адрес оригинала");evidence.Columns.Add("quote","Точный фрагмент");evidence.Columns[1].FillWeight=250;
        theses.Columns.Add("id","Тезис");theses.Columns.Add("text","Полная формулировка");theses.Columns.Add("stance","Статус");theses.Columns[1].FillWeight=350;
        relations.Columns.Add("type","Связь");relations.Columns.Add("from","Совместные основания");relations.Columns.Add("to","Заключение");relations.Columns.Add("why","Почему связаны");relations.Columns[3].FillWeight=240;
        reading=Nonfiction.ReadingClaims(document);var numbers=reading.Select((c,i)=>(c.Id,Number:"Т"+(i+1))).ToDictionary(x=>x.Id,x=>x.Number);
        var thesisRows=reading.Select(c=>{
            var row=new DataGridViewRow{Tag=c.Evidence};
            row.CreateCells(theses,numbers[c.Id],c.Text,Stance(c.Stance));
            return row;
        }).ToArray();
        if(thesisRows.Length>0)theses.Rows.AddRange(thesisRows);
        foreach(var a in Nonfiction.ReadingArguments(document)){int n=relations.Rows.Add((a.Origin=="local-editor"?"Версия редактора · ":a.Origin=="saved-audit"?"Проверено ранее · ":"")+Nonfiction.RelationLabel(a.Kind),string.Join(" + ",a.Premises.Select(id=>numbers[id])),numbers[a.Conclusion],a.Reason+(a.Conditions.Length>0?" Условия: "+a.Conditions:""));relations.Rows[n].Tag=a.Evidence;}
        if (hasShortReading && document.SemanticParts == null)
        {
            var canonical=Nonfiction.Canonical(document);
            foreach (var link in NonfictionEvidenceLinks.Build(document))
            {
                int row=relations.Rows.Add("Внутри фрагмента · "+Nonfiction.RelationLabel(link.Kind),link.From,link.To,numbers[canonical[link.Claim]]);
                relations.Rows[row].Tag=link.Evidence;
            }
        }
        TabPage? domainTab = null;
        DataGridView? domain = null;
        TabPage? sourceIndexTab = null;
        DataGridView? sourceIndex = null;
        TabPage? partsTab = null;
        DataGridView? partsGrid = null;
        if (document.SemanticParts is { } parts)
        {
            partsGrid = Grid();
            partsGrid.Columns.Add("range", "Абзацы оригинала");
            partsGrid.Columns.Add("state", "Состояние");
            partsGrid.Columns.Add("meaning", "Смысловая часть");
            partsGrid.Columns[2].FillWeight = 260;
            if (stage.HasValue) partsGrid.Columns.Add("reason", "Основание или замечание");
            foreach (var p in parts)
            {
                var state = p.Status switch
                {
                    "accepted" => "Проверена",
                    "no-thesis" => "Подводка или контекст",
                    "boundary-unresolved" => "Граница требует сверки",
                    "prepared" when stage is NonfictionWorkStage.Index or NonfictionWorkStage.Parts => "Выделена",
                    "draft" => "Черновик тезисов",
                    _ => "Требуется смысловой разбор"
                };
                int row = partsGrid.Rows.Add((p.Component == "notes" ? "Примечания · " : "") +
                    $"{p.FirstParagraph}–{p.LastParagraph}", state, p.Focus ?? p.Section);
                partsGrid.Rows[row].Tag = p.Sources;
                partsGrid.Rows[row].Cells[2].ToolTipText = p.Review ?? p.BoundaryReason;
                if (stage.HasValue)
                    partsGrid.Rows[row].Cells[3].Value = stage is NonfictionWorkStage.Index or NonfictionWorkStage.Parts
                        ? p.BoundaryReason : p.Review ?? p.BoundaryReason;
                foreach (var detail in p.Details ?? [])
                {
                    if (detail.Claims.Length == 0) continue;
                    int edge = relations.Rows.Add(DetailLabel(detail.Role), detail.Voice,
                        string.Join(", ", detail.Claims.Select(id => numbers[id])), detail.Reason);
                    relations.Rows[edge].Tag = detail.Sources;
                }
            }
            partsTab = new("Смысловые части");
            partsTab.Controls.Add(partsGrid);
            tabs.TabPages.Add(partsTab);
            if (partsGrid.Rows.Count > 0) partsGrid.CurrentCell = partsGrid[0, 0];
            partsGrid.CurrentCellChanged += (_, _) => { if (tabs.SelectedTab == partsTab) TabSources(); };
            if (reading.Length == 0) tabs.SelectedTab = partsTab;
        }

        if (document.Graphs is {} graphs)
        {
            domain = Grid();
            domain.Columns.Add("term", "Понятие");
            domain.Columns.Add("relation", "Отношение или употребление");
            domain.Columns[1].FillWeight = 220;
            foreach (var fact in graphs.Relations)
            {
                int row = domain.Rows.Add(fact.Subject, fact.Predicate + " " + fact.Object);
                domain.Rows[row].Tag = fact.Sources;
            }
            foreach (var concept in graphs.Concepts)
            {
                int row = domain.Rows.Add(concept.Term, $"Упоминаний в тезисах — {concept.Claims.Length}");
                domain.Rows[row].Tag = concept.Sources;
            }
            domainTab = new TabPage("Понятия");
            domainTab.Controls.Add(domain);
            tabs.TabPages.Add(domainTab);
            domain.CurrentCellChanged += (_, _) => { if (tabs.SelectedTab == domainTab) TabSources(); };
        }
        if (stage == NonfictionWorkStage.Index && hasSnapshot)
        {
            sourceIndex = Grid();
            sourceIndex.VirtualMode = true;
            sourceIndex.Columns.Add("address", "Адрес");
            sourceIndex.Columns.Add("text", "Индексированный оригинал");
            sourceIndex.Columns[1].FillWeight = 300;
            sourceIndex.CellValueNeeded += (_, e) =>
            {
                var source = document.Sources[e.RowIndex];
                e.Value = e.ColumnIndex == 0 ? Nonfiction.SourceLabel(source) : source.Text.Trim();
            };
            sourceIndex.RowCount = document.Sources.Length;
            if (document.Sources.Length > 0) sourceIndex.CurrentCell = sourceIndex[0, 0];
            sourceIndexTab = new("Индекс оригинала");
            sourceIndexTab.Controls.Add(sourceIndex);
            tabs.TabPages.Insert(0, sourceIndexTab);
        }
        var renderer=new NonfictionRenderer(document);
        Render(exposition,document.Passages.SelectMany(p=>p.Blocks),positions,renderer);
        if(hasShortReading)Render(shortReading,NonfictionReadingRoute.Blocks(document),shortPositions,renderer);
        if (stage.HasValue)
        {
            if (!hasSnapshot)
            {
                exposition.Text = "Для выбранного этапа пока нет сохранённого материала.";
                tabs.SelectedTab = textTab;
            }
            else if (sourceIndexTab != null) tabs.SelectedTab = sourceIndexTab;
            else if (partsTab != null && (stage == NonfictionWorkStage.Parts || positions.Count == 0)) tabs.SelectedTab = partsTab;
            else tabs.SelectedTab = textTab;
        }
        void DisplayReadingSource(RichTextBox view,List<ReadingSpan> spans){
            var item=spans.FirstOrDefault(p=>view.SelectionStart>=p.Start&&view.SelectionStart<p.End);
            if(item!=null)ShowSources(item.Sources);
        }
        void TabSources(){
            if(tabs.SelectedTab==sourceIndexTab && sourceIndex?.CurrentCell is { } sourceCell)
                ShowSources([document.Sources[sourceCell.RowIndex].Id]);
            else if(tabs.SelectedTab==shortTab)DisplayReadingSource(shortReading,shortPositions);
            else if(tabs.SelectedTab==textTab)DisplayReadingSource(exposition,positions);
            else if(tabs.SelectedTab==thesisTab&&theses.CurrentRow?.Tag is string[] thesisSources)ShowSources(thesisSources);
            else if(tabs.SelectedTab==graphTab&&relations.CurrentRow?.Tag is string[] argumentSources)ShowSources(argumentSources);
            else if(tabs.SelectedTab==partsTab&&partsGrid?.CurrentRow?.Tag is string[] partSources)ShowSources(partSources.Take(12));
            else if(tabs.SelectedTab==domainTab&&domain?.CurrentRow?.Tag is string[] termSources)ShowSources(termSources);
        }
        shortReading.SelectionChanged+=(_,_)=>{if(tabs.SelectedTab==shortTab)DisplayReadingSource(shortReading,shortPositions);};
        exposition.SelectionChanged+=(_,_)=>{if(tabs.SelectedTab==textTab)DisplayReadingSource(exposition,positions);};
        tabs.SelectedIndexChanged+=(_,_)=>TabSources();
        if (sourceIndex != null)
            sourceIndex.RowEnter += (_, e) =>
            {
                if (tabs.SelectedTab == sourceIndexTab && e.RowIndex >= 0)
                    ShowSources([document.Sources[e.RowIndex].Id]);
            };
        theses.CurrentCellChanged+=(_,_)=>{if(tabs.SelectedTab==thesisTab)TabSources();};relations.CurrentCellChanged+=(_,_)=>{if(tabs.SelectedTab==graphTab)TabSources();};
        evidence.CurrentCellChanged+=(_,_)=>{if(evidence.CurrentRow?.Tag is NonfictionSource s)SelectSource(s.Id);};
        original.MouseUp+=(_,_)=>{int offset=original.SelectionStart;var source=sourceSpans.FirstOrDefault(s=>offset>=s.Value.Start&&offset<s.Value.Start+s.Value.Length);if(source.Key!=null)NavigateFromSource(source.Key);};
        status.Text="Выберите тезис или связь. В таблице появятся исходные фрагменты. Выбор строки выделяет текст слева.";
        TabSources();
        if(stage == null && document.Limitations.Length>0)status.Text="Черновик: "+string.Join(" ",document.Limitations);
        else if (stage is NonfictionWorkStage.Draft or NonfictionWorkStage.Review && document.Limitations.Length > 0)
            status.Text = document.Limitations[0];
    }
    private static string DetailLabel(string role) => role switch
    {
        "example" => "Пример", "evidence" => "Обоснование", "mechanism" => "Механизм",
        "condition" => "Условие", "caveat" => "Оговорка", "objection" => "Возражение",
        "answer" => "Ответ", "definition" => "Определение", "context" => "Контекст",
        "transition" => "Подводка", _ => role
    };

    void RenderOriginal()
    {
        BookRichText.Render(original,book,component.SelectedIndex==1);
        sourceSpans.Clear();
        string displayed = original.Text;
        int seek = 0;
        foreach (var source in document.Sources.Where(s => s.Component == (component.SelectedIndex == 1 ? "notes" : "body")))
        {
            string text = source.Text.ReplaceLineEndings("\n").TrimEnd('\n');
            int start = displayed.IndexOf(text, seek, StringComparison.Ordinal);
            if (start < 0) continue;
            int length = text.Length;
            // Include the source terminator when it is present in the rendered text.
            if (source.Text.EndsWith('\n') && start + length < displayed.Length && displayed[start + length] == '\n')
                length++;
            sourceSpans[source.Id] = (start, length);
            seek = start + length;
        }
    }
    internal static string FormatBlocks(IEnumerable<(string Group, string Role, string Text)> entries)
    {
        var formatted=new StringBuilder(@"{\rtf1\ansi\deff0\uc1{\fonttbl{\f0 Georgia;}}{\colortbl;\red0\green0\blue0;\red48\green88\blue105;\red66\green89\blue50;\red95\green66\blue109;\red124\green57\blue46;}\f0\fs24 ");
        string? previous=null;
        foreach(var (group,role,value) in entries){
            if(previous!=null)
            {
                formatted.Append(@"\par\par ");
                if(previous!=group){formatted.Append(@"\pard\qc\cf1\fs16 ");BookFormatting.AppendRtfText(formatted,"────────");formatted.Append(@"\par\par ");}
            }
            previous=group;
            string text=value.ReplaceLineEndings("\n");
            int color=role=="thesis"?1:ReaderThesisLayout.BeforeThesis(role)?2:role=="example"?3:role is "condition" or "caveat" or "objection"?5:4;
            formatted.Append(@"\pard\ql {\cf").Append(color).Append(role=="thesis"?@"\b\fs28 ":@"\b0\fs24 ");
            BookFormatting.AppendRtfText(formatted,text);
            formatted.Append('}');
        }
        return formatted.Append('}').ToString();
    }
    void Render(RichTextBox view,IEnumerable<NonfictionBlock> blocks,List<ReadingSpan> spans,NonfictionRenderer renderer)
    {
        var rows=blocks.ToArray();
        var groups=document.Passages.SelectMany(ReaderThesisLayout.Blocks).ToDictionary(r=>r.Block.Id,r=>r.Group);
        view.Rtf=FormatBlocks(rows.Select(b=>(groups.GetValueOrDefault(b.Id,b.Id),b.DetailRole??b.Kind,renderer.Paragraph(b).Text)));
        spans.Clear();int offset=0;
        foreach(var block in rows)
        {
            var p=renderer.Paragraph(block);int at=view.Text.IndexOf(p.Text,offset,StringComparison.Ordinal);
            if(at<0)throw new InvalidDataException("Форматированный текст потерял привязку к оригиналу.");
            spans.Add(new(at,at+p.Text.Length,block,p.Sources));offset=at+p.Text.Length;
        }
        view.Select(0,0);
    }
    internal void ShowSources(IEnumerable<string> ids){var set=ids.ToHashSet();evidence.Rows.Clear();foreach(var s in document.Sources.Where(s=>set.Contains(s.Id))){int n=evidence.Rows.Add(Nonfiction.SourceLabel(s),s.Text);evidence.Rows[n].Tag=s;}if(evidence.Rows.Count>0){evidence.CurrentCell=evidence.Rows[0].Cells[0];SelectSource(((NonfictionSource)evidence.Rows[0].Tag!).Id);}}
    internal void SelectSource(string id)
    {
        var source = document.Sources.Single(s => s.Id == id);
        int page = source.Component == "notes" ? 1 : 0;
        if (component.SelectedIndex != page) component.SelectedIndex = page;
        if(!sourceSpans.TryGetValue(id,out var span))return;
        original.Select(span.Start, 0);
        original.ScrollToCaret();
        original.Select(span.Start, span.Length);
        SelectedSourceId = id;
        status.Text = Nonfiction.SourceLabel(source) + $" · Связанных фрагментов: {evidence.Rows.Count}. Каждый фрагмент можно выбрать в таблице справа.";
    }
    internal void NavigateFromSource(string id){
        var associated=reading.Select((c,i)=>(Claim:c,Index:i)).Where(x=>x.Claim.Evidence.Contains(id)).ToArray();
        if(associated.Length>0)theses.CurrentCell=theses.Rows[associated[0].Index].Cells[0];
        var ids=associated.Select(x=>x.Claim.Id).ToHashSet();
        bool Matches(ReadingSpan span)=>span.Block.Kind=="thesis"&&span.Block.Claims.Any(ids.Contains);
        ReadingSpan? Find(List<ReadingSpan> spans)=>spans.FirstOrDefault(Matches)??spans.FirstOrDefault(span=>span.Sources.Contains(id));
        var target=tabs.SelectedTab==shortTab?Find(shortPositions):null;
        var view=shortReading;
        if(target==null){target=Find(positions);view=exposition;if(target!=null&&tabs.SelectedTab==shortTab)tabs.SelectedTab=textTab;}
        if(target!=null){view.Select(target.Start,target.End-target.Start);view.ScrollToCaret();}
        ShowSources(associated.SelectMany(x=>x.Claim.Evidence).Concat(target?.Sources??[]).Append(id));SelectSource(id);
        status.Text=associated.Length>0?"Связанные тезисы — "+string.Join(", ",associated.Select(x=>"Т"+(x.Index+1)))+"."
            :target!=null?"Показан связанный фрагмент изложения.":"Роль этого фрагмента сохранена в учёте оригинала.";
    }
    static string Stance(string s)=>s switch{"author"=>"Автор утверждает","reported"=>"Чужая позиция","rejected"=>"Опровергается","hypothetical"=>"Предположение",_=>"Неопределённо"};
    static string Relation(string s)=>s switch{"supports"=>"Поддерживает","challenges"=>"Возражает","qualifies"=>"Ограничивает","causes"=>"Причинная связь","correlates"=>"Корреляция","requires_definition"=>"Нужно определение","contrasts"=>"Сопоставление",_=>s};
}
