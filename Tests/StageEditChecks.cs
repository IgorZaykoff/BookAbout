// Проверяет редактирование параметров этапов и их применение к маршруту. Выбор в форме должен доходить
// до рабочей конфигурации.

using BookForm;
using System.Reflection;
static class StageEditChecks {
    public static Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)=>test("individual_stage_edit_isolation_persistence_and_group_display",()=>{
        var done=new TaskCompletionSource();
        var thread=new Thread(()=>{
            string path=Path.Combine(ResultStore.SettingsFolder,"stage-models.json");
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            try{
                if(Environment.GetCommandLineArgs().Contains("--stage-edit-reopen")){
                    var expectedProfile=ResultStore.Read<StageModelProfile>(Path.Combine(root,"expected-profile.json"));
                    using var reopenedProcess=new BookSettingsForm(true);
                    foreach(var stage in StageModels.All)assert(reopenedProcess.StageProfile.For(stage.Id)==expectedProfile.For(stage.Id),"New process profile mismatch");
                    var loadedGrid=(DataGridView)typeof(BookSettingsForm).GetField("stageModelGrid",flags)!.GetValue(reopenedProcess)!;
                    var loadedGroup=loadedGrid.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag is int d&&d==5);
                    assert((string?)loadedGroup.Cells[1].Value=="mixed"&&loadedGroup.Cells[2].Value==null,"New process group mismatch");
                    done.SetResult();return;
                }
                using var form=new BookSettingsForm(false);
                T Field<T>(string n)=>(T)typeof(BookSettingsForm).GetField(n,flags)!.GetValue(form)!;
                var grid=Field<DataGridView>("stageModelGrid");
                _=form.Handle;
                typeof(BookSettingsForm).GetField("persistSession",flags)!.SetValue(form,true);
                var before=form.StageProfile;
                DataGridViewRow Stage()=>grid.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag?.GetType().GetProperty("StageId")?.GetValue(r.Tag) as string=="characters");
                DataGridViewRow Group()=>grid.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag is int d&&d==5);
                void Pump(){Application.DoEvents();}
                void Unchanged(){foreach(var stage in StageModels.All.Where(s=>s.Id!="characters"))assert(form.StageProfile.For(stage.Id)==before.For(stage.Id),"Unrelated stage changed: "+stage.Id);}
                var options=(IEnumerable<StageModelPreset>)((DataGridViewComboBoxCell)Stage().Cells[1]).DataSource!;
                assert(options.All(p=>p.Key!="mixed"&&StageModels.EligibleForDifficulty(p.Choice,5)),"Invalid stage option");
                Stage().Cells[1].Value="local26";Pump();Unchanged();
                assert(form.StageProfile.For("characters").Model=="@gemma4:26b","Model not updated");
                assert((string?)Group().Cells[1].Value=="mixed"&&Group().Cells[2].Value==null,"Group not mixed after model change");
                assert(Stage().Cells[2].ReadOnly && Equals(Stage().Cells[2].Value,LocalModelSettings.StreamsFor("@gemma4:26b")),
                    "Stage must show the local model's configured parallelism.");
                var expected=form.StageProfile;
                var saved=ResultStore.Read<StageModelProfile>(path);
                foreach(var stage in StageModels.All)assert(saved.For(stage.Id)==expected.For(stage.Id),"Saved profile mismatch");
                using(var reopened=new BookSettingsForm(true)){
                    foreach(var stage in StageModels.All)assert(reopened.StageProfile.For(stage.Id)==expected.For(stage.Id),"Reopened profile mismatch");
                    var reopenedGrid=(DataGridView)typeof(BookSettingsForm).GetField("stageModelGrid",flags)!.GetValue(reopened)!;
                    var group=reopenedGrid.Rows.Cast<DataGridViewRow>().Single(r=>r.Tag is int d&&d==5);
                    assert((string?)group.Cells[1].Value=="mixed"&&group.Cells[2].Value==null,"Reopened group not mixed");
                }
                ResultStore.Write(Path.Combine(root,"expected-profile.json"),expected);
                var start=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
                start.ArgumentList.Add(typeof(StageEditChecks).Assembly.Location);start.ArgumentList.Add(root);
                start.ArgumentList.Add("--stage-edit-only");start.ArgumentList.Add("--stage-edit-reopen");
                using(var child=System.Diagnostics.Process.Start(start)!){
                    assert(child.WaitForExit(15000)&&child.ExitCode==0,"Restarted process failed");
                }
                Stage().Cells[1].Value="local12";Pump();
                Unchanged();
                assert((string?)Group().Cells[1].Value=="local12" && Group().Cells[2].ReadOnly &&
                    Equals(Group().Cells[2].Value,LocalModelSettings.StreamsFor("@gemma4:12b")),"Group failed to return to uniform");
                done.SetResult();
            }catch(Exception e){done.SetException(e);}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return done.Task;
    });
}
