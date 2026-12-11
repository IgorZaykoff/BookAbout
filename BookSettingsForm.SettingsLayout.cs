// Компонует экран настроек и справку по этапам. Изменение расположения контролов сохраняет их привязку
// к обработчикам формы.

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly DataGridView pipelineOrderGrid=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,BackgroundColor=Color.White,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.AllCells};
    private readonly TextBox exportFolder = new() {
        ReadOnly = true, Width = 490,
        Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BookAbout", "Экспорт")
    };
    private void InitializeSettingsParameters(){
        parametersPage.Padding=new(16);parametersPage.BackColor=BackColor;
        var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=true};parametersPage.Controls.Add(panel);
        void Heading(string text)=>panel.Controls.Add(new Label{Text=text,Font=new Font(Font.FontFamily,12,FontStyle.Bold),AutoSize=true,Margin=new(0,12,0,8)});
        FlowLayoutPanel Row(params Control[] controls){var row=new FlowLayoutPanel{Width=1090,Height=38,WrapContents=false,Margin=new(0,0,0,4)};row.Controls.AddRange(controls);panel.Controls.Add(row);return row;}
        Label Caption(string text)=>new(){Text=text,AutoSize=true,Margin=new(0,6,12,0)};
        Heading("Экспорт книги в FB2");
        var chooseExportFolder = new Button { Text = "Выбрать…", AutoSize = true };
        Row(Caption("Папка экспорта"), exportFolder, chooseExportFolder);
        chooseExportFolder.Click += (_, _) => {
            using var dialog = new FolderBrowserDialog {
                Description = "Выберите папку для экспорта книг FB2", UseDescriptionForTitle = true,
                SelectedPath = Directory.Exists(exportFolder.Text) ? exportFolder.Text : ""
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            exportFolder.Text = dialog.SelectedPath;
            SaveSettings();
        };
        Heading("Разбиение текста и локальная память");
        var sizes=(FlowLayoutPanel)chunkSize.Parent!;
        sizes.Dock=DockStyle.None;sizes.Anchor=AnchorStyles.Top|AnchorStyles.Left;sizes.Width=1090;sizes.Height=38;sizes.Margin=Padding.Empty;panel.Controls.Add(sizes);
        Row(releaseMemory);
        // Move the actual controls, so existing persistence and events remain intact.
        var oldModels=llmModel.Parent!;
        embeddingModel.Dock=DockStyle.None;embeddingModel.Width=650;Row(Caption("Эмбеддинги · LM Studio"),embeddingModel);
        Heading("Доступ к OpenAI");
        keyPanel.Dock=DockStyle.None;keyPanel.Anchor=AnchorStyles.Top|AnchorStyles.Left;keyPanel.Size=new(1090,38);keyPanel.ColumnStyles[2].Width=150;keyPanel.ColumnStyles[3].Width=120;panel.Controls.Add(keyPanel);
        providerNote.Dock=DockStyle.None;providerNote.Anchor=AnchorStyles.Top|AnchorStyles.Left;providerNote.Size=new(1090,42);panel.Controls.Add(providerNote);
        provider.Dock=llmModel.Dock=refreshModels.Dock=DockStyle.None;
        refreshModels.Width=150;refreshModels.Height=28;
        // Legacy assignments are still read when opening old standalone workflows.
        provider.Visible=llmModel.Visible=false;
        Row(refreshModels,provider,llmModel);
        oldModels.Dispose();
        var oldLabel=workPage.Controls.OfType<Label>().FirstOrDefault(c=>c.Text=="Источник LLM");oldLabel?.Dispose();
        panel.Controls.Add(new Label{Text="Точный ID локальной модели определяется по каталогу LM Studio.\nКлюч OpenAI хранится в защищённом хранилище.",Width=1090,Height=55,Margin=new(0,10,0,0)});
        foreach(var control in new Control[]{chunkSize,leftWindow,rightWindow,cosineThreshold})control.Leave+=(_,_)=>{if(persistSession&&!initializing)SaveSettings();};
        releaseMemory.CheckedChanged+=(_,_)=>{if(persistSession&&!initializing)SaveSettings();};
        embeddingModel.SelectedIndexChanged+=(_,_)=>{if(persistSession&&!initializing&&!refreshingStages&&!refreshing)SaveSettings();};
    }
    private void InitializePipelineReference(){
        pipelineReferencePage.Padding=new(16);pipelineReferencePage.BackColor=BackColor;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3};layout.RowStyles.Add(new(SizeType.Absolute,68));layout.RowStyles.Add(new(SizeType.Percent,100));layout.RowStyles.Add(new(SizeType.Absolute,55));
        layout.Controls.Add(new Label { Dock = DockStyle.Fill, Text =
            "По фрагментам: границы → черновик → сверка и правка → литературная редактура. " +
            "По графу: сущности → зависимости → структура → план → написание → проверка.\n" +
            "Доля книги на экране подготовки задаёт объём исходного текста от начала. " +
            "Таблица ниже описывает этапы прежнего конвейера." }, 0, 0);
        pipelineOrderGrid.DefaultCellStyle.WrapMode=DataGridViewTriState.True;pipelineOrderGrid.DefaultCellStyle.Padding=new(4);pipelineOrderGrid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        foreach(var (id,title,weight) in new[]{("order","Порядок",55),("stage","Этап",180),("difficulty","Сложность",75),("branch","Когда выполняется",180)}){int c=pipelineOrderGrid.Columns.Add(id,title);pipelineOrderGrid.Columns[c].FillWeight=weight;pipelineOrderGrid.Columns[c].SortMode=DataGridViewColumnSortMode.NotSortable;}
        int common=0;
        foreach(var stage in StageModels.All){
            var (order,branch)=stage.Id switch{
                "outline"=>("11а","Пересказ по смысловому плану"),"ratings"=>("11б","Пересказ с отбором по значимости"),
                "writing"=>("12а/б","Написание пересказа после плана / отбора"),"editing"=>("13а/б","При замечаниях или необходимости исправить объём"),"verification"=>("14а/б","Проверка частей, переходов и итогового пересказа"),
                "literary-plan"=>("11в","«О чём эта книга»: литературная оценка"),"literary-write"=>("12в","Литературный обзор после оценки"),"literary-audit"=>("13в","Проверка обзора; при замечаниях — доработка"),"copy-edit"=>("14в","Редактура проверенного обзора; затем итоговая проверка"),
                "json-repair"=>("По ошибке","В любом этапе, если ответ нарушает JSON-формат; одна попытка"),
                "nf-extract"=>("Н1","Научпоп · разбор текста и адреса источников на компьютере"),
                "nf-links"=>("Н2","Научпоп · связи по тексту и сохранённым основаниям"),
                "nf-write"=>("Н3","Научпоп · по оригиналу или редактура в выбранной локальной модели"),
                "nf-verify"=>("Н4","Научпоп · проверка структуры, покрытия и адресов на компьютере"),
                _=>( (++common).ToString(),stage.Id=="source-check"?"При существенных вопросах к оригиналу":"Общая подготовка")};
            string title=stage.Id switch{"nf-extract"=>"Индекс и тезисы","nf-links"=>"Связи","nf-write"=>"Изложение","nf-verify"=>"Проверка структуры и источников",_=>stage.Title};
            int row=pipelineOrderGrid.Rows.Add(order,title,stage.Group=="nonfiction"?"Локально":new string('★',stage.Difficulty),branch);pipelineOrderGrid.Rows[row].Tag=stage.Id;
        }
        layout.Controls.Add(pipelineOrderGrid,0,1);
        graphSources.AutoSize=false;graphSources.Dock=DockStyle.Fill;layout.Controls.Add(graphSources,0,2);
        pipelineReferencePage.Controls.Add(layout);
    }
}
