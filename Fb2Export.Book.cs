// Публикует книгу и выбранные результаты в FB2. Сохранение варианта согласуется с записью в
// библиотечном каталоге.

using System.Xml.Linq;

namespace BookForm;

public static partial class Fb2Export
{
    internal const string ExportSourceLabel = "Источник ";

    public static string ExportBook(string root, LibraryBook book, IEnumerable<LibraryVariant> selection,
        string destination, CancellationToken token = default)
    {
        var results = selection.DistinctBy(v => v.Id).Select(variant =>
        {
            token.ThrowIfCancellationRequested();
            if (variant.BookId != book.Id || variant.Status != "Готов" || variant.ResultFile.Length == 0)
                throw new InvalidDataException("В экспорт можно включать только готовые варианты выбранной книги.");
            if (LibraryCatalog.IsThesisAttempt(variant) || variant.Method == ReaderEditions.Method) return (Result: (RetellingResult?)null, Variant: variant);
            var result = LibraryCatalog.OpenResult(root, variant);
            if (result.BookId != book.Id || result.Mode != variant.Mode || !ResultReadiness.Ready(result))
                throw new InvalidDataException("Сохранённый вариант изменился. Обновите библиотеку и выберите его заново.");
            return (Result: result, Variant: variant);
        }).OrderBy(entry => entry.Result?.Mode is not ("about" or QuickAbout.Mode)).ThenBy(entry => entry.Variant.Characters).ToArray();

        var document = Load(EnsureOriginal(root, book));
        BookCover.Read(LibraryCatalog.Resolve(root,book.Folder))?.AddTo(document);
        var original = document.Root ?? throw new InvalidDataException("Пустой оригинал FB2.");
        XNamespace ns = original.Name.Namespace;
        var mainBodies = original.Elements(ns + "body").Where(body => !Notes(body)).ToArray();
        if (mainBodies.Length == 0) throw new InvalidDataException("В оригинале отсутствует текст книги.");

        var originalAnchors = original.Elements(ns + "body").SelectMany(b => b.Descendants())
            .Where(e => e.Attribute("id") != null).ToLookup(e => (string)e.Attribute("id")!, StringComparer.Ordinal);
        var used = original.DescendantsAndSelf().Attributes("id").Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        int nextId = 0;
        string Anchor(XElement element)
        {
            if ((string?)element.Attribute("id") is { Length: > 0 } existing) return existing;
            string id;
            do { id = "bookabout-export-" + ++nextId; } while (!used.Add(id));
            element.SetAttributeValue("id", id);
            return id;
        }
        XElement Section(string title) => new(ns + "section", new XElement(ns + "title", new XElement(ns + "p", title)));

        var contents = Section("Оглавление");
        var body = new XElement(ns + "body", contents);
        var sourceExcerpts = Section("Источники из сохранённых редакций");
        foreach (var (result, variant) in results)
        {
            if (result == null || result.Mode == Nonfiction.Mode)
            {
                string model = variant.Stages.FirstOrDefault()?.Model ?? "";
                string title = result == null ? LibraryCatalog.MethodLabel(variant.Method) : RetellingProtocol.Label(Nonfiction.Mode);
                var edition = Section(title + (model.Length > 0 ? " (" + model + ")" : ""));
                AppendLinkedEdition(edition, Ensure(root, variant, result), variant.BookId);
                body.Add(edition);
                continue;
            }
            if(result.Mode==ThesisEdition.Mode)
            {
                string model=variant.Stages.FirstOrDefault(stage=>stage.Key=="writing")?.Model??"";
                var edition=Section(RetellingProtocol.Label(result.Mode)+(model.Length>0?" ("+model+")":""));
                foreach(var part in result.Parts)
                {
                    var chapter=Section(part.Title);
                    foreach(var paragraph in part.Paragraphs)AppendParagraph(chapter,paragraph);
                    edition.Add(chapter);
                }
                body.Add(edition);
                continue;
            }
            var section = Section(result.Mode is "about" or QuickAbout.Mode ? RetellingProtocol.Label(result.Mode) :
                "Пересказ — " + RetellingProtocol.Label(result.Mode));
            if(VolumeApproval.Note(result) is {Length:>0} note)
                section.Add(new XElement(ns+"annotation",new XElement(ns+"p",note)));
            if(result.Mode==QuickAbout.Mode)section.Add(new XElement(ns+"annotation",new XElement(ns+"p",QuickAbout.ResultScope(result))));
            XElement? passage=null;
            foreach(var paragraph in result.Parts.SelectMany(part=>part.Paragraphs)){
                if(passage==null||paragraph.Heading&&passage.Elements().Any(e=>e.Name!=ns+"title")){
                    passage=new XElement(ns+"section");section.Add(passage);
                }
                AppendParagraph(passage,paragraph);
            }
            body.Add(section);
        }
        var originalSection = Section("Оригинал");
        foreach (var source in mainBodies)
        {
            token.ThrowIfCancellationRequested();
            // In FB2 a body places its image before the title; a section puts it after the epigraphs.
            var prefix = new[] { "title", "epigraph", "image" };
            var opening = prefix.SelectMany(name => source.Elements(ns + name)).ToArray();
            var text = source.Elements().Except(opening).ToArray();
            var attributes = source.Attributes().Where(a => a.IsNamespaceDeclaration || a.Name == XNamespace.Xml + "lang").ToArray();
            if (opening.Length == 0 && attributes.Length == 0 && text.All(e => e.Name == ns + "section"))
                originalSection.Add(text);
            else
                originalSection.Add(new XElement(ns + "section", attributes, opening, text));
        }
        body.Add(originalSection);
        if (sourceExcerpts.Elements(ns + "section").Any()) body.Add(sourceExcerpts);

        void AppendLinkedEdition(XElement edition, ReaderPackage package, string bookId)
        {
            var manifest = ResultStore.Read<ReaderTraceManifest>(package.ManifestPath);
            if (manifest.BookId != bookId) throw new InvalidDataException("Карта тезисов относится к другой книге.");
            var saved = Load(package.RetellingPath);
            var sources = Load(package.OriginalPath).Root!.Elements(ns + "body").SelectMany(b => b.Descendants())
                .Where(e => e.Attribute("id") != null).ToLookup(e => (string)e.Attribute("id")!, StringComparer.Ordinal);
            edition.Add(saved.Root!.Elements(ns + "body").Elements(ns + "section"));
            var outputAnchors = edition.Descendants().Where(e => e.Attribute("id") != null)
                .ToLookup(e => (string)e.Attribute("id")!, StringComparer.Ordinal);
            foreach (var element in outputAnchors.SelectMany(group => group)) element.Attribute("id")!.Remove();

            var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
            var excerpts = Section(edition.Element(ns + "title")!.Value);
            foreach (var link in manifest.Links)
            {
                token.ThrowIfCancellationRequested();
                if (link.SourceIds.Length == 0) continue;
                var paragraph = FindAnchor(outputAnchors, link.ThesisId);
                if (paragraph.Name != ns + "p")
                    throw new InvalidDataException("Адрес тезиса не ведёт к абзацу.");
                int number = 0;
                foreach (string source in link.SourceIds.Distinct(StringComparer.Ordinal))
                {
                    if (!mapped.TryGetValue(source, out string? target))
                    {
                        var savedSource = FindAnchor(sources, source);
                        var matchingOriginal = originalAnchors[source].ToArray();
                        if (matchingOriginal.Length == 1 && matchingOriginal[0].Name == ns + "p" &&
                            !matchingOriginal[0].Ancestors(ns + "body").Any(Notes) &&
                            Normal(matchingOriginal[0].Value) == Normal(savedSource.Value))
                            target = source;
                        else
                        {
                            var excerpt = new XElement(ns + "p", savedSource.Value);
                            excerpts.Add(excerpt);
                            target = Anchor(excerpt);
                        }
                        mapped.Add(source, target);
                    }
                    paragraph.Add(" ", new XElement(ns + "a", new XAttribute(Xlink + "href", "#" + target),
                        ExportSourceLabel + ++number));
                }
            }
            if (excerpts.Elements(ns + "p").Any()) sourceExcerpts.Add(excerpts);
        }

        static XElement FindAnchor(ILookup<string, XElement> index, string id)
        {
            var matches = index[id].ToArray();
            return matches.Length == 1 ? matches[0] : throw new InvalidDataException("Не найден однозначный адрес в комплекте книги: " + id);
        }

        void AddEntries(XElement section, int depth)
        {
            token.ThrowIfCancellationRequested();
            string title = Normal(string.Join(" ", section.Element(ns + "title")?.Elements().Select(e => e.Value) ?? []));
            if (title.Length > 0)
            {
                contents.Add(new XElement(ns + "p", new string('\u00a0', depth * 3),
                    new XElement(ns + "a", new XAttribute(Xlink + "href", "#" + Anchor(section)), title)));
                depth++;
            }
            foreach (var child in section.Elements(ns + "section")) AddEntries(child, depth);
        }
        foreach (var section in body.Elements(ns + "section").Skip(1)) AddEntries(section, 0);

        // Keep the source description, styles, note bodies and binaries in the document.
        // Give the compilation its own identity so readers can keep its reading position.
        var description = original.Element(ns + "description") ?? throw new InvalidDataException("В оригинале отсутствует описание FB2.");
        var info = description.Element(ns + "document-info");
        string documentId = Guid.NewGuid().ToString("D");
        if (info == null)
        {
            info = new XElement(ns + "document-info",
                new XElement(ns + "author", new XElement(ns + "nickname", "BookAbout")),
                new XElement(ns + "program-used", "BookAbout"),
                new XElement(ns + "date", DateTime.Today.ToString("yyyy-MM-dd")),
                new XElement(ns + "id", documentId), new XElement(ns + "version", "1.0"));
            (description.Element(ns + "src-title-info") ?? description.Element(ns + "title-info"))?.AddAfterSelf(info);
        }
        else if (info.Element(ns + "id") is { } id) id.Value = documentId;
        else if (info.Element(ns + "version") is { } version) version.AddBeforeSelf(new XElement(ns + "id", documentId));
        mainBodies[0].AddBeforeSelf(body);
        foreach (var source in mainBodies) source.Remove();
        return SaveBookExport(document, book.Title, destination, token);
    }

    private static string SaveBookExport(XDocument document, string title, string destination, CancellationToken token)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        string name = new string(title.Take(100).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (name.Length > 0 && char.IsHighSurrogate(name[^1])) name = name[..^1];
        string stem = name.Length == 0 ? "BookAbout" : "BookAbout — " + name;
        string directory = Path.GetFullPath(destination);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            document.Declaration = new XDeclaration("1.0", "utf-8", null);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                document.Save(file, SaveOptions.DisableFormatting);
            for (int number = 1; ; number++)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(directory, stem + (number == 1 ? "" : $" ({number})") + ".fb2");
                try { File.Move(temporary, path); return path; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
        }
        finally { File.Delete(temporary); }
    }
}
