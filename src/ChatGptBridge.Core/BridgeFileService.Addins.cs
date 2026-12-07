using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using ChatGptBridge.Contracts;

namespace ChatGptBridge.Core;

public sealed partial class BridgeFileService
{
    private ToolResult InspectRevitAddins(JsonObject a,CancellationToken ct)
    {
        const int maxFiles=200,maxEntries=200,maxVisited=4096,maxXmlBytes=1024*1024,maxOutputBytes=48*1024;
        var directory=PathPolicy.Relative(a["directory"]?.GetValue<string>()??"",true);
        var addins=new JsonArray();var warnings=new JsonArray();var ids=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);var assemblies=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var watch=Stopwatch.StartNew();var files=0;var visited=0;var outputBytes=0;var truncated=false;
        var frames=new Stack<(IEnumerator<string> Entries,IDisposable Held)>();
        Push(Path.Combine(root,directory));
        try
        {
            while(frames.Count>0)
            {
                ct.ThrowIfCancellationRequested();
                if(files>=maxFiles||addins.Count>=maxEntries||visited>=maxVisited||outputBytes>=maxOutputBytes||watch.ElapsedMilliseconds>=2000){truncated=true;break;}
                string entry;
                try{if(!frames.Peek().Entries.MoveNext()){Pop();continue;}entry=frames.Peek().Entries.Current;}
                catch(Exception e) when(SkippableExploration(e)){Warn("", "DIRECTORY_UNAVAILABLE");Pop();continue;}
                visited++;
                var relative=Path.GetRelativePath(root,entry).Replace('\\','/');
                try
                {
                    var attributes=File.GetAttributes(entry);
                    if((attributes&FileAttributes.Directory)!=0)
                    {
                        PathPolicy.Relative(relative,true);
                        if(frames.Count>=32){truncated=true;continue;}
                        Push(entry);continue;
                    }
                    if(!entry.EndsWith(".addin",StringComparison.OrdinalIgnoreCase))continue;
                    PathPolicy.RelativeArtifact(relative);files++;
                    using var parents=fs!.LockParent(entry);using var input=fs.OpenRead(entry,out _);
                    if(input.Length>maxXmlBytes){Warn(relative,"FILE_TOO_LARGE");continue;}
                    using var reader=XmlReader.Create(input,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=maxXmlBytes,IgnoreComments=true,IgnoreProcessingInstructions=true});
                    var document=XDocument.Load(reader,LoadOptions.None);
                    if(document.Root?.Name.LocalName!="RevitAddIns"){Warn(relative,"INVALID_MANIFEST");continue;}
                    foreach(var node in document.Root.Elements().Where(n=>n.Name.LocalName=="AddIn"))
                    {
                        ct.ThrowIfCancellationRequested();
                        if(addins.Count>=maxEntries||watch.ElapsedMilliseconds>=2000){truncated=true;break;}
                        var id=Field(node,"AddInId");var assembly=Field(node,"Assembly",2000);var name=Field(node,"Name");var type=Clip(node.Attribute("Type")?.Value,256);
                        var status="missing";string? resolved=null;
                        if(assembly.Length>0)(status,resolved)=AddinAssembly(entry,assembly);
                        var item=new JsonObject{["manifest"]=relative,["name"]=name,["addin_id"]=id,["type"]=type,["assembly"]=assembly,["assembly_path"]=resolved,["assembly_status"]=status};
                        if(!Append(addins,item))break;
                        if(id.Length==0)Warn(relative,"MISSING_ADDIN_ID");else Count(ids,id);
                        if(assembly.Length==0)Warn(relative,"MISSING_ASSEMBLY");
                        if(resolved!=null)Count(assemblies,resolved);
                    }
                    if(outputBytes>=maxOutputBytes)break;
                }
                catch(XmlException){Warn(relative,"INVALID_XML");}
                catch(Exception e) when(SkippableExploration(e)){if(entry.EndsWith(".addin",StringComparison.OrdinalIgnoreCase))Warn(relative,"FILE_UNAVAILABLE");}
            }
        }
        finally{while(frames.Count>0)Pop();}
        return ToolResult.Ok(new(){["addins"]=addins,["warnings"]=warnings,["duplicate_ids"]=Duplicates(ids),["duplicate_assemblies"]=Duplicates(assemblies),["files_inspected"]=files,["truncated"]=truncated,["duplicate_scope"]="inspected_entries_in_registered_root",["limits"]=new JsonObject{["manifest_files"]=maxFiles,["addin_entries"]=maxEntries,["visited_entries"]=maxVisited,["xml_bytes"]=maxXmlBytes,["depth"]=32,["elapsed_ms"]=2000,["response_bytes"]=128*1024}});

        void Push(string full)
        {
            var held=fs!.LockDirectory(full);
            try{frames.Push((Directory.EnumerateFileSystemEntries(full,"*",new EnumerationOptions{AttributesToSkip=0,IgnoreInaccessible=false}).GetEnumerator(),held));}
            catch{held.Dispose();throw;}
        }
        void Pop(){var frame=frames.Pop();frame.Entries.Dispose();frame.Held.Dispose();}
        bool Append(JsonArray destination,JsonObject item)
        {
            var bytes=Encoding.UTF8.GetByteCount(item.ToJsonString())+1;
            if(outputBytes+bytes>maxOutputBytes){truncated=true;outputBytes=maxOutputBytes;return false;}
            destination.Add(item);outputBytes+=bytes;return true;
        }
        void Warn(string path,string code)=>Append(warnings,new JsonObject{["manifest"]=Clip(path,256),["code"]=code});
        JsonArray Duplicates(Dictionary<string,int> counts)
        {
            var groups=counts.Where(pair=>pair.Value>1).ToArray();if(groups.Length>50)truncated=true;
            var result=new JsonArray();
            foreach(var pair in groups.Take(50))
                if(!Append(result,new JsonObject{["value"]=Clip(pair.Key,256),["count"]=pair.Value}))break;
            return result;
        }
    }

    private (string Status,string? Relative) AddinAssembly(string manifest,string reference)
    {
        try
        {
            if(reference.Length>=2000||reference.Contains('\0'))return("invalid_reference",null);
            var path=reference.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar);
            if(path.StartsWith("\\\\",StringComparison.Ordinal)||path.StartsWith("//",StringComparison.Ordinal))return("external_reference",null);
            var full=Path.GetFullPath(path,Path.GetDirectoryName(manifest)!);
            if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return("external_reference",null);
            var relative=Path.GetRelativePath(root,full).Replace('\\','/');PathPolicy.RelativeArtifact(relative);
            // Open only after lexical confinement and retain the same native parent/identity checks as text reads.
            try{using var parents=fs!.LockParent(full);using var stream=fs.OpenRead(full,out _);return("exists",relative);}
            catch(FilePolicyException){return("denied",relative);}
            catch(IOException){return("missing_or_unavailable",relative);}
            catch(UnauthorizedAccessException){return("denied",relative);}
        }
        catch(FilePolicyException){return("denied",null);}
        catch(Exception e) when(e is ArgumentException or NotSupportedException or PathTooLongException){return("invalid_reference",null);}
    }
    private static string Field(XElement node,string name,int max=256)=>Clip(node.Elements().FirstOrDefault(e=>e.Name.LocalName==name)?.Value,max);
    private static string Clip(string? value,int max)=>string.IsNullOrWhiteSpace(value)?"":new string(value.Trim().Take(max).Select(c=>char.IsControl(c)?' ':c).ToArray());
    private static void Count(Dictionary<string,int> counts,string value)=>counts[value]=counts.GetValueOrDefault(value)+1;
}
