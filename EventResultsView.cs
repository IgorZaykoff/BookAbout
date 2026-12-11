namespace BookForm;

public sealed class EventResultsView : UserControl
{
    private readonly RelationsGraphView drawing=new(){Dock=DockStyle.Fill,AccessibleName="Граф событий"};
    private readonly TabControl tabs=new(){Dock=DockStyle.Fill,Margin=Padding.Empty};
    private readonly DataGridView events=Grid(),links=Grid(),identities=Grid(),evidence=Grid();
    private readonly PagedIndex eventPages,linkPages,identityPages,evidencePages;
    private BookEvent[] eventRows=[];private EventIdentity[] identityRows=[];private KinshipCitation[] evidenceRows=[];
    private readonly TextBox details=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    private readonly TextBox understanding=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    private readonly Label summary=new(){Dock=DockStyle.Fill,AutoEllipsis=true};
    private readonly ToolTip tips=new();
    private readonly CheckBox shared=new(){Text="Общие участники",AutoSize=true};
    private readonly ComboBox participant=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=170};
    private readonly ComboBox linkType=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=145};
    private EventGraph? graph;private KinshipGraph? people;private BookDocument? book;private EventLink[] displayed=[];private bool refreshing;
    public event Action<KinshipCitation>? CitationSelected;
    public event Action<string?>? SelectedEventChanged;
    public event Action<string>? CharacterRequested;
    private string? selectedEventId;
    private sealed record Option(string Id,string Label){public override string ToString()=>Label;}
    private static DataGridView Grid()=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,MultiSelect=false,
        SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,BackgroundColor=Color.White};
    private static void Columns(DataGridView grid,params string[] labels){foreach(var label in labels){int n=grid.Columns.Add("c"+grid.Columns.Count,label);grid.Columns[n].SortMode=DataGridViewColumnSortMode.NotSortable;}}
    public EventResultsView()
    {
        Columns(events,"В рассказе","Событие","Статус","Время события","Участники");
        Columns(links,"От события","Связь","К событию","Основание");Columns(identities,"Событие А","Событие Б","Решение","Основание");
        Columns(evidence,"Чанк","Абзац","Предложение","Цитата");evidence.Columns[3].FillWeight=350;
        foreach(var (label,control) in new(string,Control)[]{("Граф",drawing),("События",events),("Связи",links),("Повторные упоминания",identities),("Общая картина",understanding)})
        {var tab=new TabPage(label);tab.Controls.Add(control);tabs.TabPages.Add(tab);}
        eventPages=new(tabs.TabPages[1],events);linkPages=new(tabs.TabPages[2],links);identityPages=new(tabs.TabPages[3],identities);
        var evidenceHost=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};evidenceHost.Controls.Add(evidence);evidencePages=new(evidenceHost,evidence);
        events.RowsAdded+=(_,e)=>{for(int row=e.RowIndex;row<e.RowIndex+e.RowCount;row++)if(events.Rows[row].Tag is int i&&i<eventRows.Length)events.Rows[row].Cells[1].ToolTipText=eventRows[i].Id+": "+eventRows[i].Summary;};
        var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true,AutoScroll=true};
        void Button(string name,Action action,int width){var b=new Button{Text=name,Width=width,Height=26};b.Click+=(_,_)=>action();bar.Controls.Add(b);}
        Button("Вписать",drawing.Fit,70);Button("+",()=>drawing.ZoomBy(1.25f),30);Button("−",()=>drawing.ZoomBy(.8f),30);Button("Развернуть",Expand,95);
        bar.Controls.AddRange([linkType,shared,participant]);
        linkType.Items.Add(new Option("","Все связи событий"));foreach(var type in EventProtocol.Types)linkType.Items.Add(new Option(type,EventProtocol.TypeLabel(type)));linkType.SelectedIndex=0;
        participant.Items.Add(new Option("","Все основные герои"));participant.SelectedIndex=0;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5};
        layout.RowStyles.Add(new(SizeType.Absolute,36));layout.RowStyles.Add(new(SizeType.Absolute,64));layout.RowStyles.Add(new(SizeType.Percent,57));layout.RowStyles.Add(new(SizeType.Percent,43));layout.RowStyles.Add(new(SizeType.Absolute,32));
        layout.Controls.Add(summary,0,0);layout.Controls.Add(bar,0,1);layout.Controls.Add(tabs,0,2);layout.Controls.Add(evidenceHost,0,3);layout.Controls.Add(details,0,4);Controls.Add(layout);
        shared.CheckedChanged+=(_,_)=>RefreshGraph();participant.SelectedIndexChanged+=(_,_)=>RefreshGraph();linkType.SelectedIndexChanged+=(_,_)=>RefreshGraph();
        drawing.RelationSelected+=SelectLink;drawing.NodeSelected+=SelectEvent;
        events.CurrentCellChanged+=(_,_)=>{if(!refreshing&&tabs.SelectedIndex==1&&Selected(eventPages,eventRows) is {} e)SelectEvent(e.Id);};
        links.CurrentCellChanged+=(_,_)=>{if(!refreshing&&tabs.SelectedIndex==2&&Selected(linkPages,displayed) is {} l)SelectLink(l.Id);};
        identities.CurrentCellChanged+=(_,_)=>{if(!refreshing&&tabs.SelectedIndex==3){selectedEventId=null;SelectedEventChanged?.Invoke(null);if(Selected(identityPages,identityRows) is {} d)ShowEvidence(d.Evidence,Outcome(d.Outcome)+": "+d.Reason);}};
        evidence.CurrentCellChanged+=(_,_)=>{if(!refreshing&&Selected(evidencePages,evidenceRows) is {} c)CitationSelected?.Invoke(c);};
        tabs.SelectedIndexChanged+=(_,_)=>{if(tabs.SelectedIndex==0)drawing.Fit();else if(tabs.SelectedIndex==1&&Selected(eventPages,eventRows) is {} e)SelectEvent(e.Id);else if(tabs.SelectedIndex==2&&Selected(linkPages,displayed) is {} l)SelectLink(l.Id);else if(tabs.SelectedIndex==3){selectedEventId=null;SelectedEventChanged?.Invoke(null);if(Selected(identityPages,identityRows) is {} d)ShowEvidence(d.Evidence,Outcome(d.Outcome)+": "+d.Reason);}};
        summary.Text="Завершите анализ персонажей, затем нажмите «Определить события».";
    }
    public void SetData(EventGraph? value,KinshipGraph? characters,BookDocument? source)
    {
        if(graph?.BookId!=value?.BookId||value==null)selectedEventId=null;
        graph=value;people=characters;book=source;refreshing=true;
        string selected=(participant.SelectedItem as Option)?.Id??"";participant.Items.Clear();participant.Items.Add(new Option("","Все основные герои"));
        if(people!=null)foreach(var person in people.Characters.OrderBy(p=>p.Name))participant.Items.Add(new Option(person.Id,person.Name));
        participant.SelectedIndex=Math.Max(0,participant.Items.Cast<Option>().ToList().FindIndex(o=>o.Id==selected));refreshing=false;RefreshGraph();
        if(value==null)SelectedEventChanged?.Invoke(null);
    }
    private void RefreshGraph()
    {
        if(refreshing)return;refreshing=true;
        try
        {
            evidenceRows=[];evidencePages.Reset(0,_=>[]);details.Clear();understanding.Clear();
            if(graph==null||people==null){
                eventRows=[];displayed=[];identityRows=[];
                eventPages.Reset(0,_=>[]);linkPages.Reset(0,_=>[]);identityPages.Reset(0,_=>[]);
                drawing.SetGraph(null);summary.Text="Завершите анализ персонажей, затем нажмите «Определить события».";return;
            }
            string type=(linkType.SelectedItem as Option)?.Id??"",id=(participant.SelectedItem as Option)?.Id??"";
            var ids=id.Length>0?new[]{id}:people.Importance.Where(i=>i.Status=="main").Select(i=>i.CharacterId).ToArray();
            displayed=graph.Links.Where(l=>type.Length==0||l.Type==type).Concat(shared.Checked?EventMemory.ParticipantLinks(graph,ids):[]).ToArray();
            drawing.SetGraph(EventMemory.Projection(graph,people,displayed));
            eventRows=graph.Events.OrderBy(e=>e.NarrativePosition).ToArray();identityRows=graph.Identities;
            eventPages.Reset(eventRows.Length,i=>{var e=eventRows[i];return [i+1,e.Title,EventProtocol.StatusLabel(e.Status),e.Time,string.Join(", ",e.Participants.Select(p=>Person(p.PersonId,p.Designation)).Distinct())];});
            linkPages.Reset(displayed.Length,i=>{var l=displayed[i];return [EventTitle(l.From),EventProtocol.TypeLabel(l.Type),EventTitle(l.To),l.Type=="participant"?SharedReason(l):l.Reason];});
            identityPages.Reset(identityRows.Length,i=>{var d=identityRows[i];return [EventTitle(d.Left),EventTitle(d.Right),Outcome(d.Outcome),d.Reason];});
            summary.Text=$"{(graph.Complete?"Завершено":"Частичный результат")}: {graph.Completed}/{graph.Total} порций · Событий: {graph.Events.Length} · Смысловых связей: {graph.Links.Length}"+
                $"\nПорядок строк — порядок упоминания, не хронология. Замечаний: {graph.Warnings.Length}.";
            if(graph.Understanding is {} map){
                understanding.Text=string.Join(Environment.NewLine+Environment.NewLine,
                    new[]{"Общая интерпретация (выводы модели, не первоисточник)",map.Summary}
                    .Concat(map.Conclusions.Select(c=>c.Claim))
                    .Concat(map.Questions.Select(q=>{
                        var answer=map.Checks.FirstOrDefault(c=>c.QuestionId==q.Id);
                        return q.Question+Environment.NewLine+"Зачем проверять: "+q.Consequence+Environment.NewLine+
                            "Варианты: "+q.AlternativeA+" / "+q.AlternativeB+Environment.NewLine+
                            (answer==null?"Ответ не получен.":(answer.Status=="resolved"?"Вывод: ":"Неоднозначность сохранена: ")+answer.Answer+Environment.NewLine+answer.EffectOnInterpretation);
                    })));
                summary.Text+=$" Общая картина: {map.CoveredWorks.Length} порций; существенных вопросов: {map.Questions.Length}.";
            }else understanding.Text=graph.Complete?"Сохранённый анализ завершён по прежней схеме. Повторное обращение к модели не выполнялось.":"Общая картина будет составлена после чтения всех порций, включая финал. Мелкие попарные проверки не выполняются.";
            tips.SetToolTip(summary,string.Join(Environment.NewLine,graph.Warnings));
        }
        finally{refreshing=false;}
        if(selectedEventId is {} chosen && graph?.Events.Any(e=>e.Id==EventReducer.Canon(graph,chosen))==true)SelectEvent(EventReducer.Canon(graph,chosen));
        else {selectedEventId=null;SelectedEventChanged?.Invoke(null);}
    }
    private static T? Selected<T>(PagedIndex pages,T[] rows) where T:class => pages.SelectedIndex is int i&&i>=0&&i<rows.Length?rows[i]:null;
    private void SelectRow(PagedIndex pages,int index)
    {
        if(pages.SelectedIndex==index)return;
        bool wasRefreshing=refreshing;refreshing=true;
        try{pages.Select(index);}finally{refreshing=wasRefreshing;}
    }
    private string Person(string id,string fallback)=>people?.Characters.FirstOrDefault(p=>p.Id==id)?.Name??(fallback.Length>0?fallback:"Участник не определён");
    private string EventTitle(string id)=>graph?.Events.FirstOrDefault(e=>e.Id==EventReducer.Canon(graph,id))?.Title??id;
    private string SharedReason(EventLink link)=>"Общие участники: "+string.Join(", ",link.Reason.Split(", ").Select(id=>Person(id,id)))+". Соседние события выбранного участника по порядку первого упоминания; причинность и хронология этим не утверждаются.";
    private static string Outcome(string value)=>value switch{"merged"=>"Одно событие","different"=>"Разные события","uncertain"=>"Неоднозначно","conflict"=>"Противоречие","missing-evidence"=>"Нет основания",_=>value};
    private static string Role(string value)=>value switch{"initiator"=>"инициатор","recipient"=>"адресат","witness"=>"свидетель","affected"=>"затронут событием","helper"=>"помощник","opponent"=>"противник",_=>"участник"};
    public void SelectEvent(string id)
    {
        int index=Array.FindIndex(eventRows,e=>e.Id==id);if(index<0)return;
        var e=eventRows[index];selectedEventId=id;SelectRow(eventPages,index);drawing.SelectNode(id);
        ShowEvidence(EventEvidence.All(e),$"{e.Id}. {e.Title}\n{e.Summary}\n{EventProtocol.StatusLabel(e.Status)}; время: {(e.Time.Length>0?e.Time:"не определено")}. Упоминания: {string.Join(", ",e.Mentions.Select(m=>EventProtocol.PresentationLabel(m.Presentation)).Distinct())}.\n"+
            string.Join("; ",e.Participants.Select(p=>Person(p.PersonId,p.Designation)+" — "+Role(p.Role))));
        SelectedEventChanged?.Invoke(id);
    }
    public void OpenUnderstanding()=>tabs.SelectedIndex=4;
    public void OpenEvent(string id){tabs.SelectedIndex=0;SelectEvent(id);drawing.Fit();}
    public void SelectLink(string id)
    {
        int index=Array.FindIndex(displayed,l=>l.Id==id);if(index<0)return;
        var l=displayed[index];SelectRow(linkPages,index);selectedEventId=null;SelectedEventChanged?.Invoke(null);drawing.SelectRelation(id);
        ShowEvidence(l.Evidence,$"{EventTitle(l.From)} — {EventProtocol.TypeLabel(l.Type)} — {EventTitle(l.To)}\n"+
            (l.Type=="participant"?SharedReason(l):(l.Certainty=="ambiguous"?"Вывод модели, неоднозначно. ":"Прямое сообщение по оценке модели. ")+l.Reason));
    }
    private void ShowEvidence(KinshipCitation[] citations,string description)
    {
        details.Text=description.ReplaceLineEndings(Environment.NewLine);evidenceRows=citations.DistinctBy(c=>(c.Start,c.End)).ToArray();
        bool wasRefreshing=refreshing;refreshing=true;
        try{evidencePages.Reset(evidenceRows.Length,i=>{var c=evidenceRows[i];return [c.ChunkNumber,c.ParagraphNumber,c.SentenceNumber,c.Quote];});}
        finally{refreshing=wasRefreshing;}
        if(evidenceRows.Length>0){SelectRow(evidencePages,0);CitationSelected?.Invoke(evidenceRows[0]);}
    }
    private void Expand()
    {
        if(graph==null||people==null||book==null)return;
        using var form=new Form{Text="События — "+book.Title,Size=new Size(1450,950),StartPosition=FormStartPosition.CenterParent};
        var area=Screen.FromControl(this).WorkingArea;form.Size=new(Math.Min(form.Width,area.Width),Math.Min(form.Height,area.Height));
        var split=new SplitContainer{Dock=DockStyle.Fill,Size=new Size(1400,850),SplitterDistance=900};
        var view=new EventResultsView{Dock=DockStyle.Fill};var reader=new RichTextBox{Dock=DockStyle.Fill,ReadOnly=true,BackColor=Color.FromArgb(255,253,247)};
        var navigation=new CrossGraphView{Dock=DockStyle.Fill};navigation.SetData(graph,people);
        var right=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Size=new Size(480,850),SplitterDistance=420};
        right.Panel1.Controls.Add(navigation);right.Panel2.Controls.Add(reader);
        split.Panel1.Controls.Add(view);split.Panel2.Controls.Add(right);form.Controls.Add(split);
        view.CitationSelected+=c=>{var p=TextIndex.For(book).Paragraphs[c.ParagraphNumber-1];reader.Rtf=BookFormatting.ToRtf(book,p.Start,p.End);};
        navigation.CitationSelected+=c=>{var p=TextIndex.For(book).Paragraphs[c.ParagraphNumber-1];reader.Rtf=BookFormatting.ToRtf(book,p.Start,p.End);};
        view.SelectedEventChanged+=id=>{if(id==null)navigation.ClearSelection();else navigation.ShowEvent(id);};
        string? requested=null;
        void RequestCharacter(string id){requested=id;form.Close();}
        navigation.CharacterRequested+=RequestCharacter;view.CharacterRequested+=RequestCharacter;
        navigation.EventRequested+=view.OpenEvent;
        view.SetData(graph,people,book);view.shared.Checked=shared.Checked;
        if(selectedEventId is {} selected)view.OpenEvent(selected);
        form.ShowDialog(FindForm());
        if(requested!=null)CharacterRequested?.Invoke(requested);
    }
    protected override void Dispose(bool disposing){if(disposing)tips.Dispose();base.Dispose(disposing);}
}
