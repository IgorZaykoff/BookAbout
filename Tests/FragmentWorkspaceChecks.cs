// Открывает реальную рабочую форму с тестовой библиотекой. Проверяет выбор маршрута, запуск, повторное
// открытие и восстановление прерванного черновика.

using System.Reflection;
using System.Text.Json;
using BookForm;

internal static class FragmentWorkspaceChecks
{
    internal static async Task Run(string root, bool localDraft=false)
    {
        await CheckDrafts(root);
        await CheckInterruptedDraft(root);
        await CheckMinimumDraftLength(root);
        await CheckTargetedCompression(root);
        CheckEmbeddingWindows();
        CheckFullFragmentReview();
        string text=string.Join("\n",Enumerable.Range(0,20).Select(i=>new string((char)('a'+i),99)));
        var p=FragmentBoundaries.Scope(text,50);
        var cuts=FragmentBoundaries.Partition(p,350,new double[p.Length]);
        if(p.Length!=10 || cuts[0]!=0 || cuts[^1]!=10)throw new Exception("Неверная доля книги");
        foreach(var (a,b) in cuts.Zip(cuts.Skip(1)))
            if(b-a<2 || p[b-1].End-p[a].Start is <175 or >700)throw new Exception("Размер фрагмента");
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            using var loop=new ApplicationContext();
            using var dispatcher=new Control();
            dispatcher.CreateControl();
            dispatcher.BeginInvoke((Action)(()=>{
            try{
                Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT",root);
                CheckStageRestart(root);
                using var form=new BookSettingsForm(false);
                var type=form.GetType();
                T Field<T>(string n)=>(T)type.GetField(n,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
                string file=Path.Combine(root,"fixture.fb2");
                File.WriteAllText(file,"<FictionBook xmlns='http://www.gribuser.ru/xml/fictionbook/2.0'><description><title-info><book-title>Проба</book-title></title-info></description><body><section><p><strong>Текст</strong> книги. Вода при замерзании расширяется.</p><p>Если заполнить водой жёсткий закрытый сосуд, образующийся лёд может повредить его стенки.</p></section></body></FictionBook>");
                form.Show();
                void Load(){
                    var task=form.LoadBookAsync(file);
                    while(!task.IsCompleted){Application.DoEvents();Thread.Sleep(5);}
                    task.GetAwaiter().GetResult();
                }
                Load();
                var tabs=Field<TabControl>("mainTabs");var editor=Field<RichTextBox>("preparationText");
                if(tabs.SelectedIndex!=0||tabs.TabPages[0].Text!="Подготовка книги"||!editor.Text.Contains("Текст книги."))throw new Exception("Подготовка текста");
                editor.Select(editor.Text.IndexOf("Текст",StringComparison.Ordinal),1);
                if(editor.SelectionFont?.Bold!=true)throw new Exception("Утрачено исходное форматирование");
                if(!editor.Text.Contains("Правка."))editor.AppendText("Правка.");
                Field<Button>("saveEdition").PerformClick();Load();
                if(!editor.Text.Contains("Правка.")||File.ReadAllText(file).Contains("Правка."))throw new Exception("Сохранение редакции");
                var fictionPage = Field<TabPage>("workPage");
                var nonfictionPage = Field<TabPage>("boundaryPage");
                if (fictionPage.Text != "Художественный пересказ" || nonfictionPage.Text != "Научно-популярная книга" ||
                    tabs.TabPages.IndexOf(fictionPage) != tabs.TabPages.IndexOf(nonfictionPage) + 1)
                    throw new Exception("Вкладка художественного пересказа недоступна рядом с тезисами.");
                tabs.SelectedTab = fictionPage;
                var fictionMode = Field<ComboBox>("fictionMode");
                if (!fictionMode.Visible || !fictionMode.Items.Cast<object>().Select(item => item.ToString()).Take(3)
                    .SequenceEqual(new[] { "25% оригинала", "50% оригинала", "75% оригинала" }) || fictionMode.Items.Count != 4)
                    throw new Exception("На вкладке недоступен выбор объёма художественного пересказа.");
                fictionMode.SelectedIndex = 1;
                var startFiction = Field<Button>("createRetelling");
                if (!startFiction.CanSelect || form.AcceptButton != startFiction)
                    throw new Exception("Кнопка запуска художественного пересказа недоступна.");
                var chunkSize = Field<TextBox>("chunkSize");
                string previousSize = chunkSize.Text;
                chunkSize.Text = "некорректный размер";
                var loaded=form.LoadedBook!;
                var fictionMethod = Field<ComboBox>("retellingMethod");
                if (fictionMethod.Items.Count != 2 || !Equals(fictionMethod.Items[0], SceneRetelling.CompactLabel))
                    throw new Exception("Сжатый пересказ недоступен как отдельный маршрут.");
                string choice=(string)type.GetProperty("SceneModelChoice",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
                Task<string?> Reply(string prompt,string input,object schema,CancellationToken token)
                {
                    using var doc=JsonDocument.Parse(input);
                    if(!prompt.StartsWith("Для каждого id"))return Task.FromResult<string?>("[]");
                    return Task.FromResult<string?>(JsonSerializer.Serialize(doc.RootElement.EnumerateArray().Select(x=>
                        new{id=x.GetProperty("id").GetInt32(),text=new string('а',x.GetProperty("target").GetInt32())})));
                }
                var fingerprints = new HashSet<string>();
                int launches = 0;
                foreach (bool compact in new[] { false, true })
                {
                    fictionMethod.SelectedIndex = compact ? 0 : 1;
                    var selection=new SceneRunSelection(Path.Combine(root,"books",TextIndex.For(loaded).BookId),
                        "50",!compact,compact,choice,"");
                    var expected=Task.Run(()=>SceneRetelling.Run(root,loaded,"50",!compact,"fixture",1,Reply,null,default,compact))
                        .GetAwaiter().GetResult();
                    selection.Select("fixture");
                    startFiction.PerformClick();
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!form.PipelineExecution.IsCompleted && DateTime.UtcNow < deadline)
                    { Application.DoEvents(); Thread.Sleep(5); }
                    if (!form.PipelineExecution.IsCompleted) throw new Exception("Конвейер не завершил проверку настроек.");
                    form.PipelineExecution.GetAwaiter().GetResult();
                    var actual = Field<RetellingResult>("retellingResult");
                    if (form.PipelineRunNumber != ++launches || Field<ComboBox>("retellingMode").Text != "50% оригинала" ||
                        !form.PipelineSucceeded || actual.Fingerprint != expected.Fingerprint || !fingerprints.Add(actual.Fingerprint))
                        throw new Exception("Кнопка не запустила выбранный маршрут с нужным объёмом.");
                }
                chunkSize.Text = previousSize;
                tabs.SelectedTab = Field<TabPage>("preparationPage");
                Field<Button>("nextPage").PerformClick();
                if(tabs.SelectedTab!=Field<TabPage>("boundaryPage"))throw new Exception("Переход на рабочую вкладку");
                if(!Field<Button>("thesisProcess").Enabled)throw new Exception("Запуск обработки текста недоступен после загрузки.");
                if(Field<Button>("draftFragments").Enabled && Field<FragmentBoundaries.Plan?>("reviewedPlan")==null)
                    throw new Exception("Черновик доступен до разметки");
                var method=Field<ComboBox>("thesisMethod");var modelProvider=Field<ComboBox>("thesisProvider");
                if(method.Items.Count!=2 || !modelProvider.Items.Cast<LlmProviderOption>().Select(provider=>provider.Id)
                    .SequenceEqual(new[]{"LM Studio","GPT API"}) || tabs.TabPages.Cast<TabPage>().Any(page=>page.Text=="Эксперимент"))
                    throw new Exception("На вкладке должны быть оба способа, LM Studio и GPT API.");
                method.SelectedIndex=1;
                if(!Field<Panel>("graphThesisPanel").Visible || Field<Panel>("classicThesisPanel").Visible)
                    throw new Exception("Переключение на тезисы по графу.");
                method.SelectedIndex=0;
                if(!Field<Panel>("classicThesisPanel").Visible || Field<Panel>("graphThesisPanel").Visible)
                    throw new Exception("Возврат к тезисам по фрагментам.");
                if(localDraft)
                {
                    void RunStage(string button)
                    {
                        if(!Field<Button>(button).CanSelect)throw new Exception($"Кнопка {button} недоступна на вкладке {tabs.SelectedTab?.Text}.");
                        Field<Button>(button).PerformClick();
                        while(Field<CancellationTokenSource?>("seamRun")!=null){Application.DoEvents();Thread.Sleep(25);}
                        Console.WriteLine(Field<Label>("seamStatus").Text);
                    }
                    RunStage("markFragments");
                    if(Field<Button>("draftFragments").Enabled)RunStage("draftFragments");
                    if(!Field<Button>("readDrafts").Enabled)throw new Exception("Не удалось получить черновик через рабочую вкладку");
                    var work=Field<FragmentDrafts.Work[]>("draftWork");
                    var saved=Field<NonfictionPartReading.Candidate?[]>("fragmentDrafts");
                    using var draftText=new RichTextBox{Rtf=FragmentDrafts.Render(work[0],saved[0]!)};
                    if(draftText.Text.Length==0)throw new Exception("Пустая правая панель черновика");
                    int requests=Directory.GetFiles(AppLog.Folder,"*.request.json").Length;
                    Load();
                    if(!Field<Button>("readDrafts").Enabled || Directory.GetFiles(AppLog.Folder,"*.request.json").Length!=requests)
                        throw new Exception("Сохранённый черновик не восстановлен без повторной генерации");
                }
                using var sample=new RichTextBox{Text="Первый\nВторой\nТретий"};
                string FragmentRtf(int index,bool adjusted)
                {
                    var split=adjusted?sample.Text.IndexOf("Третий",StringComparison.Ordinal):sample.Text.IndexOf("Второй",StringComparison.Ordinal);
                    sample.Select(index==0?0:split,index==0?split:sample.TextLength-split);
                    return sample.SelectedRtf!;
                }
                var reader=new RetellsMello.Fb2Reader.TwoPages.FragmentReaderWindow("Проверка",["1","2"],0,FragmentRtf);
                var layout=(System.Windows.Controls.Grid)reader.Content;
                var panels=layout.Children.OfType<System.Windows.Controls.DockPanel>().ToArray();
                var list=panels.SelectMany(panel=>panel.Children.OfType<System.Windows.Controls.ListBox>()).Single();
                var panes=panels.SelectMany(panel=>panel.Children.OfType<System.Windows.Controls.RichTextBox>()).ToArray();
                string PaneText(int i)=>new System.Windows.Documents.TextRange(panes[i].Document.ContentStart,panes[i].Document.ContentEnd).Text.Trim();
                if(PaneText(0)!="Первый"||!PaneText(1).Contains("Второй"))throw new Exception("Границы в ридере");
                list.SelectedIndex=1;
                if(!PaneText(0).StartsWith("Второй")||PaneText(1)!="Третий")throw new Exception("Переключение фрагментов");
                reader.Close();
                done.SetResult();
            }catch(Exception ex){done.SetException(ex);}
            finally{loop.ExitThread();}
            }));
            Application.Run(loop);
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task;
    }

    // Проверяет повторный вход в рабочую стадию. Сохранённый результат должен по-прежнему принадлежать
    // выбранной книге и маршруту.
    private static void CheckStageRestart(string root)
    {
        string directory=Path.Combine(root,"restart-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file=Path.Combine(directory,"restart.txt");
        string sample=Guid.NewGuid().ToString("N");
        File.WriteAllLines(file,Enumerable.Range(1,16).Select(i=>$"Абзац {i}. {sample} "+new string('а',58)+"."));
        void Wait(Task task){while(!task.IsCompleted){Application.DoEvents();Thread.Sleep(5);}task.GetAwaiter().GetResult();}
        T Get<T>(BookSettingsForm f,string name)=>(T)typeof(BookSettingsForm).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(f)!;
        using var network=new Offline();
        BookSettingsForm Open()
        {
            var form=new BookSettingsForm(false,new HttpClient(network,false));
            form.Show();Wait(form.LoadBookAsync(file));return form;
        }
        using var initial=Open();
        Get<TrackBar>(initial,"preparationShare").Value=75;
        Get<NumericUpDown>(initial,"fragmentSize").Value=400;
        string prep=Path.GetDirectoryName(Get<string>(initial,"editionPath"))!;
        var session=ResultStore.Read<FragmentSession>(Path.Combine(prep,"stages.json"));
        if(session.Share!=75 || session.Target!=400)throw new Exception("Параметры отбора не сохранены");
        session=session with {Embedding="embed-test",Reviewer="review-test",Writer="write-test"};
        ResultStore.Write(Path.Combine(prep,"stages.json"),session);
        string text=Get<RichTextBox>(initial,"preparationText").Text;
        initial.Close();
        var p=FragmentBoundaries.Scope(text,session.Share);
        int[] cuts=[0,4,8,p.Length];
        var ranges=cuts.Zip(cuts.Skip(1),(a,b)=>new FragmentBoundaries.Fragment(a+1,b+1,p[a].Start,p[b-1].End)).ToArray();
        var plan=new FragmentBoundaries.Plan(ranges,ranges,["Начало текста","Ожидает решения","Ожидает решения"],new double[p.Length]);
        var cache=FragmentBoundaries.Location(text,p[^1].End,400,root,session.Embedding,session.Reviewer);
        ResultStore.Write(cache.Baseline,plan);
        using(var partial=Open())
        {
            if(Get<FragmentBoundaries.Plan?>(partial,"boundaryPlan")==null || Get<FragmentBoundaries.Plan?>(partial,"reviewedPlan")!=null ||
               !Get<Button>(partial,"markFragments").Text.Contains("Продолжить"))throw new Exception("Не восстановлен незавершённый этап границ");
            partial.Close();
        }
        ResultStore.Write(cache.Final,plan with {Reasons=["Начало текста","Сохранена","Сохранена"]});
        var work=FragmentDrafts.Prepare(text,plan,Path.Combine(prep,"fragment-drafts"),session.Writer!);
        var reading=new NonfictionPartReading.Reading("Испытание",
            [new("Четыре пронумерованные строки содержат общий идентификатор, сопровождаемый длинной последовательностью одинаковых букв алфавита.",
                "observation","Автор","author","",[1,2,3,4])],[],[]);
        Wait(FragmentDrafts.Generate(work[0],(_,_,_)=>Task.FromResult<NonfictionPartReading.Reading?>(reading),default));
        using var reopened=Open();
        var saved=Get<NonfictionPartReading.Candidate?[]>(reopened,"fragmentDrafts");
        if(saved.Length!=3 || saved.Count(d=>d!=null)!=1 || !Get<Button>(reopened,"readDrafts").Enabled ||
           !Get<Button>(reopened,"draftFragments").Text.Contains("Продолжить") ||
           Get<TrackBar>(reopened,"preparationShare").Value!=75 || Get<NumericUpDown>(reopened,"fragmentSize").Value!=400)
            throw new Exception("Состояние черновика не восстановлено после открытия книги");
        var editor=Get<RichTextBox>(reopened,"preparationText");
        editor.Select(0,1);editor.SelectedText="Ю";
        Get<Button>(reopened,"saveEdition").PerformClick();
        reopened.Close();
        using var edited=Open();
        if(Get<FragmentBoundaries.Plan?>(edited,"reviewedPlan")!=null || Get<Button>(edited,"readDrafts").Enabled)
            throw new Exception("После изменения текста показаны устаревшие результаты");
        if(network.Requests!=0)throw new Exception("Восстановление этапов обратилось к сети");
    }

    sealed class Offline:HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            throw new InvalidOperationException("Проверка восстановления без сети");
        }
    }

    private static async Task CheckDrafts(string root)
    {
        string text="Вода замерзает при снижении температуры ниже точки замерзания в обычных условиях.\nЛёд расширяется и поэтому занимает больше места в полностью заполненном сосуде.\nДавление растёт.\nСосуд трескается.\nЗа пределами отбора.";
        var p=BookStructure.FromText(text).Paragraphs;
        var baseline=new FragmentBoundaries.Fragment[]{new(1,2,0,p[1].Start),new(2,5,p[1].Start,p[3].End)};
        var final=new FragmentBoundaries.Fragment[]{new(1,3,0,p[2].Start),new(3,5,p[2].Start,p[3].End)};
        var plan=new FragmentBoundaries.Plan(baseline,final,[],[]);
        string folder=Path.Combine(root,"draft-check");
        var work=FragmentDrafts.Prepare(text,plan,folder,"test");
        for(int i=0;i<work.Length;i++)
            if(string.Concat(work[i].Input.Rows.Select(r=>r.Text))!=text[final[i].Start..final[i].End])
                throw new Exception("Черновик получил текст за пределами утверждённого фрагмента");
        var reading=new NonfictionPartReading.Reading("Вода",[new("Вода замерзает.","observation","Автор","author","",[1])],[],[]);
        var detail=new NonfictionPartReading.Detail("example","Лёд расширяется.","Автор",[2],1,"Пример");
        reading=reading with {Details=[detail,detail with {Thesis=-1},detail with {Thesis=2},detail with {Thesis=0}]};
        int calls=0;
        var candidate=await FragmentDrafts.Generate(work[0],(_,_,_)=>{
            if(++calls!=1)throw new Exception("Неверный номер тезиса вызвал повторный запрос.");
            return Task.FromResult<NonfictionPartReading.Reading?>(reading);
        },default, limits: new(MaximumReductionPercent: 100));
        var details=candidate.Edition.Reading.Details;
        if(!details.Select(d=>d.Thesis).SequenceEqual(new[]{1,0,0,0}) ||
           details.Any(d=>d.Text!=detail.Text || !d.Sources.SequenceEqual(detail.Sources)))
            throw new Exception("Исправление привязки потеряло текст, источник или верный номер.");
        var restored=FragmentDrafts.Restore(work[0], new(MaximumReductionPercent: 100))??throw new Exception("Черновик не восстановлен");
        if(!string.Equals(restored.Edition.Reading.Theses[0].Text,reading.Theses[0].Text) || !FragmentDrafts.Render(work[0],restored).StartsWith(@"{\rtf"))
            throw new Exception("Текст черновика не доступен в ридере");
        var linkedReading = reading with
        {
            Theses = [reading.Theses[0], new("Лёд расширяется.", "observation", "Автор", "author", "", [2])],
            Details = [],
            Links = [new([1], 2, "supports", "Пример", "", [1, 2])]
        };
        string raw = JsonSerializer.Serialize(linkedReading, NonfictionGraphModels.Json);
        string arrayTarget = raw.Replace("\"to\":2", "\"to\":[2]").Replace("\"to\": 2", "\"to\": [2]");
        if (arrayTarget == raw) throw new Exception("Не воспроизведён ответ со списком в поле to.");
        int reads = 0;
        var parsed = await FragmentDrafts.Generate(work[0], (prompt, input, ct) =>
            FragmentDrafts.Read((_, _, _) =>
            {
                if (++reads != 1) throw new Exception("Одиночный номер в массиве вызвал повторный запрос.");
                return Task.FromResult(arrayTarget);
            }, prompt, input, ct), default, limits: new(MaximumReductionPercent: 100));
        var link = parsed.Edition.Reading.Links.Single();
        if (link.To != 2 || !link.From.SequenceEqual(new[] { 1 }) || !link.Sources.SequenceEqual(new[] { 1, 2 }) ||
            FragmentDrafts.Restore(work[0], new(MaximumReductionPercent: 100))?.Edition.Reading.Links.Single().To != 2)
            throw new Exception("Черновик потерял связь, её источники или сохранённую цель.");
        try
        {
            RetellingProtocol.Parse<NonfictionPartReading.Reading>(arrayTarget.Replace("[2]", "[2,3]"));
            throw new Exception("Многозначная цель связи принята как одиночная.");
        }
        catch (JsonException error) when (error.Path?.EndsWith(".to", StringComparison.OrdinalIgnoreCase) == true) { }
        var edited=FragmentDrafts.Prepare(text.Replace("Вода","Соль"),plan,folder,"test");
        if(edited[0].File==work[0].File || edited[1].File!=work[1].File)throw new Exception("Неверное возобновление после правки");
        try
        {
            await FragmentDrafts.Generate(edited[0], (_,_,_) => Task.FromResult<NonfictionPartReading.Reading?>(
                reading with { Theses = [reading.Theses[0] with { Text = edited[0].Input.Rows[0].Text + edited[0].Input.Rows[1].Text }] }),
                default, limits: new(MaximumReductionPercent: 100));
            throw new Exception("Принят черновик длиннее заданного предела");
        }
        catch (FragmentDrafts.LengthRejected error)
        {
            if (error.Report.Fits || File.Exists(edited[0].File))
                throw new Exception("Отклонённый черновик записан как готовый");
        }
    }

    // Сначала сохраняется частичная работа, затем сценарий запускается снова. Это различает продолжение и
    // полное повторение уже оплаченных или локально выполненных операций.
    private static async Task CheckInterruptedDraft(string root)
    {
        string text=string.Join("\n",Enumerable.Repeat(new string('а',1400)+".",8));
        var span=new FragmentBoundaries.Fragment(1,9,0,text.Length);
        var plan=new FragmentBoundaries.Plan([span],[span],["Начало текста"],new double[8]);
        var work=FragmentDrafts.Prepare(text,plan,Path.Combine(root,Guid.NewGuid().ToString("N")),"test")[0];
        var seen=new HashSet<int>();
        var overlapSources=new List<int>();
        bool interrupt=true;
        Task<NonfictionPartReading.Reading?> Read(string prompt,object payload,CancellationToken token)
        {
            var packet=JsonSerializer.SerializeToElement(payload,NonfictionGraphModels.Json);
            int id=packet.GetProperty("core")[0].GetProperty("id").GetInt32();
            if(prompt==NonfictionPartReading.WindowPrompt)
            {
                if(interrupt && seen.Count==1)throw new OperationCanceledException();
                if(!seen.Add(id))throw new Exception("Повторный запрос готового окна черновика");
                id=packet.GetProperty("context")[0].GetProperty("id").GetInt32();
                overlapSources.Add(id);
            }
            else if(prompt==NonfictionPartReading.CombinePrompt)
            {
                var sources=packet.GetProperty("windows").EnumerateArray()
                    .Select(w=>w.GetProperty("theses")[0].GetProperty("sources")[0].GetInt32());
                if(!sources.SequenceEqual(overlapSources))throw new Exception("При сборке потеряна ссылка на стык окон");
            }
            else throw new Exception("Тезис из соседней строки того же фрагмента вызвал повторный запрос");
            NonfictionPartReading.Reading reading=new("Мысль",[new("Здесь сформулирован вывод.","observation","Автор","author","",[id])],[],[]);
            return Task.FromResult<NonfictionPartReading.Reading?>(reading);
        }
        var limits = new FragmentTextLimits(MaximumReductionPercent: 100);
        try{await FragmentDrafts.Generate(work,Read,default,limits:limits);throw new Exception("Не воспроизведена остановка");}
        catch(OperationCanceledException){}
        if(File.Exists(work.File))throw new Exception("Записан незавершённый черновик как готовый");
        interrupt=false;
        await FragmentDrafts.Generate(work,Read,default,limits:limits);
        if(FragmentDrafts.Restore(work,limits)==null || seen.Count<2)throw new Exception("Не восстановлены рабочие окна черновика");

        var shortPart=work.Input with {Rows=[work.Input.Rows[0]],Context=[work.Input.Rows[1]]};
        var external=new NonfictionPartReading.Reading("Мысль",[new("Чужая мысль.","observation","Автор","author","",[2])],[],[]);
        int calls=0;
        var rejected=await NonfictionPartReading.Draft(shortPart,(_,_,_)=>
            Task.FromResult<NonfictionPartReading.Reading?>(++calls==1?external:null),default,literary:true);
        if(calls==1 || rejected.Candidate!=null)throw new Exception("Принят тезис только из внешнего контекста");
    }

    // Изменяется объём отдельных фрагментов. Контрольный материал позволяет проверить область воздействия
    // сокращения.
    private static async Task CheckTargetedCompression(string root)
    {
        const string text = "При замерзании вода расширяется, то есть её объём при этом увеличивается. " +
            "В закрытом жёстком сосуде давление растёт и может повредить его стенки.";
        const string condition = "При замерзании вода расширяется.";
        const string consequence = "В закрытом жёстком сосуде давление может повредить стенки.";
        var span = new FragmentBoundaries.Fragment(1, 2, 0, text.Length);
        var plan = new FragmentBoundaries.Plan([span], [span], [""], [0]);
        var work = FragmentDrafts.Prepare(text, plan, Path.Combine(root, "targeted-compression"), "test")[0];
        var thesis = new NonfictionPartReading.Thesis(text, "observation", "Автор", "author", "", [1]);
        var details = new NonfictionPartReading.Detail[]
        {
            new("example", consequence, "Автор", [2], 1, "Иллюстрация последствия."),
            new("mechanism", "При этом увеличивается её объём.", "Автор", [1], 1, "Пояснение.")
        };
        var original = new NonfictionPartReading.Reading("Замерзание", [thesis], details, []);
        int drafts = 0, edits = 0, trims = 0, checks = 0;
        var limits = new FragmentTextLimits();
        var result = await FragmentDrafts.Generate(work, (_, _, _) =>
        {
            if (++drafts != 1) throw new Exception("Целевая коррекция не должна повторять полный разбор.");
            return Task.FromResult<NonfictionPartReading.Reading?>(original);
        }, default, limits: limits, edit: (operation, prompt, input, _, _) =>
        {
            var payload = JsonSerializer.SerializeToElement(input, NonfictionGraphModels.Json);
            if (operation == "thesis-fragment-compress")
            {
                edits++;
                string feedback = payload.GetProperty("feedback").GetString()!;
                if (edits == 2 && !feedback.Contains("Все исходные опоры"))
                    throw new Exception("Исправление не получило причину предыдущего отклонения.");
                string mechanism = edits == 1 ? "" : consequence + " " + consequence;
                var reply = new NonfictionLiteraryPass.Reply([new("d1", mechanism, []), new("t0", condition, []), new("d0", "", [])]);
                return Task.FromResult(JsonSerializer.Serialize(reply, NonfictionGraphModels.Json));
            }
            if (operation == "thesis-fragment-compress-block")
            {
                trims++;
                if (payload.GetProperty("text").GetString() != consequence + " " + consequence ||
                    payload.GetProperty("maxCharacters").GetInt32() >= consequence.Length * 2)
                    throw new Exception("Точечная правка не получила текст блока и его предел объёма.");
                return Task.FromResult(JsonSerializer.Serialize(new { options = new[]
                    { "Давление в закрытом жёстком сосуде неизбежно ломает стенки.", consequence } }));
            }
            if (prompt != FragmentCompression.MeaningPrompt || payload.GetProperty("original").GetArrayLength() != 2)
                throw new Exception("Сверка смысла не получила полный исходный текст.");
            checks++;
            return Task.FromResult(checks == 1
                ? """{"accepted":true,"reason":"Сверка условий.","issues":["Изменена вероятность повреждения."]}"""
                : """{"accepted":true,"reason":"Условие и вероятность сохранены.","issues":[]}""");
        });
        var reading = result.Edition.Reading;
        if (edits != 2 || trims != 1 || checks != 2 || !FragmentDrafts.Measure(work, result, limits).Fits ||
            reading.Theses.Single().Text != condition || !reading.Theses.Single().Sources.SequenceEqual(thesis.Sources) ||
            reading.Details.Single().Text != consequence || !reading.Details.Single().Sources.SequenceEqual(new[] {1, 2}))
            throw new Exception("Сокращение потеряло смысл, ссылки или приняло результат до сверки.");
    }

    private static async Task CheckMinimumDraftLength(string root)
    {
        string settings = Path.Combine(root, "legacy-length-limits.json");
        ResultStore.Text(settings, """{"MinimumReductionPercent":20,"MaximumAdditionPercent":30}""");
        var limits = FragmentTextLimits.Load(settings);
        if (limits.MaximumReduction != 70 || limits.MaximumAdditionPercent != 30)
            throw new Exception("Старая настройка не получила верхний предел сокращения.");
        var original = new FragmentDrafts.Size(2870, 402);
        foreach (var tooShort in new FragmentDrafts.Size[] {new(220, 30), new(860, 121), new(861, 120)})
            if (new FragmentDrafts.Compression(original, tooShort, limits).Fits)
                throw new Exception("Принят слишком короткий черновик.");
        if (!new FragmentDrafts.Compression(original, new(861, 121), limits).Fits)
            throw new Exception("Отклонён черновик на допустимой границе.");
        string advice = new FragmentDrafts.Compression(original, new(2494, 308), limits).Adjustment();
        if (!advice.Contains("Убери примерно 341 знаков") || !advice.Contains("Число слов уже в диапазоне"))
            throw new Exception("Корректировка по знакам не учитывает, что объём по словам уже подходит.");

        string text = "Вода при замерзании расширяется. В жёстком закрытом сосуде это вызывает рост давления и может повредить стенки.";
        var span = new FragmentBoundaries.Fragment(1, 2, 0, text.Length);
        var plan = new FragmentBoundaries.Plan([span], [span], ["Начало текста"], [0]);
        var work = FragmentDrafts.Prepare(text, plan, Path.Combine(root, "minimum-draft"), "test")[0];
        var compact = new NonfictionPartReading.Reading("Вода",
            [new("Лёд расширяется.", "observation", "Автор", "author", "", [1])], [], []);
        await FragmentDrafts.Generate(work, (_, _, _) => Task.FromResult<NonfictionPartReading.Reading?>(compact),
            default, limits: limits.WithoutMinimumLength);
        if (FragmentDrafts.Restore(work, limits) != null)
            throw new Exception("Слишком короткий сохранённый черновик восстановлен как готовый.");
        int calls = 0;
        var expanded = await FragmentDrafts.Generate(work, (prompt, payload, _) =>
        {
            calls++;
            if (!prompt.Contains("minimumCharacters") || calls > 1)
                throw new Exception("Потерян предел длины или сохранённый ответ запрошен заново.");
            var packet = JsonSerializer.SerializeToElement(payload, NonfictionGraphModels.Json);
            if (!packet.GetProperty("feedback").GetString()!.Contains("слишком короткое"))
                throw new Exception("Модель не получила причину повторной правки.");
            var bounds = packet.GetProperty("fragment").GetProperty("limits");
            var source = FragmentDrafts.Original(work.Input.Rows);
            if (bounds.GetProperty("minimumCharacters").GetInt32() != limits.MinRetained(source.Characters) ||
                bounds.GetProperty("minimumWords").GetInt32() != limits.MinRetained(source.Words) ||
                bounds.GetProperty("targetCharacters").GetInt32() <= limits.MinRetained(source.Characters) ||
                bounds.GetProperty("targetWords").GetInt32() >= limits.MaxRetained(source.Words) ||
                !prompt.Contains("Верни только исправленный JSON"))
                throw new Exception("В промпте нет рабочего диапазона, ориентира или самопроверки итогового ответа.");
            return Task.FromResult<NonfictionPartReading.Reading?>(compact with
            {
                Theses = [compact.Theses[0] with {Text = "При замерзании вода расширяется, и давление в закрытом сосуде растёт.", Sources = [1, 2]}]
            });
        }, default, limits: limits);
        if (calls != 1 || !FragmentDrafts.Measure(work, expanded, limits).Fits || FragmentDrafts.Restore(work, limits) == null)
            throw new Exception("Расширенный черновик не принят или не восстановлен.");

        var longWork = work with { File = Path.Combine(Path.GetDirectoryName(work.File)!, "long.json") };
        int longCalls = 0;
        var shortened = await FragmentDrafts.Generate(longWork, (_, payload, _) =>
        {
            if (++longCalls == 1)
                return Task.FromResult<NonfictionPartReading.Reading?>(compact with
                {
                    Theses = [compact.Theses[0] with { Text = text, Sources = [1, 2] }]
                });
            var feedback = JsonSerializer.SerializeToElement(payload, NonfictionGraphModels.Json).GetProperty("feedback").GetString()!;
            if (longCalls != 2 || !feedback.Contains("слишком длинное") || !feedback.Contains("Убери повторы"))
                throw new Exception("Не запрошена одна целевая корректировка слишком длинного черновика.");
            return Task.FromResult<NonfictionPartReading.Reading?>(expanded.Edition.Reading);
        }, default, limits: limits);
        if (longCalls != 2 || !FragmentDrafts.Measure(longWork, shortened, limits).Fits)
            throw new Exception("Слишком длинный черновик не исправлен.");

        var excerptOnly = expanded with { Fragment = JsonSerializer.SerializeToElement(new { core = Array.Empty<string>() }) };
        var verified = await NonfictionPartReading.Verify(work.Input, excerptOnly, (payload, _, _) =>
        {
            var input = JsonSerializer.SerializeToElement(payload, NonfictionGraphModels.Json);
            var rows = input.GetProperty("fragment").GetProperty("core");
            if (rows.GetArrayLength() != work.Input.Rows.Length)
                throw new Exception("Сверка исходного черновика получила неполный оригинал.");
            return Task.FromResult<NonfictionPartReading.Review?>(new(true, "Опоры совпадают."));
        }, null, default, fullSource: true);
        if (verified.Edition?.Reading != expanded.Edition.Reading)
            throw new Exception("Сверка без переписывания изменила текст черновика.");
        int repairCalls = 0;
        var (repaired, _) = await NonfictionPartReading.Revise(work.Input, expanded, (prompt, payload, _) =>
        {
            if (++repairCalls == 1)
                return Task.FromResult<NonfictionPartReading.Reading?>(expanded.Edition.Reading with
                {
                    Theses = [expanded.Edition.Reading.Theses[0] with { Sources = [1, 832] }]
                });
            var invalid = JsonSerializer.SerializeToElement(payload, NonfictionGraphModels.Json)
                .GetProperty("errors").GetProperty("thesesWithInvalidSources")[0];
            if (repairCalls != 2 || invalid.GetProperty("invalidIds")[0].GetInt32() != 832 ||
                !prompt.Contains("Не используй поле paragraph как ссылку"))
                throw new Exception("Правка не получила точное замечание о номере абзаца вместо ссылки.");
            return Task.FromResult<NonfictionPartReading.Reading?>(expanded.Edition.Reading);
        }, default, literary: true, limits: limits);
        if (repairCalls != 2 || repaired?.Edition.Reading != expanded.Edition.Reading)
            throw new Exception("Неверная ссылка сорвала исправление правки.");
        var numberedInput = work.Input with { Rows = work.Input.Rows.Select(row => row with { Paragraph = 832 }).ToArray() };
        var paragraphCitation = expanded.Edition.Reading with
        {
            Theses = [expanded.Edition.Reading.Theses[0] with { Sources = [1, 832] }]
        };
        int normalizedCalls = 0;
        var (normalized, _) = await NonfictionPartReading.Revise(numberedInput, expanded, (_, _, _) =>
        {
            if (++normalizedCalls != 1) throw new Exception("Точная ссылка на абзац потребовала повторной генерации.");
            return Task.FromResult<NonfictionPartReading.Reading?>(paragraphCitation);
        }, default, literary: true, limits: limits, resolveParagraphReferences: true);
        if (normalized?.Edition.Reading.Theses[0] is not { } thesis ||
            !thesis.Sources.SequenceEqual(new[] { 1, 2 }) || thesis.Text != expanded.Edition.Reading.Theses[0].Text)
            throw new Exception("Приведение адреса абзаца изменило текст или его опоры.");
    }

    private static void CheckEmbeddingWindows()
    {
        string text = new string('л', 2000) + new string('п', 2000);
        foreach (var (target, width) in new[] { (5000, 750), (10000, 1500), (110, 17) })
        {
            int size = FragmentBoundaries.EmbeddingWindowSize(target);
            var windows = FragmentBoundaries.EmbeddingWindows(text, 0, 2000, text.Length, size);
            if (windows[0] != new string('л', width) || windows[1] != new string('п', width))
                throw new Exception($"Неверное окно эмбеддера для размера {target}");
        }
        var edges = FragmentBoundaries.EmbeddingWindows(text, 1980, 2000, 2050, 750);
        if (edges[0] != new string('л', 20) || edges[1] != new string('п', 50))
            throw new Exception("Окно эмбеддера вышло за пределы выбранного текста");
    }

    private static void CheckFullFragmentReview()
    {
        string text=string.Join("\r\n\r\n", Enumerable.Range(0,8).Select(i => $"Абзац {i+1} «{new string('я',1500)}»"));
        var paragraphs=BookStructure.FromText(text).Paragraphs;
        const int left=1, seam=4, right=7;
        int[] options=[3,5];
        using var doc=JsonDocument.Parse(FragmentBoundaries.ReviewInput(text,paragraphs,left,seam,right,options));
        var input=doc.RootElement;
        void CheckSide(string side,int start,int end)
        {
            var rows=input.GetProperty(side).EnumerateArray().ToArray();
            var numbers=rows.Select(r=>r.GetProperty("number").GetInt32());
            string content=string.Concat(rows.Select(r=>r.GetProperty("text").GetString()));
            if(!numbers.SequenceEqual(Enumerable.Range(start+1,end-start)) || content!=text[paragraphs[start].Start..paragraphs[end-1].End])
                throw new Exception("Gemma должна получить все символы обоих соседних фрагментов в исходном порядке");
        }
        CheckSide("left",left,seam);
        CheckSide("right",seam,right);
        if(input.GetProperty("before").GetInt32()!=5 || !input.GetProperty("alternatives").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{4,6}))
            throw new Exception("Неверная нумерация стыков");
        var keep=new NonfictionParts.BoundaryMove(5,5,"keep","Есть два равноправных варианта");
        var move=new NonfictionParts.BoundaryMove(5,6,"move","Здесь завершается пример");
        int Position(NonfictionParts.BoundaryMove? choice)=>FragmentBoundaries.ApplyReview(choice,seam,options).Position;
        if(Position(keep)!=seam || Position(null)!=seam || Position(move with {Before=4})!=seam || Position(move with {MoveBefore=7})!=seam ||
           Position(move with {Reason=" "})!=seam || Position(move)!=5)
            throw new Exception("Границу эмбеддера можно сдвинуть только по однозначному допустимому решению");
    }
}
