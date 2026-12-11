// Сравнивает координаты и оформление после импорта FB2. Диапазоны с Unicode и стилями проверяются по
// тексту, отображённому через RTF.

using BookForm;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

static class ImportFormattingChecks
{
    public static async Task Run(string root,Func<string,Func<Task>,Task> test,Action<bool,string> assert)
    {
        await test("fb2_linear_annotation_preserves_cleanup_paths_and_bodies",()=>{
            XNamespace ns="urn:fictionbook",other="urn:other";
            var titleInfo=new XElement(ns+"title-info",new XElement(ns+"book-title","Название"),
                new XElement(ns+"author",new XElement(ns+"first-name","Анна"),new XElement(ns+"last-name","Автор")));
            var first=new XElement(ns+"body",
                new XElement(ns+"title",new XElement(ns+"p","Название")),
                new XElement(ns+"p","© Автор, 2026"),new XElement(other+"p","© Другой автор, 2025"),
                new XElement(ns+"empty-line"),new XElement(ns+"p","ISBN: 978-1-23-456789-0"),
                new XElement(ns+"epigraph",new XElement(ns+"p","Эпиграф"),new XElement(ns+"p","Вторая строка")),
                new XElement(ns+"annotation",new XElement(ns+"p","Аннотация")),
                new XElement(ns+"section",new XElement(ns+"title",new XElement(ns+"p","Глава 1")),
                    new XElement(ns+"p","Начало рассказа."),new XElement(ns+"section",new XElement(ns+"p","Продолжение."))),
                new XElement(ns+"section",new XElement(ns+"title",new XElement(ns+"p","Авторские права")),new XElement(ns+"p","Все права защищены.")));
            var second=new XElement(ns+"body",new XElement(ns+"title",new XElement(ns+"p","Название")),new XElement(ns+"p","Новая часть."));
            var document=new XElement(ns+"FictionBook",titleInfo,new XElement(ns+"body",new XAttribute("name","notes"),new XElement(ns+"p","Примечание")),first,second);
            string original=document.ToString(SaveOptions.DisableFormatting);
            foreach(var bodies in new[]{new[]{first,second},Array.Empty<XElement>()}){
                var expected=LegacyFb2FrontMatter.Separate(bodies,titleInfo);var actual=Fb2FrontMatter.Separate(bodies,titleInfo);
                assert(CleanupDigest(actual)==CleanupDigest(expected),"FB2 body, exclusion order, source paths or metadata changed");
            }
            var cleanup=Fb2FrontMatter.Separate([first,second],titleInfo).Cleanup;
            assert(cleanup.Parts.All(p=>p.SourcePath.StartsWith("/FictionBook/body[2]/",StringComparison.Ordinal)),"Skipped notes body changed source numbering");
            assert(cleanup.Parts.Count(p=>p.SourcePath=="/FictionBook/body[2]/p[1]")==2,"Namespace-specific sibling numbering changed");
            assert(document.ToString(SaveOptions.DisableFormatting)==original,"Importer modified the caller's XML");
            return Task.CompletedTask;
        });
        await test("indexed_rtf_matches_original_for_styles_unicode_and_arbitrary_ranges",()=>{
            var body=XElement.Parse("""
                <body><section><title><p>Глава 😀</p></title>
                <p>Текст {со скобками} \ и <strong>жирный <emphasis>курсив</emphasis></strong>, <a href="#x">ссылка</a>, <strikethrough>зачёркнуто</strikethrough>, x<sup>2</sup> H<sub>2</sub>O и <code>код</code>.</p>
                <empty-line/><subtitle>Подзаголовок</subtitle>
                <epigraph><p>Цитата «ёжик» 🐈.</p><text-author>Автор</text-author></epigraph>
                <cite><p>Другой отрывок.</p></cite><poem><stanza><v>Строка стихотворения.</v></stanza></poem>
                <p>Конец.</p></section></body>
                """);
            var formatting=new List<BookParagraphFormat>();var structure=BookStructure.FromFb2([body],formatting);
            var formatted=new BookDocument("fixture.fb2","RTF","",structure.Text,"",structure.Paragraphs,structure.Boundaries,formatting.ToArray());
            var legacy=new BookDocument("fixture.txt","Legacy","","Глава 1\n\nСтрока\t😀 {текст} \\\nСледующий абзац.\n\nКонец.\n","");
            var books=new[]{formatted,formatted with{Paragraphs=null,Boundaries=null},legacy,
                formatted with{Formatting=formatted.Formatting!.Reverse().ToArray()},
                formatted with{Paragraphs=formatted.Paragraphs!.Reverse().ToArray()}};
            foreach(var book in books){
                var ranges=new List<(int Start,int End)>{(0,0),(0,book.Text.Length),(book.Text.Length,book.Text.Length)};
                foreach(var p in BookStructure.For(book).Paragraphs){ranges.Add((p.Start,p.End));ranges.Add((p.Start,p.Start));ranges.Add((p.End,p.End));}
                var random=new Random(71);
                for(int i=0;i<240;i++){int start=random.Next(book.Text.Length+1);ranges.Add((start,random.Next(start,book.Text.Length+1)));}
                foreach(var (start,end) in ranges)
                    assert(BookFormatting.ToRtf(book,start,end)==LegacyBookFormatting.ToRtf(book,start,end),$"RTF changed for {book.Path}, {start}..{end}");
            }
            // Replacing a loaded record must not reuse the old snapshot's formatting dictionary.
            var changed=formatted with{Formatting=formatted.Formatting!.Select(p=>p with{Runs=p.Runs.Select(r=>r with{Style=BookTextStyle.Bold|BookTextStyle.Italic|BookTextStyle.Underline|BookTextStyle.Strike|BookTextStyle.Superscript|BookTextStyle.Subscript|BookTextStyle.Code}).ToArray()}).ToArray()};
            assert(BookFormatting.ToRtf(changed,0,changed.Text.Length)==LegacyBookFormatting.ToRtf(changed,0,changed.Text.Length),"New book snapshot reused stale styles");
            return Task.CompletedTask;
        });
        await test("import_and_citation_cpu_comparison_preserves_output",()=>{
            var reports=new List<object>();
            var body=new XElement("body",new XElement("section",Enumerable.Range(0,3000).Select(i=>new XElement("p",$"Абзац {i}. Анна открыла дверь."))));
            Compare("fb2_import_3000_sibling_paragraphs",()=>LegacyFb2FrontMatter.Separate([body],null),()=>Fb2FrontMatter.Separate([body],null),CleanupDigest);
            string text=string.Join('\n',Enumerable.Range(0,2000).Select(i=>$"Абзац {i}. Текст книги 😀."));var structure=BookStructure.FromText(text);
            var formats=structure.Paragraphs.Select(p=>new BookParagraphFormat(p.Start,p.End,"paragraph",[new(0,p.End-p.Start,BookTextStyle.Normal)])).ToArray();
            var book=new BookDocument("benchmark.txt","Fixture","",text,"",structure.Paragraphs,structure.Boundaries,formats);
            var passages=Enumerable.Range(0,300).Select(i=>structure.Paragraphs[i*7919%structure.Paragraphs.Length]).ToArray();
            Compare("rtf_300_citations_from_2000_paragraphs",()=>Render(LegacyBookFormatting.ToRtf),()=>Render(BookFormatting.ToRtf),ResultStore.Hash);
            ResultStore.Write(Path.Combine(root,"import-format-benchmark.json"),reports);
            return Task.CompletedTask;

            string Render(Func<BookDocument,int,int,string> render)=>string.Concat(passages.Select(p=>render(book,p.Start,p.End)));
            void Compare<T>(string name,Func<T> baseline,Func<T> optimized,Func<T,string> digest)
            {
                var before=Measure(baseline,digest);var after=Measure(optimized,digest);
                assert(before.Digest==after.Digest,"CPU comparison changed output: "+name);
                reports.Add(new{Name=name,BeforeMilliseconds=before.Milliseconds,AfterMilliseconds=after.Milliseconds,BeforeAllocatedBytes=before.AllocatedBytes,AfterAllocatedBytes=after.AllocatedBytes,after.Digest});
                Console.WriteLine($"BENCH {name}: {before.Milliseconds:F2} -> {after.Milliseconds:F2} ms; {before.AllocatedBytes:N0} -> {after.AllocatedBytes:N0} bytes");
            }
            (double Milliseconds,long AllocatedBytes,string Digest) Measure<T>(Func<T> action,Func<T,string> digest)
            {
                string expected=digest(action());var times=new List<double>();var allocations=new List<long>();
                for(int i=0;i<3;i++){
                    long before=GC.GetAllocatedBytesForCurrentThread();var watch=Stopwatch.StartNew();T result=action();watch.Stop();
                    allocations.Add(GC.GetAllocatedBytesForCurrentThread()-before);times.Add(watch.Elapsed.TotalMilliseconds);
                    assert(digest(result)==expected,"Nondeterministic CPU fixture");
                }
                return (times.Order().ElementAt(1),allocations.Order().ElementAt(1),expected);
            }
        });
    }
    static string CleanupDigest((XElement[] Bodies,BookImportCleanup Cleanup) value)=>ResultStore.Hash(JsonSerializer.Serialize(new{
        Bodies=value.Bodies.Select(b=>b.ToString(SaveOptions.DisableFormatting)).ToArray(),value.Cleanup}));
}

// Frozen algorithms from 466a321 for exact output and local CPU comparisons.
static class LegacyFb2FrontMatter
{
    public const string Version = "fb2-front-matter-v1";
    private sealed record Location(string Path);
    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();
    private static bool IsBlock(XElement e) => e.Name.LocalName is "p" or "v" or "subtitle" or "text-author" or "td" or "th";
    private static XElement[] Blocks(XElement e) => e.DescendantsAndSelf().Where(x => IsBlock(x) && !x.Descendants().Any(IsBlock)).ToArray();
    private static bool IsRightsLine(string text) => Regex.IsMatch(Normalize(text),
        @"^(?:(?:©|\(c\)|copyright\b)\s*.*\b\d{4}\b.*|все права защищены\.?|all rights reserved\.?|ISBN[\s:]+[0-9Xx\-– ,]+|(?:УДК|ББК)[\s:]+[0-9].*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static bool IsRightsTitle(string text) => Regex.IsMatch(Normalize(text),
        @"^(?:авторские права|выходные данные|сведения об издании|copyright|publication details|imprint)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (XElement[] Bodies, BookImportCleanup Cleanup) Separate(XElement[] source, XElement? titleInfo)
    {
        var metadata = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value) { if (!string.IsNullOrWhiteSpace(value)) metadata.Add(Normalize(value)); }
        Add(titleInfo?.Elements().FirstOrDefault(e => e.Name.LocalName == "book-title")?.Value);
        foreach (var author in titleInfo?.Elements().Where(e => e.Name.LocalName == "author") ?? [])
        {
            string Part(string name) => author.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";
            Add(string.Join(" ", new[] { Part("first-name"), Part("middle-name"), Part("last-name") }.Where(s => s.Length > 0)));
            Add(string.Join(" ", new[] { Part("last-name"), Part("first-name"), Part("middle-name") }.Where(s => s.Length > 0)));
            Add(Part("nickname"));
        }
        var excluded = new List<ExcludedBookPart>();
        var bodies = source.Select(b => new XElement(b)).ToArray();
        for (int i = 0; i < bodies.Length; i++)
        {
            int originalIndex = source[i].ElementsBeforeSelf().Count(e => e.Name.LocalName == "body") + 1;
            Annotate(bodies[i], $"/FictionBook/body[{originalIndex}]");
        }
        bool narrativeStarted = false;
        foreach (var body in bodies)
        {
            // Explicit rights-only sections may also occur after the story. Never strip isolated
            // copyright words from narrative paragraphs or arbitrary quotations within chapters.
            foreach (var section in body.Elements().Where(e => e.Name.LocalName == "section").ToArray())
            {
                var title = section.Elements().FirstOrDefault(e => e.Name.LocalName == "title");
                if (title != null && IsRightsTitle(title.Value) && RightsOnly(section, title))
                    Exclude(section, "Выходные данные / авторские права");
            }
            if (!narrativeStarted) narrativeStarted = CleanPrefix(body, true);
        }
        return (bodies, new(Version, excluded.ToArray()));

        void Annotate(XElement element, string path)
        {
            element.AddAnnotation(new Location(path));
            foreach (var child in element.Elements())
            {
                int ordinal = child.ElementsBeforeSelf().Count(e => e.Name == child.Name) + 1;
                Annotate(child, $"{path}/{child.Name.LocalName}[{ordinal}]");
            }
        }
        bool CoverTitle(XElement title)
        {
            var lines = Blocks(title).Select(p => Normalize(p.Value)).Where(s => s.Length > 0).ToArray();
            return lines.Length > 0 && lines.All(metadata.Contains);
        }
        bool RightsOnly(XElement element, XElement? heading = null)
        {
            var lines = Blocks(element).Where(p => heading == null || !p.Ancestors().Contains(heading))
                .Select(p => Normalize(p.Value)).Where(s => s.Length > 0).ToArray();
            return lines.Length > 0 && lines.All(IsRightsLine);
        }
        void Exclude(XElement element, string kind)
        {
            var blocks = Blocks(element);
            excluded.Add(new(kind, element.Annotation<Location>()!.Path,
                string.Join("\n", blocks.Select(p => Normalize(p.Value))),
                element.ToString(SaveOptions.DisableFormatting), blocks.Count(p => Normalize(p.Value).Length > 0)));
            element.Remove();
        }
        bool CleanPrefix(XElement container, bool bookLevel)
        {
            foreach (var child in container.Elements().ToArray())
            {
                switch (child.Name.LocalName)
                {
                    case "empty-line": case "image":
                        continue;
                    case "title":
                        if (!bookLevel || !CoverTitle(child)) return true; // Chapter/story titles always stay.
                        Exclude(child, "Титульный блок");
                        continue;
                    case "epigraph":
                        if (!bookLevel) return true;
                        // Only a book-level opening epigraph/dedication before the first chapter.
                        // Chapter epigraphs are preserved because a non-cover title stops this walk.
                        Exclude(child, "Вступительный эпиграф / посвящение");
                        continue;
                    case "annotation":
                        Exclude(child, "Аннотация");
                        continue;
                    case "section":
                        if (RightsOnly(child)) { Exclude(child, "Выходные данные / авторские права"); continue; }
                        if (CleanPrefix(child, false)) return true;
                        continue;
                    case "cite": case "p":
                        if (RightsOnly(child)) { Exclude(child, "Выходные данные / авторские права"); continue; }
                        return true;
                    default:
                        // Unknown structures, poetry and ambiguous content are retained.
                        return true;
                }
            }
            return false;
        }
    }
}

static class LegacyBookFormatting
{
    public static string ToRtf(BookDocument book, int start, int end)
    {
        if (start < 0 || end < start || end > book.Text.Length) throw new ArgumentOutOfRangeException(nameof(start));
        var result = new StringBuilder(@"{\rtf1\ansi\deff0\uc1{\fonttbl{\f0 Georgia;}{\f1 Consolas;}}\viewkind4 ");
        var formatting = (book.Formatting ?? []).ToDictionary(p => p.Start);
        foreach (var p in BookStructure.For(book).Paragraphs.Where(p => p.Start < end && p.End > start))
        {
            formatting.TryGetValue(p.Start, out var format);
            string kind = format?.Kind ?? (p.Heading ? "title" : "paragraph");
            result.Append(@"\pard\plain\f0\fs24\sa120\sl320\slmult1 ");
            result.Append(kind switch
            {
                "title" => @"\qc\b\fs30\sb180\sa160 ",
                "subtitle" => @"\qc\b\sa140 ",
                "author" => @"\qr\i ",
                "epigraph" => @"\li900\ri180\i ",
                "cite" => @"\li360\ri360\i ",
                "verse" => @"\li360\sa0 ",
                _ => @"\qj\fi300 "
            });
            int from = Math.Max(start, p.Start), until = Math.Min(end, p.End);
            // A paragraph terminator becomes an RTF paragraph, never an invisible LF in a Win32 TextBox.
            if (until > from && book.Text[until - 1] == '\n') until--;
            for (int i = from; i < until;)
            {
                int relative = i - p.Start;
                var run = format?.Runs.FirstOrDefault(r => relative >= r.Start && relative < r.Start + r.Length);
                int stop = run == null ? until : Math.Min(until, p.Start + run.Start + run.Length);
                result.Append('{');
                var style = run?.Style ?? BookTextStyle.Normal;
                if (style.HasFlag(BookTextStyle.Bold)) result.Append(@"\b ");
                if (style.HasFlag(BookTextStyle.Italic)) result.Append(@"\i ");
                if (style.HasFlag(BookTextStyle.Underline)) result.Append(@"\ul ");
                if (style.HasFlag(BookTextStyle.Strike)) result.Append(@"\strike ");
                if (style.HasFlag(BookTextStyle.Superscript)) result.Append(@"\super ");
                if (style.HasFlag(BookTextStyle.Subscript)) result.Append(@"\sub ");
                if (style.HasFlag(BookTextStyle.Code)) result.Append(@"\f1 ");
                for (; i < stop; i++)
                {
                    char c = book.Text[i];
                    if (c is '\\' or '{' or '}') result.Append('\\').Append(c);
                    else if (c == '\n') result.Append(@"\par ");
                    else if (c == '\t') result.Append(@"\tab ");
                    else if (c > 127) result.Append(@"\u").Append((short)c).Append('?');
                    else result.Append(c);
                }
                result.Append('}');
            }
            result.Append(@"\par ");
        }
        return result.Append('}').ToString();
    }
}
