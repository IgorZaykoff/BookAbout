// Формирует идентичность предшествующего текста и основу проверки перехода. Правка предыдущей части
// может потребовать повторной проверки соседнего стыка.

namespace BookForm;

public static class RetellingContinuity
{
    public static string Hash(RetellingPart? part){string text=string.Join("\n\n",part?.Paragraphs.Select(p=>p.Text)??[]);return ResultStore.Hash(text.Length>1200?text[^1200..]:text);}
    // Capture legacy predecessor evidence before publishing or editing any part.
    public static Dictionary<string,string> Baseline(string folder,IEnumerable<string> keys){
        var result=new Dictionary<string,string>();RetellingPart? previous=null;
        foreach(string key in keys){string path=Path.Combine(folder,"parts",key+".json");
            if(!File.Exists(path)){previous=null;continue;}
            var part=ResultStore.Read<RetellingPart>(path);result[key]=part.PredecessorHash??Hash(previous);previous=part;
        }return result;
    }
    public static MaterialRetellingReview.Risk Risk => new("transition",PromptSupplement.Continuity.Text);
}
