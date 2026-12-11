// Меняет данные, от которых зависит кэш научпопа. Проверка отличает пригодный результат от ответа,
// подготовленного для другого входа.

using BookForm;

internal static class NonfictionInputCacheChecks
{
    internal static Task Run(string root, Func<string, Func<Task>, Task> test, Action<bool, string> assert) =>
        test("nonfiction_cache_refreshes_new_verified_leaves_and_editor_depends_on_baseline", async () =>
        {
            string data = Path.Combine(root, "cache-inputs-" + Guid.NewGuid().ToString("N"));
            var book = new BookDocument("cache.txt", "Калибровка", "", "Датчик измеряет давление при нагреве.", "");
            Task<RetellingResult> Run() => NonfictionPipeline.RunLocal(data, book, null, NonfictionLocalModel.SourceIdentity, default);
            var first = (await Run()).Nonfiction!;
            var repeat = (await Run()).Nonfiction!;
            assert(first.InputsHash != null && first.VerificationHash == repeat.VerificationHash, "Unchanged source version became stale");

            string folder = Path.Combine(data, "books", first.BookId);
            string archive = Path.Combine(folder, "chunks", ResultStore.Hash(Nonfiction.LegacyVersion + first.SourceHash),
                "retelling-nonfiction", "old", "nonfiction");
            var original = first.Sources.Single();
            var claim = new NonfictionClaim("c1", "При нагреве давление измеряет датчик.", "observation", "author", "", [], [original.Id]);
            var extraction = new NonfictionExtraction([claim], [new(original.Id, "claims", [claim.Id], "")]);
            var audit = new NonfictionExtractionAudit([new(claim.Id, "supported", "Формулировка соответствует оригиналу.")],
                [new(original.Id, "covered", "Смысл сохранён.")], []);
            ResultStore.Write(Path.Combine(archive, "source-index.json"), first.Sources);
            ResultStore.Write(Path.Combine(archive, "extraction", "w00000.json"), new NonfictionCheckpointImport.Leaf(extraction, audit));
            var restored = (await Run()).Nonfiction!;
            assert(restored.Claims.Single().Text == claim.Text && restored.InputsHash != first.InputsHash,
                "A new verified checkpoint was ignored by a stale source result");
            assert(NonfictionCacheInputs.Editor("model", first) != NonfictionCacheInputs.Editor("model", restored),
                "A changed baseline retained the final editor cache key");

            string package = Path.Combine(data, "identity.json");
            File.WriteAllText(package, "first");
            var time = File.GetLastWriteTimeUtc(package);
            string Signature() => NonfictionCacheInputs.Source(folder, first.SourceHash, book.Path, package, default);
            string oldHash = Signature();
            File.WriteAllText(package, "other");
            File.SetLastWriteTimeUtc(package, time);
            assert(Signature() != oldHash, "Portable package changed under the same path, length and timestamp");
        });
}
