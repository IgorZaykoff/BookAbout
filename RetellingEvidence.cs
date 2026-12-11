using System.Text.Json;
using System.Text.Json.Nodes;

namespace BookForm;

public static partial class RetellingProtocol
{
    private static object EvidenceSchema(string? input)
    {
        using var doc=input==null?null:JsonDocument.Parse(input);
        if(doc?.RootElement is {} root&&root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("current",out var rows)&&rows.ValueKind==JsonValueKind.Array){
            var allowed=rows.EnumerateArray().Where(r=>r.ValueKind==JsonValueKind.Object&&r.TryGetProperty("sentence",out var s)&&s.TryGetInt32(out _))
                .Select(r=>r.GetProperty("sentence").GetInt32()).Distinct().ToArray();
            if(allowed.Length>0)return new{type="integer",@enum=allowed};
        }
        return new{type="integer"};
    }
    // Legacy models sometimes copied the end component of s:sentence:start:end.
    // Recover only a consistent, unambiguous convention for the WHOLE response.
    // Never guess by proximity, local numbering or the wording of a fact.
    private static Dictionary<int,int>? RecoverEndOffsets(string raw,StoryWork work,List<string> warnings)
    {
        using var doc=JsonDocument.Parse(ModelJsonResponse.Unwrap(raw));
        var facts=doc.RootElement.EnumerateObject().FirstOrDefault(p=>p.Name.Equals("facts",StringComparison.OrdinalIgnoreCase)).Value;
        if(facts.ValueKind!=JsonValueKind.Array)return null;
        var numbers=new List<int>();
        foreach(var fact in facts.EnumerateArray()){
            if(fact.ValueKind!=JsonValueKind.Object)return null;
            var refs=fact.EnumerateObject().FirstOrDefault(p=>p.Name.Equals("evidence",StringComparison.OrdinalIgnoreCase)).Value;
            if(refs.ValueKind!=JsonValueKind.Array||refs.GetArrayLength()==0)return null;
            foreach(var reference in refs.EnumerateArray()){
                if(reference.ValueKind!=JsonValueKind.Number||!reference.TryGetInt32(out int number))return null;
                numbers.Add(number);
            }
        }
        var distinct=numbers.Distinct().ToArray();
        if(distinct.Length<2||distinct.Any(n=>work.Lines.Any(l=>l.Sentence==n)))return null;
        var mapping=new Dictionary<int,int>();
        foreach(int n in distinct){
            var matches=work.Lines.Where(l=>l.End==n).ToArray();
            if(matches.Length!=1)return null;
            mapping[n]=matches[0].Sentence;
        }
        // If the same whole response could refer to starts, it is ambiguous.
        if(distinct.All(n=>work.Lines.Any(l=>l.Start==n)))return null;
        warnings.Add("Восстановлены ссылки: модель указала конечные позиции строк вместо номеров предложений. Весь набор однозначно сопоставлен с исходным фрагментом: "+string.Join(", ",mapping.Select(p=>$"{p.Key} → {p.Value}"))+".");
        return mapping;
    }

    // Applied only on a cache miss. Keep legacy cache identities and responses reusable;
    // persist the actual wire input in the request trace.
    internal static GenerationRequest PrepareEvidenceRequest(GenerationRequest request)
    {
        if(!request.System.StartsWith("BOOK_RETELLING_PREPARE",StringComparison.Ordinal))return request;
        var input=JsonNode.Parse(request.Input) as JsonObject;
        if(input?["current"] is not JsonArray current)return request;
        foreach(string field in new[]{"current","sourceContext"})
            if(input[field] is JsonArray lines)foreach(var node in lines)
                if(node is JsonObject line){
                    line.Remove("id");line.Remove("Id");
                    line.Remove("Start");line.Remove("End");line.Remove("start");line.Remove("end");
                }
        input["evidenceRules"]="Each evidence value must be copied from current[].sentence. These are global sentence numbers, never character offsets, paragraph numbers, context references or local row numbers. Example: a row with sentence=42 is cited as evidence:[42].";
        // Model input is text, not HTML: use the same Unicode-preserving serializer
        // as every other significance request. Escaping each Cyrillic character
        // changes tokenization even though the parsed JSON has identical values.
        return request with{Input=SignificanceSession.Serialize(input),InputTokens=null};
    }
}
