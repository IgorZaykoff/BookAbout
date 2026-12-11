// Проверяет выбор событий в постраничном представлении. Индекс выбранной строки должен соответствовать
// нужному событию при смене страницы.

using BookForm;
using System.Reflection;

static class EventViewPagingChecks
{
    public static Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert) => test("event_tables_page_all_rows_and_preserve_source_navigation",()=>{
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            try{
                using var host=new Form{ClientSize=new Size(610,320)};
                using var view=new EventResultsView{Dock=DockStyle.Fill};host.Controls.Add(view);
                _=host.Handle;_=view.Handle;
                T Field<T>(string name)=>(T)typeof(EventResultsView).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(view)!;
                var pages=Field<PagedIndex>("eventPages");var links=Field<PagedIndex>("linkPages");var identities=Field<PagedIndex>("identityPages");var evidence=Field<PagedIndex>("evidencePages");
                var tabs=Field<TabControl>("tabs");
                string text=string.Join('\n',Enumerable.Range(1,1800).Select(i=>$"Предложение {i}."));
                var structure=BookStructure.FromText(text);var book=new BookDocument("paging.txt","Таблицы событий","Тест",text,"",structure.Paragraphs,structure.Boundaries);
                var index=TextIndex.For(book);
                KinshipCitation Cite(int n){var s=index.Sentences[n-1];return new(index.BookId,1,s.ParagraphNumber,n,1,s.Start,s.End,book.Text[s.Start..s.End]);}
                var people=new KinshipGraph(KinshipAnalysis.Version,index.BookId,"fixture","Fixture","fake","chunks",1,1,true,[],[],[]);
                var events=Enumerable.Range(1,1525).Select(n=>new BookEvent("e"+n,"Событие "+n,"Описание "+n,"actual","",[],[new("current","",n==1525?Enumerable.Range(1525,205).Select(Cite).ToArray():[Cite(n)])])).ToArray();
                var edges=Enumerable.Range(1,603).Select(n=>new EventLink("l"+n,"e"+n,"e"+(n+1),n%2==0?"cause":"before","explicit","Основание "+n,[Cite(n)])).ToArray();
                var repeats=Enumerable.Range(1,251).Select(n=>new EventIdentity("e"+n,"e"+(n+1),"different","Повтор "+n,[Cite(n)],"different")).ToArray();
                var graph=new EventGraph(EventProtocol.Version,index.BookId,"people","chunks",150,150,true,events,edges,events,edges,repeats,[],[],[]);
                string? selected=null;KinshipCitation? citation=null;
                view.SelectedEventChanged+=id=>selected=id;view.CitationSelected+=c=>citation=c;
                view.SetData(graph,people,book);
                assert(pages.Count==1525&&links.Count==603&&identities.Count==251,"Saved rows lost");
                foreach(string name in new[]{"events","links","identities"})assert(Field<DataGridView>(name).Rows.Count==100,"Unbounded native table: "+name);
                tabs.SelectedIndex=1;pages.Select(1524);
                assert(selected=="e1525"&&Field<TextBox>("details").Text.Contains("Описание 1525"),"Last event page lost model selection");
                assert(Field<DataGridView>("events").Rows.Count==25&&Field<DataGridView>("events").CurrentRow!.Cells[1].ToolTipText.Contains("e1525"),"Last-page rows or tooltip wrong");
                assert(evidence.Count==205&&Field<DataGridView>("evidence").Rows.Count==100,"Citation table is unbounded");
                _=tabs.Handle;_=tabs.SelectedTab!.Handle;host.PerformLayout();view.PerformLayout();
                foreach(Control child in view.Controls)child.PerformLayout();tabs.PerformLayout();tabs.SelectedTab.PerformLayout();
                foreach(string name in new[]{"events","evidence"}){
                    var grid=Field<DataGridView>(name);grid.Parent!.PerformLayout();
                    assert(grid.ClientSize.Height-grid.ColumnHeadersHeight>=grid.Rows[0].Height,"Compact form hides every data row: "+name+" height="+grid.ClientSize.Height);
                }
                evidence.Select(204);assert(citation?.SentenceNumber==1729&&citation.Quote==Cite(1729).Quote,"Citation navigation used page-relative source index");
                view.SetData(graph,people,book);assert(pages.SelectedIndex==1524&&selected=="e1525","Graph refresh lost selected event/page");
                tabs.SelectedIndex=2;links.Select(602);assert(Field<TextBox>("details").Text.Contains("Основание 603")&&citation?.SentenceNumber==603,"Link page chose incorrect link/evidence");
                tabs.SelectedIndex=3;identities.Select(250);assert(Field<TextBox>("details").Text.Contains("Повтор 251")&&citation?.SentenceNumber==251,"Identity page chose incorrect original");
                Field<ComboBox>("linkType").SelectedIndex=2;assert(links.Count==301&&Field<DataGridView>("links").Rows.Count==100,"Filter did not repage retained links");
                tabs.SelectedIndex=2;links.Select(300);assert(citation?.SentenceNumber==602,"Filtered last link maps to wrong source");
                view.SelectEvent("e1");
                var citationPager=Field<DataGridView>("evidence").Parent!.Controls.OfType<FlowLayoutPanel>().Single();
                assert(!citationPager.Visible,"Single-page citations waste vertical room on navigation");
                view.OpenEvent("e1525");assert(pages.SelectedIndex==1524&&selected=="e1525","Cross-graph navigation lost off-page event");
                view.SetData(null,null,null);assert(pages.Count==0&&links.Count==0&&identities.Count==0&&evidence.Count==0,"Cleared book retained stale rows");
                done.SetResult();
            }catch(Exception ex){done.SetException(ex);}
        });thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
    });
}
