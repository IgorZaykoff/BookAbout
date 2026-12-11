namespace BookForm;

// A semantic protocol error must not be sent to a syntax-only JSON repair model.
// One evidence-aware repair, cached by original response and error, is allowed.
internal static class FragmentRequests
{
    internal static async Task<FragmentAudit> ReadAudit(SignificanceSession session,string stage,string prompt,object input,Func<string,FragmentAudit> resolve,Action<FragmentAudit> validate,Action<FragmentAudit> validateIssue){
        try{return resolve(await Read(session,stage,prompt,input,r=>validate(resolve(r))));}
        catch(StoryBudgetException)when(CompactAuditInput(input) is not null){
            return await ReadAudit(session,stage+"-compact",prompt,CompactAuditInput(input)!,resolve,validate,validateIssue);
        }
        catch(InvalidDataException){
            var parsed=RetellingProtocol.Parse<FragmentAudit>(await session.Request(stage,prompt,input));
            if(parsed.Issues==null)throw new InvalidDataException("Audit must contain issues.");
            string raw=SignificanceSession.Serialize(parsed with{Coverage=parsed.Coverage??[]});
            return await RecoverAudit(raw,resolve,validate,async (finding,error)=>{
                var repair=new{original=input,invalidFinding=finding,validationError=error};
                string fixedRaw=await Read(session,stage+"-finding-"+SignificanceSession.Hash(finding)[..12],FragmentProtocol.Fidelity+"\nTARGETED EVIDENCE REPAIR: repair ONLY invalidFinding using original.original and original.edited. Return issues containing exactly this one finding with correct source q IDs and editable unit IDs. Do not re-emit coverage, unrelated findings or invent evidence. Preserve the meaning of the finding.",repair,r=>{
                    var one=resolve(SignificanceSession.Serialize(new FragmentAudit([],RetellingProtocol.Parse<FragmentFidelityResult>(r).Issues)));
                    if(one.Issues.Length!=1)throw new InvalidDataException("Targeted finding repair requires exactly one finding.");validateIssue(one);
                });
                return RetellingProtocol.Parse<FragmentFidelityResult>(fixedRaw).Issues.Single();
            });
        }
    }
    internal static object? CompactAuditInput(object input){
        var node=System.Text.Json.Nodes.JsonNode.Parse(SignificanceSession.Serialize(input))!.AsObject();
        if(node.ContainsKey("compactEvidenceLayout"))return null;
        bool changed=false;
        // Keep the complete text once, with its existing t addresses. Source
        // paragraphs remain untouched (essential for identifying speakers).
        if(node["edited"] is System.Text.Json.Nodes.JsonArray groups&&node["editedEvidence"] is System.Text.Json.Nodes.JsonArray evidence){
            foreach(var group in groups){group!.AsObject().Remove("Text");group.AsObject().Remove("text");}
            foreach(var unit in evidence)foreach(var quote in unit!["quotes"]!.AsArray())quote!.AsObject().Remove("paragraph");
            node["editedTextLocation"]="Complete edited text is in editedEvidence quotes in original order. edited contains group IDs and source IDs only. All t IDs are unchanged.";changed=true;
        }
        if(node["original"] is System.Text.Json.Nodes.JsonArray original){
            foreach(var unit in original){
                if(unit?["quotes"] is not System.Text.Json.Nodes.JsonArray quotes||quotes.Any(q=>q is not System.Text.Json.Nodes.JsonObject))continue;
                var rows=new System.Text.Json.Nodes.JsonArray();
                foreach(var q in quotes)rows.Add(new System.Text.Json.Nodes.JsonArray(q!["id"]?.DeepClone(),q["paragraph"]?.DeepClone(),q["text"]?.DeepClone()));
                unit!["quoteColumns"]=new System.Text.Json.Nodes.JsonArray("id","paragraph","text");unit["quotes"]=rows;changed=true;
            }
        }
        if(node["sourceRoles"] is System.Text.Json.Nodes.JsonObject ledger&&ledger["Bindings"] is System.Text.Json.Nodes.JsonArray bindings){
            var definitions=new System.Text.Json.Nodes.JsonArray();var rows=new System.Text.Json.Nodes.JsonArray();
            var known=new Dictionary<string,int>();
            foreach(var binding in bindings){
                var definition=new System.Text.Json.Nodes.JsonObject{
                    ["actor"]=binding!["Actor"]?.DeepClone(),["certainty"]=binding["Certainty"]?.DeepClone(),["evidence"]=binding["Evidence"]?.DeepClone()};
                string identity=definition.ToJsonString();
                if(!known.TryGetValue(identity,out int role)){role=definitions.Count;known.Add(identity,role);definitions.Add(definition);}
                rows.Add(new System.Text.Json.Nodes.JsonArray(binding["Unit"]?.DeepClone(),binding["Quote"]?.DeepClone(),System.Text.Json.Nodes.JsonValue.Create(role)));
            }
            node["sourceRoles"]=new System.Text.Json.Nodes.JsonObject{
                ["bindingColumns"]=new System.Text.Json.Nodes.JsonArray("unit","quote","roleIndex"),["bindings"]=rows,["roles"]=definitions,
                ["layout"]="Each binding row retains its source unit and q ID. roleIndex selects the zero-based roles entry containing the unchanged actor, certainty and original evidence. Repeated definitions are stored once; no binding is omitted."};
            changed=true;
        }
        if(!changed)return null;
        node["compactEvidenceLayout"]="Source quote rows follow quoteColumns: [id, paragraph, text]. The exact original text, order, paragraph ownership and q addresses are unchanged. Cite q IDs as usual.";
        return node;
    }
    internal static async Task<FragmentAudit> RecoverAudit(string raw,Func<string,FragmentAudit> resolve,Action<FragmentAudit> validate,Func<FragmentFinding,string,Task<FragmentFinding>> repair){
        var parsed=RetellingProtocol.Parse<FragmentAudit>(raw);
        // Coverage must already be complete and valid; recovery cannot mark a
        // missing check successful or discard an invalid finding.
        var coverage=resolve(SignificanceSession.Serialize(parsed with{Issues=[]}));validate(coverage);
        var findings=new List<FragmentFinding>();
        foreach(var finding in parsed.Issues){
            FragmentAudit One(FragmentFinding f)=>resolve(SignificanceSession.Serialize(parsed with{Issues=[f]}));
            FragmentAudit row;
            try{row=One(finding);validate(row);}
            catch(InvalidDataException error){row=One(await repair(finding,error.Message));validate(row);}
            findings.AddRange(row.Issues);
        }
        var result=coverage with{Issues=findings.ToArray()};validate(result);return result;
    }
    internal static async Task<string> Read(SignificanceSession session,string stage,string prompt,object input,Action<string> validate){
        string raw=await session.Request(stage,prompt,input);
        try{validate(raw);return raw;}
        catch(InvalidDataException error){
            var repair=new{original=input,previous=RetellingProtocol.Parse<System.Text.Json.JsonElement>(raw),validationError=error.Message};
            string fixedRaw=await session.Request(stage+"-protocol-repair",prompt+"\nPROTOCOL REPAIR: correct the concrete validation error in previous using original. Preserve valid decisions and prose. Evidence quotes must be exact contiguous spans from their named supplied source; no stitched or paraphrased quotes. Coverage quotes must occur in the actual edited text; if the meaning is absent mark missing. Never invent evidence to pass validation. Return the complete valid object.",repair);
            validate(fixedRaw);return fixedRaw;
        }
    }
}
