// Проверяет рабочий стол Mello на уровне контролов. Выбор моделей и публикация прогресса имеют
// отдельные сценарии, чтобы локализовать сбой интерфейса.

using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BookForm;
using RetellsMello.Fb2Reader.TwoPages;
using WpfCombo=System.Windows.Controls.ComboBox;
using FormsCombo=System.Windows.Forms.ComboBox;
using FormsCheckBox=System.Windows.Forms.CheckBox;

internal static class MelloWorkspaceChecks
{
    internal static async Task Run(string root,string? library,bool progressOnly = false, bool modelControlsOnly = false)
    {
        string data=library??Path.Combine(root,"library-fixture");
        Directory.CreateDirectory(data);
        if(library==null)ResultStore.SaveBook(data,new BookDocument("book.txt","Проверка интерфейса","Автор",
            string.Join("\n\n",Enumerable.Range(1,20).Select(i=>$"Глава {i}. Путешественник на лодке возвращается к берегу и привязывает верёвку у старого причала.")),""));
        string? previous=Environment.GetEnvironmentVariable("BOOKABOUT_DATA_ROOT");
        Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",data);
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            using var catalog = modelControlsOnly ? new StartupCatalogWire() : null;
            using var form = catalog == null ? new BookSettingsForm(false) : new BookSettingsForm(false, new HttpClient(catalog));
            form.ShowInTaskbar = false;
            form.EnableMelloWorkspace();form.StartPosition=FormStartPosition.Manual;form.Location=new(-20000,-20000);form.Size=new(1280,860);
            T Field<T>(string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(form)!;
            void Verify(bool pass,string message){if(!pass)throw new InvalidDataException(message);Console.WriteLine(message);}
            var v=form.DesktopView!;
            void Shot(string name)
            {
                v.UpdateLayout();var bmp=new RenderTargetBitmap((int)v.ActualWidth,(int)v.ActualHeight,96,96,PixelFormats.Pbgra32);
                bmp.Render(v);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
                using var output=File.Create(Path.Combine(root,name+".png"));png.Save(output);
            }
            Exception? failure=null;
            form.Shown+=async(_,_)=>{
                try
                {
                    await form.DesktopReady;
                    Verify(v.Page=="library"&&v.Shelf.Items.Count>0,"Открылась полка с книгами.");
                    if (catalog != null)
                    {
                        await VerifyModelControls(form, v, catalog);
                        return;
                    }
                    if (progressOnly)
                    {
                        using (var meter = new MelloMeter(new(v.Book!.Id, "theses", 0, "50", false, 0, 10, "", 100, 2000, 50, ""),
                            103_000, BookSettingsForm.GraphStageNames))
                        {
                            meter.Report("Сущности", "Сохранено");
                            meter.Finish("Сущности", true);
                            meter.Report("Граф зависимостей", "Обработка", 68, 200, "частей");
                            meter.Volume(input: 103_000, covered: 52_000);
                            using var tracked = meter.TrackRequest("test");
                            meter.Sent("test", false, "gemma", "извлечение");
                            meter.Stream("test", 321);
                            meter.Report("Граф зависимостей", "Позднее обновление", 66, 200);
                            meter.Report("Граф зависимостей", "Жду ответ модели");
                            var snapshot = meter.Snapshot();
                            Verify(snapshot is { Done: 68, Total: 200, RequestsInFlight: [{ Characters: 321 }] },
                                "Ожидание и запоздалые обновления не сбрасывают прогресс и счётчик ответа.");
                            Verify(snapshot.Stages.Single(s => s.Title == "Сущности").Status == "Из сохранённого" &&
                                snapshot.Stages.Single(s => s.Title == "Написание").Status == "Ожидает", "Сохранённые и будущие этапы различаются.");
                            var paint = typeof(BookSettingsForm).GetMethod("PaintRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
                            v.Navigate("run");
                            paint.Invoke(form, [snapshot]);
                            Verify(v.Progress.Value == 68 && v.ProgressText.Text.Contains("осталось 132") &&
                                v.RunVolume.Text.Contains("52") && v.LiveRequests.Text.Contains("321"), "На экране видны остаток, объём и растущий ответ модели.");
                            Shot("run-live");
                            tracked.Dispose();
                            Verify(meter.Snapshot().RequestsInFlight.Length == 0, "Завершённый запрос исчезает из активных.");
                        }
                        return;
                    }
                    if(library!=null)
                    {
                        v.Search.Text="Пламя над бездной";await form.DesktopInteraction;
                        Verify(v.Book?.Title=="Пламя над бездной"&&v.Cover.Source!=null,"Найдены исходная книга и обложка FB2.");
                        v.Search.Clear();await form.DesktopInteraction;
                        var version=v.Versions.Items.Cast<ShelfVersion>().First(x=>x.Variant.Method==SceneRetelling.CompactMethod&&x.Variant.Mode=="50"&&x.Variant.Status=="Готов");
                        v.Versions.SelectedItem=version;await form.DesktopInteraction;
                        form.Width=1040;await Task.Delay(250);
                        Verify(v.BookLength.Text.Contains("586") && v.BookRatio.Text=="51,3%" && v.BookTime.Text=="15 мин 11 с" && v.VersionInfo.Text.Contains("Качество"),"Карточка книги показывает объём, долю оригинала, время и сохранённый профиль.");
                        Shot("library");
                        v.VersionsLink.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent,v.VersionsLink));
                        Verify(v.VersionsDialog.IsVisible&&v.Versions.IsEnabled&&!v.WorkspaceBody.IsEnabled,"Варианты открываются поверх библиотеки.");
                        v.CloseEditions.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent,v.CloseEditions));
                        Verify(!v.VersionsDialog.IsVisible&&v.WorkspaceBody.IsEnabled,"Закрытие возвращает управление библиотеке.");
                        await form.DesktopAction("run");
                        Verify(v.RunCount.Text=="184" && v.RunMoney.Text.EndsWith("$0.290114") && v.RunElapsed.Text=="15:11"&&v.StageList.Items.Count>0,"Загружены расходы и этапы сохранённого варианта.");
                        var counts=v.StageList.Items.Cast<object>().Select(row=>row.GetType().GetProperty("Requests")!.GetValue(row)?.ToString()).ToArray();
                        Verify(counts.Contains("77")&&counts.Contains("106")&&counts.Contains("1"),"Все 184 обращения отнесены к написанию и двум видам проверки.");
                        var ledger=BookLunaAccounting.RestoreBook(Path.Combine(data,"books",v.Book!.Id),true)!;
                        Verify(v.RunUnits.Text.Contains("589") && v.BookSpend.Text.EndsWith("$"+ledger.Usd.ToString("F6",System.Globalization.CultureInfo.InvariantCulture)) && v.BookSpendNote.Text.Contains("Terra"),"Загружены проверенные сцены и исторические расходы по книге.");
                        Shot("run");await form.DesktopAction("runRead");
                        var reader=Field<List<MainWindow>>("readerWindows").Single();
                        Verify(reader.NavigateToAnchor(ReaderSide.Right,"retelling-000001")&&reader.LastSynchronizationTarget!=null,"Пересказ переходит к связанному оригиналу.");
                        Verify(reader.NavigateToAnchor(ReaderSide.Left,reader.LastSynchronizationTarget!)&&reader.LastSynchronizationTarget!=null,"Оригинал переходит к пересказу.");
                        var mode=(WpfCombo)reader.FindName("ReadingMode");mode.SelectedIndex=2;mode.SelectedIndex=0;reader.Close();
                        await form.DesktopAction("library");
                        string exported=Path.Combine(root,"reader-export.thesis");
                        await form.ExportDesktop(exported);
                        using var bundle=System.IO.Compression.ZipFile.OpenRead(exported);
                        Verify(new[]{"transcript.fb2","theses.fb2","links.json"}.All(k=>bundle.GetEntry(k)?.Length>0),"Экспорт выбранной версии содержит оригинал, пересказ и привязки.");
                    }
                    await form.DesktopAction("fiction");
                    Verify(v.Page=="work"&&v.Kind=="fiction"&&v.Profile.Items.Count==3,"Открыта рабочая вкладка с тремя профилями.");
                    v.Fiction.SelectedIndex=0;await form.DesktopInteraction;
                    v.Volume.SelectedIndex=Array.FindIndex(v.Volume.Items.Cast<string>().ToArray(),x=>x.StartsWith("50"));
                    await form.DesktopInteraction;v.Profile.SelectedIndex=2;await form.DesktopInteraction;
                    Verify(v.Assignments.Items.Cast<MelloWorkspace.Assignment>().Any(a=>a.Title=="Написание"&&a.Value=="Luna")&&v.Limit.IsEnabled,"Профиль «Качество» использует Luna.");
                    Shot("work");
                    if(library!=null)
                    {
                        form.Width=820;await Task.Delay(120);v.UpdateLayout();
                        var lastNav=(System.Windows.Controls.Button)v.TopNav.Children[v.TopNav.Children.Count-1];
                        var navRight=lastNav.TranslatePoint(new System.Windows.Point(lastNav.ActualWidth,0),v.TopNav).X;
                        Verify(navRight<=v.TopNav.ActualWidth+1&&v.Launch.ActualWidth>=240,"Навигация и основное действие помещаются при минимальной ширине окна.");
                        Shot("work-small");form.Width=1040;
                        v.WorkDetails.IsExpanded=true;v.UpdateLayout();
                        Verify(v.SaveNote.IsVisible,"Раскрывается «Что сохранится».");
                        v.WorkDetails.IsExpanded=false;
                    }
                    if(library!=null)
                    {
                        Verify(v.Launch.Content.ToString()!.Contains("готовый"),"Рабочая вкладка нашла готовый пересказ с нужной картой и профилем.");
                        await form.DesktopAction("launch");var again=Field<List<MainWindow>>("readerWindows").Single();again.Close();
                        Console.WriteLine("Кнопка готового варианта открыла читалку напрямую.");
                    }
                    await form.DesktopAction("theses");
                    Verify(!v.Profile.IsEnabled,"Профиль недоступен до выбора способа.");
                    v.Method.SelectedIndex=0;await form.DesktopInteraction;Verify(!v.Profile.IsEnabled,"Профиль недоступен до выбора скорости.");
                    await form.DesktopAction("full");Verify(v.Profile.IsEnabled&&v.Steps.Children.Count==6,"Полный граф и все шесть этапов доступны.");
                    v.Fast.IsChecked=true;await form.DesktopAction("Fast");Verify(v.ThesisName.Text=="Быстрый граф","Ускоренный граф выбран.");
                    v.Method.SelectedIndex=1;await form.DesktopInteraction;await form.DesktopAction("full");
                    v.Fast.IsChecked=true;await form.DesktopAction("Fast");Verify(v.ThesisName.Text=="Конспект по фрагментам","Ускоренные фрагменты доступны.");
                    await form.DesktopAction("prepare");Verify(v.Page=="prepare"&&v.PrepBook.Text.Length>0,"Рабочая копия книги загружена в редактор.");
                    await form.DesktopAction("settings");Verify(v.Page=="settings","Настройки открываются.");
                    if(library==null)
                    {
                        await form.DesktopAction("about");
                        v.QuickModel.SelectedIndex=v.QuickModel.Items.Count-1;await form.DesktopInteraction;
                        await form.DesktopAction("launch");
                        Verify(v.Page=="run"&&v.Resume.Visibility==System.Windows.Visibility.Visible&&v.ProgressText.Text.Contains("ключ",StringComparison.OrdinalIgnoreCase),"Остановка без ключа записана с причиной и доступна для продолжения.");
                        await form.DesktopAction("library");Verify(v.Stored is { State:"Прервано" },"Состояние восстановлено с диска.");
                        await form.DesktopAction("resume");Verify(v.Page=="run"&&v.ProgressText.Text.Contains("ключ",StringComparison.OrdinalIgnoreCase),"Продолжение использует тот же маршрут и модель.");
                    }
                }catch(Exception e){failure=e;}
                finally{form.Close();}
            };
            try {System.Windows.Forms.Application.Run(form);form.Dispose();if(failure!=null)completion.TrySetException(failure);else completion.TrySetResult();}
            catch(Exception e){completion.TrySetException(e);}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        try{await completion.Task.WaitAsync(TimeSpan.FromMinutes(3));}
        finally{Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",previous);}
    }

    private static async Task VerifyModelControls(BookSettingsForm form, MelloWorkspace view, StartupCatalogWire catalog)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name, flags)!.GetValue(form)!;
        void Paint() => typeof(BookSettingsForm).GetMethod("PaintWork", flags)!.Invoke(form, null);
        void Verify(bool pass, string message)
        {
            if (!pass) throw new InvalidDataException(message);
        }
        static T? Find<T>(System.Windows.DependencyObject parent, string name) where T : System.Windows.FrameworkElement
        {
            if (parent is T named && named.Name == name) return named;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Find<T>(VisualTreeHelper.GetChild(parent, i), name) is { } child) return child;
            return null;
        }

        Verify(catalog.Requests == 1 &&
            view.RuntimeModel.Items.Cast<ModelOption>().Select(model => model.Id).ToHashSet()
                .SetEquals(["fixture-loaded", "fixture-unloaded", "fixture-embedding"]),
            "При запуске должен загрузиться весь каталог LM Studio, включая модели вне памяти и эмбеддеры.");
        view.Navigate("work", "about");
        Paint();
        Verify(view.QuickModel.Items.Cast<string>().Contains("LM Studio · Fixture unloaded") &&
            view.QuickModel.Items.Cast<string>().Contains("GPT API · Luna"), "Каталог при запуске не дошёл до быстрого обзора.");

        foreach (var route in Enum.GetValues<BookWorkRoute>())
        {
            bool fiction = route is BookWorkRoute.CompactPlan or BookWorkRoute.Significance;
            view.Navigate("work", fiction ? "fiction" : "theses");
            if (fiction)
                Field<FormsCombo>("retellingMethod").SelectedIndex = route == BookWorkRoute.Significance ? 1 : 0;
            else
            {
                Field<FormsCombo>("thesisMethod").SelectedIndex = route is BookWorkRoute.FullGraph or BookWorkRoute.FastGraph ? 1 : 0;
                Field<FormsCheckBox>("thesisRoute").CheckState = route is BookWorkRoute.FastGraph or BookWorkRoute.FragmentDigest
                    ? CheckState.Checked : CheckState.Unchecked;
            }
            var profile = Field<FormsCombo>(fiction ? "fictionProfile" : "thesisProfile");
            profile.SelectedIndex = (int)WorkModelProfile.Quality;
            Paint();
            if (fiction && view.Volume.SelectedItem is not string)
            {
                view.Volume.SelectedItem = "50%";
                await form.DesktopInteraction;
            }
            var stages = WorkModelSelection.Stages(route);
            Verify(view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Count(row => row.HasModel) == stages.Count,
                "Не все этапы получили комбобокс: " + route);
            foreach (var stage in stages)
            {
                view.UpdateLayout();
                var item = view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Single(row => row.Stage == stage.Key);
                Verify(item.Choices is { } choices && choices.Any(choice => choice.Id == "fixture-unloaded") &&
                    choices.All(choice => choice.Id != "fixture-embedding"), "Список этапа смешал текстовые модели и эмбеддеры.");
                var presenter = (ContentPresenter)view.Assignments.ItemContainerGenerator.ContainerFromItem(item);
                presenter.ApplyTemplate();
                var combo = Find<WpfCombo>(presenter, "StageModel");
                Verify(combo is { IsVisible: true, IsEnabled: true } && (string?)combo.SelectedValue == item.Model,
                    "Комбобокс не показывает модель профиля: " + route + "/" + stage.Key);
                combo!.SelectedValue = "@gemma4:4b";
                await form.DesktopInteraction;
                Verify(view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Single(row => row.Stage == stage.Key).Model == "@gemma4:4b",
                    "Выбор модели не применился: " + route + "/" + stage.Key);
            }
            Verify(!view.Limit.IsEnabled, "Лимит Luna виден после выбора только локальных моделей.");
            profile.SelectedIndex = (int)WorkModelProfile.Economy;
            Paint();
            Verify(view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Where(row => row.HasModel)
                .All(row => row.Model == WorkModelSelection.Small), "Переопределения затронули другой профиль.");
            profile.SelectedIndex = (int)WorkModelProfile.Quality;
            Paint();
            Verify(view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Where(row => row.HasModel)
                .All(row => row.Model == "@gemma4:4b"), "Переопределения не восстановились после смены профиля.");
            Console.WriteLine(route + " — " + stages.Count + " списков моделей");
        }

        await form.DesktopAction("refreshStageModels");
        Verify(catalog.Requests == 2 && view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Where(row => row.HasModel)
            .All(row => row.Choices!.Any(choice => choice.Id == "fixture-unloaded")),
            "Ошибка обновления не должна очищать ранее полученный список.");
        await form.DesktopAction("refreshStageModels");
        Verify(catalog.Requests == 3 && view.Assignments.Items.Cast<MelloWorkspace.Assignment>().Where(row => row.HasModel)
            .All(row => row.Model == "@gemma4:4b" && row.Choices is { } choices &&
                choices.Any(choice => choice.Id == "fixture-new") && choices.All(choice => choice.Id != "fixture-unloaded")),
            "Обновление каталога должно заменить старые модели, сохранив выбранную.");
        Console.WriteLine("Стартовый каталог, быстрый обзор, эмбеддеры и повторное обновление проверены.");
    }

    private sealed class StartupCatalogWire : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != "/api/v1/models")
                throw new InvalidOperationException("При открытии приложения допускается только чтение каталога моделей.");
            int current = ++Requests;
            await Task.Delay(30, cancellationToken);
            return current switch
            {
                1 => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"models":[{"key":"fixture-loaded","type":"llm","loaded_instances":[{}]},
                        {"key":"fixture-unloaded","display_name":"Fixture unloaded","type":"llm","loaded_instances":[]},
                        {"key":"fixture-embedding","type":"embedding"}]}
                        """)
                },
                2 => new(HttpStatusCode.ServiceUnavailable),
                _ => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"key":"fixture-new","type":"llm"}]}""")
                }
            };
        }
    }
}
