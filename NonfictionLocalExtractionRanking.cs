// Подбирает тематически важные предложения и термины. Результат используется при отборе исходного
// материала для локального извлечения.

using System.Text.RegularExpressions;

namespace BookForm;

internal static partial class NonfictionLocalExtraction
{
    // Salience determines what the reader sees first. It never establishes evidence or deletes a source.
    private sealed record TopicSentence(Unit Unit, HashSet<string> Words);
    private static readonly Regex Words = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly Regex Number = new(@"\d", RegexOptions.Compiled);
    private static readonly Regex InformativeTitle = new(
        @"\b(?:при|если|только|зависит|приводит|обусловлен\w*|составля\w+|вызыва\w+|определя\w+|явля\w+|[^\W\d_]{4,}(?:ется|аются|яют|ает|яет|ует|ирует|ировали|ились|илась|ился))\b", Options);
    private static readonly Regex Contrast = new(
        @"^(?:однако|напротив|в отличие от|вместе с тем|с другой стороны|между тем|in contrast|however|by contrast)\b", Options);
    private static readonly Regex Predicate = new(
        @"\b(?:[а-яё]{2,}(?:ет|ит|ут|ют|ат|ят|ится|ется|ются|утся|атся|ятся|ете|ёте|ите|ал|ил|ел|али|или|ели|ала|ила|ела|ался|ился|лись)|есть|был[аио]?|можно|нельзя|способен|равен|должен|зависим|означает|является|is|was|were|are|can|cannot|means|depends)\b|\s[—–]\s", Options);
    private static readonly Regex Conversational = new(
        @"^(?:кажется,? что|казалось бы|представляете|пока вы читаете|давайте|подумаешь|как вы (?:знаете|понимаете)|вы можете (?:подумать|спросить))\b", Options);
    private static readonly Regex Navigation = new(
        @"^(?:впрочем,?\s+)?(?:оставим|верн[её]мся (?:к|теперь)|перейд[её]м к|обратимся (?:теперь )?к|поговорим (?:теперь )?о|посмотрим теперь|let us (?:turn|return) to)\b", Options);
    private static readonly HashSet<string> FunctionWords = new(StringComparer.Ordinal)
    {
        "будет","были","было","быть","вам","ведь","весь","вот","всего","всех","даже","если","есть","еще","ещё",
        "здесь","или","иногда","когда","конечно","который","которая","которые","которых","которое","которой",
        "может","можно","него","некоторые","очень","после","потом","почти","почему","потому","пока","самом",
        "себя","снова","своих","так","такая","такие","такого","такой","там","теперь","того","тоже","только",
        "уже","хотя","чего","чем","через","чтобы","что","эта","эти","этих","этого","этой","этом","этот","этим","этими","это",
        "about","also","been","being","from","have","into","more","only","some","that","their","there","these","they",
        "this","those","were","what","when","which","with","would"
    };

    private static HashSet<string> TopicSentences(Unit[] units, CancellationToken token)
    {
        var paragraphs = units.Where(u => !u.First.Heading && u.First.Context.Length == 0 && u.Text.Length > 0 &&
                !IsQuestion(u.Text) && !EmptyTurn.IsMatch(u.Text) && !BookStructure.IsSeparator(u.Text))
            .GroupBy(u => (u.First.Component,u.First.Paragraph))
            .Select(group => group.Select(u => new TopicSentence(u, Terms(u.Text))).ToArray()).ToArray();
        var frequencies = new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var paragraph in paragraphs)
        {
            token.ThrowIfCancellationRequested();
            foreach (string word in paragraph.SelectMany(x => x.Words).Distinct())
                frequencies[word] = frequencies.GetValueOrDefault(word) + 1;
        }
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var paragraph in paragraphs)
        {
            token.ThrowIfCancellationRequested();
            int length = paragraph.Length;
            var local = new Dictionary<string,int>(StringComparer.Ordinal);
            foreach (var sentence in paragraph)
                foreach (string word in sentence.Words) local[word] = local.GetValueOrDefault(word) + 1;
            var candidates = new List<(int Index,double Score,bool Substantive)>();
            var anchors = new SortedSet<int>();
            for (int i = 0; i < length; i++)
            {
                var sentence = paragraph[i];
                string text = sentence.Unit.Text;
                if (Navigation.IsMatch(text) || i > 0 && (SupplementalCue(text) != null && !IndependentDefinition.IsMatch(text) || Qualification.IsMatch(text) ||
                    text == paragraph[i-1].Unit.Text)) continue;
                double cohesion = sentence.Words.Sum(word => (local[word] - 1) *
                    Math.Log(1.0 + (double)paragraphs.Length / frequencies[word]));
                double score = cohesion / (1 + Math.Sqrt(sentence.Words.Count)) +
                    Math.Min(sentence.Words.Count, 13) * 0.18 + (i == 0 ? 1.0 : i == length-1 ? 0.5 : 0);
                bool signposted = Conclusion.IsMatch(text) || Contrast.IsMatch(text) || Definition.IsMatch(text) ||
                    Hypothesis.IsMatch(text) || Reported.IsMatch(text) || Refuted.IsMatch(text) || IndependentDefinition.IsMatch(text);
                bool quantified = Number.IsMatch(text) && (sentence.Words.Count >= 3 ||
                    sentence.Words.Count >= 2 && Predicate.IsMatch(text));
                bool substantive = signposted || quantified || sentence.Words.Count >= 5 && Predicate.IsMatch(text);
                if (signposted || quantified) anchors.Add(i);
                if (i > 0 && Continuation.IsMatch(text)) score -= 3;
                if (sentence.Words.Count < 3) score -= 4;
                if (Conversational.IsMatch(text)) score -= 4;
                candidates.Add((i,score,substantive));
            }
            if (candidates.Count == 0) continue;
            // A paragraph can develop several claims. Keep explicit conclusions, attributed positions
            // and quantified observations; choose a topical sentence in each substantial uncovered stretch.
            // All remaining passages stay independently addressable as authorial context.
            if (anchors.Count == 0) anchors.Add(Best(candidates));
            int cursor = 0;
            foreach (int anchor in anchors.Append(length).ToArray())
            {
                int first = cursor;
                while (cursor < candidates.Count && candidates[cursor].Index < anchor) cursor++;
                foreach (var stretch in candidates.GetRange(first, cursor-first).Chunk(5))
                    if (stretch.Length >= 3 && stretch.Any(x => x.Substantive)) anchors.Add(Best(stretch));
                if (cursor < candidates.Count && candidates[cursor].Index == anchor) cursor++;
            }
            foreach (int index in anchors) selected.Add(paragraph[index].Unit.First.Id);
        }
        return selected;

        static int Best(IEnumerable<(int Index,double Score,bool Substantive)> choices) =>
            choices.OrderByDescending(x => x.Substantive).ThenByDescending(x => x.Score).ThenBy(x => x.Index).First().Index;
    }

    private static HashSet<string> Terms(string text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Words.Matches(text.ToLowerInvariant()))
        {
            string word = match.Value;
            if (word.Length >= 3 && !FunctionWords.Contains(word)) terms.Add(word);
        }
        return terms;
    }
}
