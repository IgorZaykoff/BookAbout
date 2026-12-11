// Описывает зависимости сохранённого артефакта. При повторном открытии сравниваются данные, от которых
// он построен, а не только присутствие файла.

using System.Text.Json;

namespace BookForm;

// A missing manifest is a legacy artifact, not a cache miss. Adoption requires a
// caller-supplied structural check; dependency changes never delete paid output.
internal sealed record ArtifactManifest(int Version,string Dependencies,string Content,bool Legacy,string Policy);
internal static class Artifacts
{
    internal static string Dependencies(object value)=>SignificanceSession.Hash(value);
    internal static bool TryRead<T>(string path,object dependencies,Func<T,bool> valid,out T value)
    {
        value=default!;if(!File.Exists(path))return false;
        string sidecar=path+".manifest",expected=Dependencies(dependencies);
        if(File.Exists(sidecar)){
            ArtifactManifest manifest;
            try{manifest=ResultStore.Read<ArtifactManifest>(sidecar);}
            catch(JsonException e){AppLog.Write("artifact.manifest.invalid",new{path},e);return false;}
            if(manifest.Version!=1||manifest.Dependencies!=expected||manifest.Content!=ResultStore.Hash(ResultStore.ReadText(path)))return false;
        }
        value=ResultStore.Read<T>(path);if(!valid(value))return false;
        if(!File.Exists(sidecar))Record(path,dependencies,true);
        return true;
    }
    internal static void Write<T>(string path,T value,object dependencies)
    {
        if(File.Exists(path)){
            string old=ResultStore.ReadText(path),archive=Path.Combine(Path.GetDirectoryName(path)!,"history",Path.GetFileNameWithoutExtension(path)+"-"+ResultStore.Hash(old)+".json");
            if(!File.Exists(archive))ResultStore.Text(archive,old);
        }
        ResultStore.Write(path,value);Record(path,dependencies,false);
    }
    internal static void Record(string path,object dependencies,bool legacy=false)=>ResultStore.Write(path+".manifest",
        new ArtifactManifest(1,Dependencies(dependencies),ResultStore.Hash(ResultStore.ReadText(path)),legacy,"artifact-v1"));
}
