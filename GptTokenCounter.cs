// Оценивает запрос в токенах GPT с учётом служебного оформления сообщений. Оценка участвует в выборе
// размера запроса до отправки.

using Microsoft.ML.Tokenizers;
namespace BookForm;

// Plain-text GPT chat requests use o200k. Count the actual schema-bearing system
// message, not an arbitrary characters/token ratio. Reserve framing overhead too.
internal static class GptTokenCounter
{
    private static readonly Lazy<TiktokenTokenizer> Tokenizer=new(()=>TiktokenTokenizer.CreateForEncoding("o200k_base"));
    private static readonly object Gate=new();
    public static int Count(string system,string input)
    {
        lock(Gate)return Tokenizer.Value.CountTokens(system)+Tokenizer.Value.CountTokens(input)+64;
    }

    internal static int CountText(string text)
    {
        lock (Gate) return Tokenizer.Value.CountTokens(text);
    }
}
