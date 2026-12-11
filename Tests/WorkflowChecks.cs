// Проходит переходы рабочего процесса и открытие сохранённых результатов. Проверки отражают
// доступность действий на соответствующем этапе.

using BookForm;
using System.Reflection;

static class WorkflowChecks
{
    public static Task Run(string root, Func<string,Func<Task>,Task> test, Action<bool,string> assert) => test("paged_navigation_and_whole_workflow", () => {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => {
            try {
                using var form = new BookSettingsForm(false);
                T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                void Call(string name, params object[] args) => typeof(BookSettingsForm).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(form,args);
                foreach(int method in new[]{0,1})foreach(int mode in Enumerable.Range(0,RetellingProtocol.Modes.Length)){
                    Field<ComboBox>("retellingMethod").SelectedIndex=method;Field<ComboBox>("retellingMode").SelectedIndex=mode;
                    bool actual=(bool)typeof(BookSettingsForm).GetProperty("SignificanceMethod",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
                    assert(actual==(method==1),"Result mode silently overrode the selected retelling method");
                }
                string text = string.Join('\n',Enumerable.Range(1,1205).Select(i=>$"Строка номер {i} содержит слова."));
                var structure = BookStructure.FromText(text);
                var book = new BookDocument("test.txt","Проверка","Тест",text,"",structure.Paragraphs,structure.Boundaries);
                typeof(BookSettingsForm).GetField("<LoadedBook>k__BackingField",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(form,book);
                Call("ResetTextIndexViews",book);
                var pages = Field<PagedIndex>("sentencePages"); var grid = Field<DataGridView>("sentenceGrid");
                assert(pages.Count == 1205 && grid.Rows.Count == 100,"Full book exposed to UI Automation or rows lost");
                pages.Select(1105); Field<TabControl>("indexTabs").SelectedTab = Field<TabPage>("sentencesTab"); Call("ShowIndexedSelection");
                assert(Field<Label>("readingLocation").Text.Contains("1106") && Field<RichTextBox>("chunkPreview").Text.Contains("1106"),"Page-relative index used as original sentence number");
                Call("LinkChunkInView",new TextChunk(7,0,text.Length,text.Length,"test",null,text,[]));
                assert(Convert.ToInt32(grid.CurrentRow!.Cells[2].Value)==7,"Current page lost chunk link");
                pages.Select(3); assert(Convert.ToInt32(grid.CurrentRow!.Cells[2].Value)==7,"Off-page chunk link lost");
                pages.Select(1204); assert(grid.Rows.Count==5 && pages.SelectedIndex==1204,"Last page boundary wrong");
                var state = Field<WorkflowState>("workflow");
                state.Restore([WorkflowPhase.Book,WorkflowPhase.Preparation,WorkflowPhase.Characters,WorkflowPhase.Events],"О чём эта книга");
                state.Move(WorkflowPhase.Writing); state.Move(WorkflowPhase.Verification);
                assert(!state.Saved.Contains(WorkflowPhase.Ready),"Draft incorrectly marked ready");
                state.Move(WorkflowPhase.Writing); assert(state.Route.Contains("доработка") && !state.Saved.Contains(WorkflowPhase.Verification),"Return for editing not represented");
                state.Stop(false); assert(!state.Saved.Contains(WorkflowPhase.Ready),"Failed verification reported complete");
                state.Stop(false,true); assert(state.NeedsReview && state.Current==WorkflowPhase.Verification && !state.Running && !state.Saved.Contains(WorkflowPhase.Ready),"Failed audit confused with interruption or success");
                state.Stop(true); assert(state.Saved.Contains(WorkflowPhase.Ready),"Verified completion absent");
                state.Restore([WorkflowPhase.Book,WorkflowPhase.Preparation,WorkflowPhase.Characters,WorkflowPhase.Events],"25%",true);
                assert(state.Route.Contains("Другой пересказ")&&!state.Saved.Contains(WorkflowPhase.Ready),"Second variant inherited first variant readiness");
                Call("StartProcessingStatus","Подготовка пересказа",WorkflowPhase.Selection);
                Field<IProgress<ProcessingProgress>>("measuredProgress").Report(WorkflowState.Request("about-whole-0-audit")); Application.DoEvents();
                assert(Field<ToolStripStatusLabel>("processingEta").Text!="Этап завершён"&&state.Current==WorkflowPhase.Verification,"Pending verification displays old completed stage");
                form.Show(); Application.DoEvents(); Call("PaintWorkflow");
                Field<TabControl>("mainTabs").SelectedTab = Field<TabPage>("workPage");
                Call("ShowLunaSpend", new BookLunaSpend(new(.003m, 0, 1), new(.013m, 1, 1)));
                Application.DoEvents();
                var lunaStatus = Field<Label>("bookLunaStatus");
                assert(lunaStatus.Visible && lunaStatus.Text.Contains("за запуск $0.003000") &&
                    lunaStatus.Text.Contains("учтено по книге от $0.013000") &&
                    !lunaStatus.Bounds.IntersectsWith(Field<StatusStrip>("processingStatus").Bounds),
                    "Luna cost display hid an amount or overlapped the processing status");
                using var bitmap=new Bitmap(form.Width,form.Height);form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,form.Size));bitmap.Save(Path.Combine(root,"workflow-preview.png"));
                Call("StopProcessingStatus");
                done.SetResult();
            } catch(Exception e) { done.SetException(e); }
        }); thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
    });
}
