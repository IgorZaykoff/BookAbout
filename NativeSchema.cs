// Готовит нативный контракт структурированного ответа для поддерживаемых моделей. Описание схемы
// участвует как в отправке, так и в оценке размера запроса.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace BookForm;

internal static class NativeSchema
{
    internal static bool Supported(string model)=>model.StartsWith("gpt-4.1",StringComparison.Ordinal)||model.StartsWith("gpt-5",StringComparison.Ordinal)||model.StartsWith("gpt-6",StringComparison.Ordinal)||
        model=="gpt-4o"||model.StartsWith("gpt-4o-mini",StringComparison.Ordinal)||model.StartsWith("gpt-4o-2024-08",StringComparison.Ordinal)||model.StartsWith("gpt-4o-2024-11",StringComparison.Ordinal);
    internal static JsonNode Prepare(object schema)
    {
        var root=JsonSerializer.SerializeToNode(schema)!;
        // Keep provider decoding portable; the full local schema still enforces
        // cardinality, uniqueness and numeric constraints after generation.
        void Visit(JsonNode? node){if(node is JsonObject obj){
            foreach(string key in new[]{"uniqueItems","minItems","maxItems","minimum","maximum","minLength","maxLength","pattern"})obj.Remove(key);
            if(obj["type"]?.GetValue<string>()=="object"&&obj["properties"] is JsonObject properties){obj["additionalProperties"]=false;obj["required"]=new JsonArray(properties.Select(p=>(JsonNode?)JsonValue.Create(p.Key)).ToArray());}
            foreach(var p in obj.ToArray())if(p.Key=="properties"&&p.Value is JsonObject props){foreach(var f in props)Visit(f.Value);}else if(p.Key is "items" or "$defs" or "anyOf")Visit(p.Value);
        }else if(node is JsonArray a)foreach(var child in a)Visit(child);}
        Visit(root);return root;
    }
}
