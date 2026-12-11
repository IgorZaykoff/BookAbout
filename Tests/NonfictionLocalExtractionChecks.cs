// Контролирует локальное извлечение утверждений и данных из разных видов исходного текста. Важна
// прослеживаемость каждой карточки до строки оригинала.

using BookForm;

static class NonfictionLocalExtractionChecks
{
    internal static void Run(Action<bool, string> assert)
    {
        var book = new BookDocument("test.txt", "Расширение", "",
            "Глава I\nПродолжим. Почему меняется объём? По словам исследователя, газ расширялся при нагревании. " +
            "Этот вывод относится только к диапазону от 20 до 30 °C включительно. " +
            "Например, объём образца вырос на 0,7 %. Его измерили дважды. " +
            "Однако один опыт не исключает погрешности. Однако один опыт не исключает погрешности.\n" +
            "Предположим, что при иной температуре эффект исчезнет.\nГаз не расширялся при охлаждении.",
            "Это наблюдение ещё не доказывает гипотезу.");
        var (sources, _) = NonfictionSourceIndex.Build(book);
        var (extraction, audit) = NonfictionLocalExtraction.Build(sources, default);
        NonfictionValidation.Extraction(extraction, sources, sources);
        NonfictionValidation.ExtractionAudit(audit, extraction, sources);
        assert(NonfictionValidation.Passed(audit) && extraction.Coverage.Length == sources.Length,
            "Не все интервалы оригинала прошли проверку.");
        var first = extraction.Claims[0];
        assert(first.Stance == "reported" && first.Text.Contains("По словам исследователя") &&
            first.Text.Contains("только к диапазону от 20 до 30 °C") &&
            first.Conditions.Contains("от 20 до 30 °C") && !first.Text.Contains("0,7 %"),
            "Утрачена атрибуция или оговорка либо пример попал в основную формулировку.");
        var examples = sources.Where(s => NonfictionLocalExtraction.SupportKind(first, s) == "example").ToArray();
        assert(examples.Length == 2 && examples[0].Text.Contains("0,7 %") && examples[1].Text.Contains("дважды"),
            "Иллюстрация отделилась от своего продолжения.");
        var question = sources.Single(s => s.Text.Contains("Почему"));
        assert(NonfictionLocalExtraction.SupportKind(first, question) == "transition" && !first.Text.Contains("Почему"),
            "Подводка в форме вопроса превратилась в утверждение.");
        assert(extraction.Coverage.Any(r => r.Role == "rhetoric") &&
            extraction.Coverage.Any(r => r.Role == "structure") &&
            extraction.Coverage.Count(r => r.Role == "repetition") == 1,
            "Не учтены удалённые повторы, разметка или пустая авторская реплика.");
        assert(extraction.Claims.Any(c => c.Stance == "hypothetical" && c.Text.Contains("при иной температуре")) &&
            extraction.Claims.Any(c => c.Text.Contains("не расширялся")) &&
            extraction.Claims.Last().Stance == "author" && extraction.Claims.Last().Evidence.All(id => id.StartsWith("notes:",StringComparison.Ordinal)),
            "Смешаны гипотеза, отрицание или примечание.");

        var narrative = new BookDocument("narrative.txt", "Образцы", "",
            "Утро. Лаборатория открылась рано. Металл называют сплавом, если он содержит несколько элементов. " +
            "Пробу для наглядности поставили на дальнюю полку. Образец содержит 3 процента углерода.", "");
        var narrativeSources = NonfictionSourceIndex.Build(narrative).Sources;
        var (ranked, _) = NonfictionLocalExtraction.Build(narrativeSources, default);
        assert(ranked.Claims.Any(c => c.Kind == "definition" && c.Text.Contains("если")) &&
            ranked.Claims.Any(c => c.Text.Contains("3 процента углерода")) &&
            ranked.Claims.All(c => c.Text != "Утро.") &&
            ranked.Claims.Any(c => c.SupplementalKinds?.ContainsValue("context") == true),
            "Вводные детали стали самостоятельными тезисами либо пропало измерение или условие определения.");

        // Some existing book indices keep an abbreviation and the next proposition at one address.
        // Without distinct source intervals, keep both rather than dropping the example.
        var mixed = new BookDocument("unit.txt", "Температура", "",
            "Температура достигла 30 °C. Например, такую температуру измерили в колбе 2.", "");
        var mixedSources = NonfictionSourceIndex.Build(mixed).Sources;
        var (mixedExtraction, _) = NonfictionLocalExtraction.Build(mixedSources, default);
        NonfictionValidation.Extraction(mixedExtraction,mixedSources,mixedSources);
        assert(mixedSources.All(s => mixedExtraction.Claims.Any(c => c.Evidence.Contains(s.Id))) &&
            mixedExtraction.Claims.Any(c => c.Text.Contains("30 °C")), "Адрес рядом с единицей измерения был повреждён.");

        var antecedents = new BookDocument("scope.txt","Две модели","",
            "Наш прибор сконструировала лаборатория. Он измеряет 12 параметров одновременно. " +
            "Применима ли для описания вещества квантовая модель? Она позволяет предсказать 7 линий спектра.\n" +
            "Есть такая точка зрения: предел зависит от среды.", "");
        var anaphoricSource = NonfictionSourceIndex.Build(antecedents).Sources;
        var (anaphoric,_) = NonfictionLocalExtraction.Build(anaphoricSource, default);
        var instrument = anaphoric.Claims.Single(c => c.Text.Contains("12 параметров"));
        var quantum = anaphoric.Claims.Single(c => c.Text.Contains("7 линий"));
        assert(instrument.Text.StartsWith("Наш прибор") && instrument.Text.IndexOf("прибор",StringComparison.Ordinal) <
            instrument.Text.IndexOf("Он измеряет",StringComparison.Ordinal) &&
            quantum.Text.Contains("квантовая модель? Она") &&
            anaphoric.Claims.Single(c => c.Text.Contains("предел зависит")).Stance == "reported",
            "В кратком режиме местоимение осталось без своего предмета или интерпретация стала авторским фактом.");

        var longSentence = new BookDocument("long.txt", "Хроматограмма", "",
            "Образец " + string.Concat(Enumerable.Repeat("в одних и тех же условиях ", 120)) + "анализировали повторно.", "");
        var (longRows, _) = NonfictionSourceIndex.Build(longSentence);
        assert(longRows.Length > 1, "Тест не пересёк границу составного адреса.");
        var (longExtract, _) = NonfictionLocalExtraction.Build(longRows, default);
        assert(longExtract.Claims.Single().Text == longSentence.Text && longExtract.Claims[0].Evidence.Length == longRows.Length,
            "Пропала часть длинного исходного предложения.");

        var table = new[] {
            new NonfictionSource("body:0:2","body",1,1,0,2,"Ag","Материалы",false,
                "Таблица. Строка 2, столбец 1. Первая строка (не обязательно заголовки): Металл | Масса, мг. Текущая строка: Ag | 7."),
            new NonfictionSource("body:3:4","body",2,2,3,4,"7","Материалы",false,
                "Таблица. Строка 2, столбец 2. Первая строка (не обязательно заголовки): Металл | Масса, мг. Текущая строка: Ag | 7.")
        };
        var (tableExtract, tableAudit) = NonfictionLocalExtraction.Build(table, default);
        assert(tableExtract.Claims.Length == 1 && tableExtract.Claims[0].Evidence.SequenceEqual(table.Select(s => s.Id)) &&
            tableExtract.Claims[0].Text.Contains("Масса, мг") && tableExtract.Claims[0].Text.Contains("Ag | 7") &&
            NonfictionValidation.Passed(tableAudit), "Число из таблицы оторвалось от строки или единицы.");

        EvidenceLinks(assert);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { NonfictionLocalExtraction.Build(sources, stop.Token); throw new InvalidOperationException("Проигнорирована отмена."); }
        catch (OperationCanceledException) { }
    }

    private static void EvidenceLinks(Action<bool,string> assert)
    {
        var book = new BookDocument("reason.txt","Связи","",
            "Поток ослабел, поскольку давление упало.\n" +
            "Давление упало, поэтому поток мог ослабнуть.\n" +
            "Вода замёрзла, однако масло оставалось жидким.\n" +
            "Металл расширялся при нагревании. Например, медный стержень стал длиннее на 2 мм.\n" +
            "Вывод сохраняет силу. Это правило действует только для тонкой плёнки.\n" +
            "Исследователь сказал: «Поток усилился, поэтому клапан открыт».\n" +
            "Если нагреть газ, давление изменится, поэтому вывод условен.\n" +
            "Поток усилился, поэтому клапан открылся?\n" +
            "Показания записаны. Температура известна.\n" +
            "Поскольку проба остыла, сигнал уменьшился.\n" +
            "Перестройка возможна, только если сигнал сохранится.\n" +
            "В лаборатории, например, существовала традиция.\n" +
            "Сплав обладал одним, но серьёзным недостатком — прочность при нагревании падала.\n" +
            "Исследователи утверждают, что температура упала, поэтому объём изменился.\n" +
            "Была высказана версия: «Провели отдельное наблюдение. Корпус нагрелся, поэтому давление повысилось. Вопрос остаётся открытым».", "");
        var sources = NonfictionSourceIndex.Build(book).Sources;
        var (extraction,audit) = NonfictionLocalExtraction.Build(sources,default);
        var document = new NonfictionDocument("", "", "",sources,extraction.Claims,extraction.Coverage,[audit],[],[],[],[],[],"");
        var links = NonfictionEvidenceLinks.Build(document);
        assert(links.Any(l => l.Kind == "supports" && l.From.StartsWith("давление упало") && l.To == "Поток ослабел") &&
            links.Any(l => l.Kind == "consequence" && l.From == "Давление упало" && l.To.Contains("мог ослабнуть")) &&
            links.Any(l => l.Kind == "contrasts" && l.From.StartsWith("Вода") && l.To.Contains("масло")) &&
            links.Any(l => l.Kind == "illustrates" && l.From.Contains("2 мм") && l.To.Contains("Металл")) &&
            links.Any(l => l.Kind == "qualifies" && l.From.Contains("только для тонкой плёнки") && l.To.Contains("Вывод")) &&
            links.Any(l => l.Kind == "supports" && l.From.Contains("проба остыла") && l.To.Contains("сигнал уменьшился")) &&
            links.Any(l => l.Kind == "qualifies" && l.From.Contains("только если сигнал сохранится") && l.To.Contains("Перестройка")),
            "Потеряно направление вывода, иллюстрации, условия, сопоставления или основания внутри тезиса.");
        var ineligible = sources.Where(s => s.Paragraph is >= 6 and <= 9 or >= 12).Select(s => s.Id).ToHashSet();
        assert(links.All(l => !l.Evidence.Any(ineligible.Contains) &&
            sources.Any(s => l.Evidence.Contains(s.Id) && s.Text.Contains(l.From,StringComparison.Ordinal)) &&
            sources.Any(s => l.Evidence.Contains(s.Id) && s.Text.Contains(l.To,StringComparison.Ordinal)) &&
            extraction.Claims.Single(c => c.Id == l.Claim).Evidence.Intersect(l.Evidence).Count() == l.Evidence.Length),
            "Отказ эксперта, сомнение, метаречь или простое соседство превратились в аргумент.");
    }
}
