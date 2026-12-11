// Проверяет структуру JSON относительно ожидаемого контракта. Это отдельная проверка перед
// использованием полей ответа в предметном алгоритме.

using System.Text.Json;
namespace BookForm;

// Validate the structural contract before any GetString/GetProperty or record reader.
// Domain checks (evidence, coverage, identity and dependencies) remain with their owners.
internal static class ModelJsonShape
{
    internal static void Validate(JsonElement value,JsonElement schema,string path="$")
    {
        if(schema.TryGetProperty("type",out var type)){
            bool valid=type.GetString() switch{
                "object"=>value.ValueKind==JsonValueKind.Object,"array"=>value.ValueKind==JsonValueKind.Array,
                "string"=>value.ValueKind==JsonValueKind.String,"boolean"=>value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer"=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _),"number"=>value.ValueKind==JsonValueKind.Number,
                _=>throw new InvalidDataException("Unsupported response schema type: "+type.GetString())};
            if(!valid)throw new JsonException($"{path}: expected {type.GetString()}, received {value.ValueKind}.");
        }
        if(value.ValueKind==JsonValueKind.Object&&schema.TryGetProperty("properties",out var properties)){
            if(schema.TryGetProperty("required",out var required))foreach(var key in required.EnumerateArray())
                if(!value.TryGetProperty(key.GetString()!,out _))throw new JsonException($"{path}.{key.GetString()}: required field is missing.");
            foreach(var property in value.EnumerateObject())if(properties.TryGetProperty(property.Name,out var child))Validate(property.Value,child,path+"."+property.Name);
        }
        if(value.ValueKind==JsonValueKind.Array){
            int count=value.GetArrayLength();
            if(schema.TryGetProperty("minItems",out var minimum)&&count<minimum.GetInt32())
                throw new JsonException($"{path}: expected at least {minimum.GetInt32()} items, received {count}.");
            if(schema.TryGetProperty("maxItems",out var maximum)&&count>maximum.GetInt32())
                throw new JsonException($"{path}: expected at most {maximum.GetInt32()} items, received {count}.");
            if(schema.TryGetProperty("items",out var items)){
                int i=0;foreach(var item in value.EnumerateArray())Validate(item,items,$"{path}[{i++}]");
            }
        }
        if(schema.TryGetProperty("enum",out var allowed)&&!allowed.EnumerateArray().Any(item=>JsonElement.DeepEquals(item,value)))
            throw new JsonException($"{path}: value is not among the allowed IDs or values.");
    }
}
