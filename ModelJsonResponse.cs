// Снимает внешнее оформление ответа, прежде чем его разбирать. Внутренний JSON остаётся пригодным для
// проверки исходного содержимого модели.

namespace BookForm;

internal static class ModelJsonResponse
{
    // Some cloud models wrap JSON in a Markdown fence despite JSON mode.
    // Remove only one complete outer fence; never repair JSON or extract a guess from prose.
    internal static string Unwrap(string response)
    {
        string text=response.Trim();
        if(!text.StartsWith("```",StringComparison.Ordinal))return response;
        int firstLine=text.IndexOf('\n'),lastLine=text.LastIndexOf('\n');
        if(firstLine<3||lastLine<=firstLine||text[(lastLine+1)..].Trim()!="```")return response;
        string language=text[3..firstLine].Trim();
        if(language.Length>0&&!language.Equals("json",StringComparison.OrdinalIgnoreCase))return response;
        return text[(firstLine+1)..lastLine].Trim();
    }
}
