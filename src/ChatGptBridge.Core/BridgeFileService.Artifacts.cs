using System.Text;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
namespace ChatGptBridge.Core;
public sealed partial class BridgeFileService
{
    private ToolResult ArtifactInfo(JsonObject a,CancellationToken ct)
    {
        var path=PathPolicy.RelativeArtifact(Required(a,"path"));var full=Path.Combine(root,path);
        using var parents=fs!.LockParent(full);using var input=fs.OpenRead(full,out var identity);
        CheckArtifactSize(input);
        return ToolResult.Ok(new(){["path"]=path.Replace('\\','/'),["size_bytes"]=input.Length,["sha256"]=StreamText.Hash(input,ct),["identity"]=identity,["modified_at"]=File.GetLastWriteTimeUtc(full).ToString("O"),["extension"]=Path.GetExtension(path).ToLowerInvariant(),["read_only"]=true});
    }
    private void CheckArtifactSize(FileStream input){if(input.Length>options.MaxReadFileBytes)throw new FilePolicyException("FILE_TOO_LARGE","Artifact analysis is limited to the configured read ceiling (maximum 128 MiB).");}
    private ToolResult InspectArtifact(JsonObject a,CancellationToken ct,bool package)
    {
        var path=PathPolicy.RelativeArtifact(Required(a,"path"));var ext=Path.GetExtension(path).ToLowerInvariant();
        if(!package&&ext is not (".dll" or ".exe"))throw new FilePolicyException("UNSUPPORTED_FILE_TYPE","inspect_pe requires a DLL or EXE.");
        var full=Path.Combine(root,path);using var parents=fs!.LockParent(full);using var input=fs.OpenRead(full,out _);CheckArtifactSize(input);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var hash=StreamText.Hash(input,deadline.Token);input.Position=0;
            var data=package?PackageInspector.InspectConfined(input,ext,deadline.Token,full):PeInspector.Inspect(input,deadline.Token);
            data["sha256"]=hash;data["size_bytes"]=input.Length;data["read_only"]=true;
            if(Encoding.UTF8.GetByteCount(data.ToJsonString())>BridgeProtocol.MaxContentBytes)throw new FilePolicyException("ANALYSIS_LIMIT","Analysis output exceeds the response budget.");
            return ToolResult.Ok(data);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return ToolResult.Fail("TIMEOUT","Artifact analysis deadline exceeded.");}
        catch(Exception e) when(e is BadImageFormatException or InvalidDataException or System.Xml.XmlException){return ToolResult.Fail("INVALID_ARTIFACT","Artifact is malformed or exceeds safe analysis limits. No target code was executed.");}
    }
    private ToolResult CompareArtifacts(JsonObject a,CancellationToken ct)
    {
        var first=ArtifactInfo(new(){["path"]=Required(a,"path")},ct).Data!;
        var second=ArtifactInfo(new(){["path"]=Required(a,"other_path")},ct).Data!;
        return ToolResult.Ok(new(){["first"]=first,["second"]=second,["identical"]=first["sha256"]!.GetValue<string>()==second["sha256"]!.GetValue<string>(),["comparison_scope"]="Sequential confined byte snapshots; inspect_pe provides additional metadata."});
    }
}
