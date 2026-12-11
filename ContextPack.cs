// Укладывает материалы в доступный входной контекст. Текст и дополнительная информация конкурируют за
// один бюджет запроса.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;

namespace BookForm;

// Exact, reversible substitution. Positions, source IDs and the order of evidence
// stay unchanged; only repeated long text values move into the table.
internal static class ContextPack
{
    [BookPrompt(PromptRoute.All, "Передача источников · чтение компактной таблицы ссылок")]
    internal const string Instructions="\nCONTEXT TABLE: _sourceTable contains original text. A value {\"$source\":\"sN\"} means exactly that table string, not missing evidence. Resolve it before reasoning. Keep original source IDs in the output; table keys are not citation IDs.\n";
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static string Pack(string input)
    {
        JsonObject? root;try{root=JsonNode.Parse(input) as JsonObject;}catch(JsonException){return input;}
        if(root==null||root.ContainsKey("_sourceTable"))return input;
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        void Count(JsonNode? node){if(node is JsonObject obj){foreach(var p in obj){if(IsText(p.Key)&&p.Value is JsonValue v&&v.TryGetValue<string>(out var s)&&s.Length>=160)counts[s]=counts.GetValueOrDefault(s)+1;else Count(p.Value);}}else if(node is JsonArray a)foreach(var n in a)Count(n);}
        Count(root);var ids=counts.Where(p=>p.Value>1).Select((p,i)=>(p.Key,Id:"s"+(i+1))).ToDictionary(p=>p.Key,p=>p.Id,StringComparer.Ordinal);
        if(ids.Count==0)return input;
        void Replace(JsonNode? node){if(node is JsonObject obj){foreach(var p in obj.ToArray()){if(IsText(p.Key)&&p.Value is JsonValue v&&v.TryGetValue<string>(out var s)&&ids.TryGetValue(s,out var id))obj[p.Key]=new JsonObject{["$source"]=id};else Replace(p.Value);}}else if(node is JsonArray a)foreach(var n in a)Replace(n);}
        Replace(root);var table=new JsonObject();foreach(var pair in ids)table[pair.Value]=pair.Key;root["_sourceTable"]=table;
        string packed=root.ToJsonString(Json);return packed.Length+Instructions.Length+128<input.Length?packed:input;
    }
    private static bool IsText(string name)=>name is "Text" or "text" or "Quote" or "quote" or "SourceSentence" or "MatchedText";
}
