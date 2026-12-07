using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;

namespace ChatGptBridge.Core;

public sealed partial class BridgeFileService : IBridgeFileService, IDisposable
{
    private readonly FileServiceOptions options;
    private readonly string root,state;
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly Dictionary<string,Receipt> receipts=[];
    private readonly Dictionary<string,ReadCursor> readCursors=[];
    private readonly ConfinedFileSystem? fs,stateFs;
    private readonly OperationJournal? journal;
    private readonly FilePolicyException? startupError;
    private volatile bool writesEnabled,paused,disposed;
    public BridgeFileService(FileServiceOptions options)
    {
        this.options=options;root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));state=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.StateDirectory));writesEnabled=options.WritesEnabled;
        if(options.MaxReadFileBytes is < 4 or > BridgeProtocol.MaxReadFileBytes || options.MaxWriteFileBytes is < 4 or > BridgeProtocol.MaxWriteFileBytes || options.MaxWriteFileBytes>options.MaxReadFileBytes || options.MaxBackupBytes<options.MaxWriteFileBytes || options.MaxBackupBytes>1024L*1024*1024*1024) throw new ArgumentException("File and backup limits are outside the safe range.");
        if(string.IsNullOrWhiteSpace(options.WorkspaceId)||string.IsNullOrWhiteSpace(options.DeviceId)) throw new ArgumentException("Workspace and device IDs are required.");
        if(state.Equals(root,StringComparison.OrdinalIgnoreCase)||state.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("State must be outside the project root.");
        if(!OperatingSystem.IsWindows()&&!options.AllowUnsupportedPlatformForTests) {startupError=new("UNSUPPORTED_PLATFORM","Production file operations require Windows 11 on local NTFS.");return;}
        try {Directory.CreateDirectory(state);stateFs=new(state);journal=new(state);fs=new(root);journal.BindRoot(options.DeviceId,options.WorkspaceId,root,fs.Identity);}catch(FilePolicyException e){startupError=e;fs?.Dispose();stateFs?.Dispose();}catch(IOException){startupError=new("STORAGE_UNAVAILABLE","Protected project or state storage could not be opened.");fs?.Dispose();stateFs?.Dispose();}
    }
    public void SetAccess(bool writesEnabled,bool paused) {this.writesEnabled=writesEnabled;this.paused=paused;}
    public async Task<ToolResult> ExecuteAsync(string tool,JsonObject arguments,CancellationToken cancellationToken=default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if(disposed) return ToolResult.Fail("UNAVAILABLE","File service has stopped.");
            if(tool=="get_operation_status" && journal!=null) return Status(arguments);
            if(startupError!=null)throw startupError;
            if(tool=="project_info") {fs!.ValidateRoot();return ToolResult.Ok(new(){["workspace_id"]=options.WorkspaceId,["projectRoot"]=root,["deviceId"]=options.DeviceId,["writesEnabled"]=writesEnabled,["paused"]=paused,["supportedProductionPlatform"]=OperatingSystem.IsWindows()});}
            if(Required(arguments,"workspace_id")!=options.WorkspaceId) throw new FilePolicyException("WORKSPACE_CHANGED","Call project_info to obtain the active workspace.");
            if(paused)throw new FilePolicyException("PAUSED","Local file access is paused.");fs!.ValidateRoot();
            cancellationToken.ThrowIfCancellationRequested();
            return tool switch {"get_file_info"=>ArtifactInfo(arguments,cancellationToken),"inspect_pe"=>InspectArtifact(arguments,cancellationToken,false),"inspect_package"=>InspectArtifact(arguments,cancellationToken,true),"compare_artifacts"=>CompareArtifacts(arguments,cancellationToken),"inspect_revit_addins"=>InspectRevitAddins(arguments,cancellationToken),"read_file"=>Read(arguments,cancellationToken),"read_file_range"=>Read(arguments,cancellationToken,true),"list_files"=>List(arguments,cancellationToken),"find_files"=>Find(arguments,cancellationToken),"search_text"=>Search(arguments,cancellationToken),"create_file" or "write_file" or "replace_text"=>Mutate(tool,arguments,cancellationToken),_=>ToolResult.Fail("UNKNOWN_TOOL","The requested tool is not supported.")};
        }catch(FilePolicyException e){return ToolResult.Fail(e.Code,e.Message);}catch(OperationCanceledException){throw;}catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or FormatException or ArgumentException or Microsoft.Data.Sqlite.SqliteException) {return ToolResult.Fail("REQUEST_FAILED","The file request could not be completed safely.");}
        finally{gate.Release();}
    }
    private ToolResult Status(JsonObject a)
    {
        var workspace=Required(a,"workspace_id");var operation=Required(a,"operation_id");var found=journal!.Find(options.DeviceId,workspace,operation);
        if(found==null)return ToolResult.Fail("OPERATION_NOT_FOUND","No operation belongs to this device and workspace.");
        return OperationStatusReader.Receipt(workspace,operation,found.Value.Result);
    }
    private ToolResult Read(JsonObject a,CancellationToken ct,bool range=false)
    {
        var path=PathPolicy.Relative(Required(a,"path"));
        var maxBytes=a["max_bytes"]?.GetValue<int>()??BridgeProtocol.DefaultContentBytes;
        if(maxBytes is < 4 or > BridgeProtocol.MaxContentBytes)throw new FilePolicyException("INVALID_ARGUMENT","max_bytes must be between 4 and 131072 UTF-8 bytes.");
        var now=options.TimeProvider.GetUtcNow();
        foreach(var key in receipts.Where(p=>now-p.Value.ReadAt>TimeSpan.FromMinutes(15)).Select(p=>p.Key).ToArray())receipts.Remove(key);
        foreach(var key in readCursors.Where(p=>now-p.Value.Created>TimeSpan.FromMinutes(15)).Select(p=>p.Key).ToArray())readCursors.Remove(key);
        ReadCursor? prior=null;
        if(a["cursor"] is {} cursor)
            if(!readCursors.Remove(cursor.GetValue<string>(),out prior)||prior.Path!=path)throw new FilePolicyException("INVALID_CURSOR","Read cursor is invalid, belongs to another file, or expired. Start a fresh read.");
        var line=prior?.Line??(range?a["start_line"]?.GetValue<int>()??1:1);
        int? lines=range&&prior is null?a["line_count"]?.GetValue<int>()??200:null;
        if(line<1||lines is < 1 or > 10000)throw new FilePolicyException("INVALID_ARGUMENT","start_line must be positive; line_count must be between 1 and 10000.");
        var full=Path.Combine(root,path);
        using var parents=fs!.LockParent(full);using var stream=fs.OpenRead(full,out var id);
        var snapshot=StreamText.Inspect(stream,options.MaxReadFileBytes,ct);
        if(prior!=null&&(prior.Identity!=id||prior.Hash!=snapshot.Hash))throw new FilePolicyException("HASH_MISMATCH","File changed since the cursor was issued. Start a fresh read.");
        var offset=prior?.Offset??StreamText.FindLine(stream,snapshot,line,ct);
        var page=StreamText.Page(stream,snapshot,offset,maxBytes,lines,ct);
        if(receipts.Count>=2048)receipts.Remove(receipts.Keys.First());
        var token=Token();receipts[token]=new(path,id,snapshot.Hash,now,snapshot.Format.Name);
        string? next=null;
        if(page.Next<snapshot.Length)
        {
            if(readCursors.Count>=256)readCursors.Remove(readCursors.Keys.First());
            next=Token();readCursors[next]=new(path,id,snapshot.Hash,page.Next,line+page.Newlines,now);
        }
        return ToolResult.Ok(new(){["content"]=page.Content,["sha256"]=snapshot.Hash,["size_bytes"]=snapshot.Length,["modifiedAt"]=File.GetLastWriteTimeUtc(full).ToString("O"),["readAt"]=now.ToString("O"),["encoding"]=snapshot.Format.Name,["read_receipt"]=token,["start_byte"]=offset,["end_byte"]=page.Next,["start_line"]=line,["end_line"]=line+page.Newlines,["has_more"]=next!=null,["next_cursor"]=next});
    }
    private ToolResult Mutate(string tool,JsonObject a,CancellationToken cancellationToken)
    {
        PathPolicy.RequireWritable(Required(a,"path"));
        if(root.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Any(p=>p.Equals("Addins",StringComparison.OrdinalIgnoreCase)))throw new FilePolicyException("READ_ONLY_FILE","Registered Addins installation roots are read-only.");
        var payloadKeys=tool=="replace_text"?new[]{"old_text","new_text"}:new[]{"content"};
        if(payloadKeys.Sum(key=>(long)Encoding.UTF8.GetByteCount(Required(a,key,key!="old_text")))>BridgeProtocol.MaxContentBytes)throw new FilePolicyException("PAYLOAD_TOO_LARGE","Edit content is limited to 128 KiB per request. Use replace_text for small changes to larger files, or edit locally.");
        var operation=Required(a,"operation_id");if(operation.Length>128 || operation.Any(char.IsControl))throw new FilePolicyException("INVALID_ARGUMENT","Operation ID is invalid.");
        var digest=TextBytes.Hash(Encoding.UTF8.GetBytes(tool+"\n"+Canonical(a).ToJsonString()));var prior=journal!.Find(options.DeviceId,options.WorkspaceId,operation);
        if(prior!=null)return prior.Value.Digest==digest?prior.Value.Result:ToolResult.Fail("OPERATION_ID_REUSED","This operation ID was already used with another request.");
        CheckWriteAccess();var relative=PathPolicy.Relative(Required(a,"path"));var full=Path.Combine(root,relative);journal.Begin(options.DeviceId,options.WorkspaceId,operation,digest,tool,relative.Replace('\\','/'),options.TimeProvider.GetUtcNow());
        var mutationPossible=false;string? temp=null,recoveryMetadata=null;ToolResult result;
        try {
            using var parents=fs!.LockParent(full);stateFs!.ValidateRoot();
            string? expectedId=null,expectedHash=null;string wanted;
            // Staging is in the verified, retained parent. Names cannot be chosen by MCP callers.
            temp=Path.Combine(Path.GetDirectoryName(full)!,"cgb-"+Guid.NewGuid().ToString("N")+".tmp");
            if(tool=="create_file")
            {
                if(File.Exists(full)||Directory.Exists(full))throw new FilePolicyException("FILE_EXISTS","Create never overwrites an existing path.");
                var output=TextBytes.Decode([]).Encode(Required(a,"content",true));
                wanted=TextBytes.Hash(output);
                if(output.Length>options.MaxWriteFileBytes)throw new FilePolicyException("FILE_TOO_LARGE","Result exceeds the local edit limit.");
                using var staged=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,32768,FileOptions.WriteThrough);staged.Write(output);staged.Flush(true);
            }
            else {
                var expected=Required(a,"expected_sha256");var token=Required(a,"read_receipt");
                if(!receipts.TryGetValue(token,out var receipt)||receipt.Path!=relative||receipt.Hash!=expected||options.TimeProvider.GetUtcNow()-receipt.ReadAt>TimeSpan.FromMinutes(15))throw new FilePolicyException("READ_RECEIPT_INVALID","A recent verified read or partial read of this file is required.");
                using var original=fs.OpenRead(full,out var id);var snapshot=StreamText.Inspect(original,options.MaxWriteFileBytes,cancellationToken);var hash=snapshot.Hash;
                if(hash!=expected||snapshot.Format.Name!=receipt.Encoding)throw new FilePolicyException("HASH_MISMATCH","The file changed since it was read.");
                if(id!=receipt.Identity)throw new FilePolicyException("FILE_CHANGED","The file identity changed since it was read.");
                expectedId=id;expectedHash=hash;
                using(var staged=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,32768,FileOptions.WriteThrough))
                {
                    if(tool=="replace_text")
                    {
                        var old=Required(a,"old_text");var replacement=Required(a,"new_text",true);
                        TextBytes.ValidateText(old.AsSpan());TextBytes.ValidateText(replacement.AsSpan());
                        byte[] pattern,changed;
                        try{pattern=snapshot.Format.Codec.GetBytes(old);changed=snapshot.Format.Codec.GetBytes(replacement);}
                        catch(EncoderFallbackException){throw new FilePolicyException("UNSUPPORTED_ENCODING","Replacement contains invalid text.");}
                        if(snapshot.Length-pattern.Length+changed.Length>options.MaxWriteFileBytes)throw new FilePolicyException("FILE_TOO_LARGE","Result exceeds the local edit limit. Edit locally or reduce file size.");
                        var index=StreamText.UniqueMatch(original,snapshot,pattern,cancellationToken);
                        using var intendedHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        original.Position=0;StreamText.Copy(original,staged,index,cancellationToken,intendedHash);staged.Write(changed);intendedHash.AppendData(changed);
                        original.Position=index+pattern.Length;StreamText.Copy(original,staged,snapshot.Length-original.Position,cancellationToken,intendedHash);
                        wanted=Convert.ToHexStringLower(intendedHash.GetHashAndReset());
                    }
                    else
                    {
                        var output=snapshot.Format.Encode(Required(a,"content",true));
                        wanted=TextBytes.Hash(output);
                        if(output.Length>options.MaxWriteFileBytes)throw new FilePolicyException("FILE_TOO_LARGE","Result exceeds the local edit limit.");
                        staged.Write(output);
                    }
                    staged.Flush(true);
                }
                using(var stagedCheck=fs.OpenRead(temp,out _))
                    if(StreamText.Inspect(stagedCheck,options.MaxWriteFileBytes,cancellationToken).Hash!=wanted)throw new FilePolicyException("STAGING_FAILED","Staged bytes differ from the intended edit. No save was attempted.");
                recoveryMetadata=Backup(original,hash,wanted,relative,operation,tool,cancellationToken);
            }
            using(var stagedCheck=fs.OpenRead(temp,out _))
                if(StreamText.Inspect(stagedCheck,options.MaxWriteFileBytes,cancellationToken).Hash!=wanted)throw new FilePolicyException("STAGING_FAILED","Staged bytes changed before saving. No save was attempted.");
            if(expectedId!=null) {using var check=fs.OpenRead(full,out var currentId);if(currentId!=expectedId || StreamText.Hash(check,cancellationToken)!=expectedHash)throw new FilePolicyException("HASH_MISMATCH","The target changed immediately before save.");}
            cancellationToken.ThrowIfCancellationRequested();CheckWriteAccess();fs.ValidateRoot();stateFs.ValidateRoot();
            // Target lock must close for atomic Replace. Parent locks remain held. External-editor
            // target rename/CAS races require Windows integration validation; never claim perfect CAS.
            mutationPossible=true;
            if(tool=="create_file")File.Move(temp,full,false);else File.Replace(temp,full,null);
            temp=null;
            using var verified=fs.OpenRead(full,out _);var actual=StreamText.Hash(verified,CancellationToken.None);if(actual!=wanted)throw new FilePolicyException("OUTCOME_UNKNOWN","Saved file differs from the intended bytes; inspect the file and backup.");
            result=ToolResult.Ok(new(){["operation_id"]=operation,["sha256"]=actual,["verified"]=true});
        } catch(OperationCanceledException) when(!mutationPossible){result=ToolResult.Fail("CANCELLED","Operation cancelled before saving.");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or FilePolicyException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException) {
            result=mutationPossible?ToolResult.Fail("OUTCOME_UNKNOWN","A save may have occurred. Query status and inspect the current file and recovery backup."):e is FilePolicyException p?ToolResult.Fail(p.Code,p.Message):ToolResult.Fail("FILE_ACCESS_FAILED","The file could not be safely accessed; no save was attempted.");
        } finally { if(temp!=null) {try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}} }
        try
        {
            if(recoveryMetadata!=null)FinalizeRecoveryMetadata(recoveryMetadata,result);
            journal.Complete(options.DeviceId,options.WorkspaceId,operation,result,options.TimeProvider.GetUtcNow());
        }catch(Exception e) when(e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException){return ToolResult.Fail("OUTCOME_UNKNOWN","Operation journal or recovery metadata could not confirm the outcome. Inspect the file before retrying.");}
        return result;
    }
    private string Backup(FileStream original,string hash,string afterHash,string relativePath,string operation,string tool,CancellationToken ct)
    {
        var backupDirectory=Path.Combine(state,"backups");Directory.CreateDirectory(backupDirectory);using var held=stateFs!.LockDirectory(backupDirectory);
        long stored=0;
        foreach(var entry in new DirectoryInfo(backupDirectory).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new FilePolicyException("BACKUP_FAILED","Recovery storage contains an unsupported link. A local administrator must inspect it.");
            stored+=entry.Length;
            if(stored+original.Length+4096>options.MaxBackupBytes)throw new FilePolicyException("BACKUP_LIMIT","Recovery storage is full. A local administrator must archive completed backups with their metadata and audit records; never remove unfinished or outcome_unknown recovery files. See the local backup maintenance guide.");
        }
        if(stored+original.Length+4096>options.MaxBackupBytes)throw new FilePolicyException("BACKUP_LIMIT","Recovery storage is full. Ask a local administrator to archive completed backups with their metadata and audit records before editing.");
        var backup=Path.Combine(backupDirectory,Guid.NewGuid().ToString("N")+".bak");
        original.Position=0;
        using(var target=new FileStream(backup,FileMode.CreateNew,FileAccess.Write,FileShare.None,32768,FileOptions.WriteThrough)){StreamText.Copy(original,target,original.Length,ct);target.Flush(true);}
        using(var read=stateFs.OpenRead(backup,out _)){if(StreamText.Hash(read,ct)!=hash)throw new FilePolicyException("BACKUP_FAILED","Original-byte backup verification failed.");}
        var now=options.TimeProvider.GetUtcNow();
        var metadata=new JsonObject { ["device_id"]=options.DeviceId,["workspace_id"]=options.WorkspaceId,["operation_id"]=operation,["tool"]=tool,["relative_path"]=relativePath.Replace('\\','/'),["backup_file"]=Path.GetFileName(backup),["before_sha256"]=hash,["after_sha256"]=afterHash,["created_at"]=now.ToString("O"),["status"]="backup_verified" };
        var sidecar=backup+".json";WriteMetadata(sidecar,metadata,false);
        journal!.BackupVerified(options.DeviceId,options.WorkspaceId,operation,Path.GetFileName(backup),hash,afterHash,now);
        return sidecar;
    }
    private void FinalizeRecoveryMetadata(string sidecar,ToolResult result)
    {
        using var held=stateFs!.LockParent(sidecar);
        JsonObject metadata;using(var input=stateFs.OpenRead(sidecar,out _))metadata=JsonNode.Parse(ReadBytes(input))!.AsObject();
        metadata["status"]=OperationJournal.Status(result);metadata["error_code"]=result.ErrorCode;metadata["updated_at"]=options.TimeProvider.GetUtcNow().ToString("O");WriteMetadata(sidecar,metadata,true);
    }
    private static void WriteMetadata(string path,JsonObject metadata,bool replace)
    {
        var target=replace?path+"."+Guid.NewGuid().ToString("N")+".tmp":path;
        var bytes=Encoding.UTF8.GetBytes(metadata.ToJsonString(new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        using(var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){file.Write(bytes);file.Flush(true);}
        if(replace)File.Move(target,path,true);
    }
    private void CheckWriteAccess(){if(paused)throw new FilePolicyException("PAUSED","Local file access is paused.");if(!writesEnabled)throw new FilePolicyException("WRITES_DISABLED","The local user has not enabled file edits.");}
    private static string Required(JsonObject a,string key,bool allowEmpty=false) {var value=a[key]?.GetValue<string>();if(value==null||(!allowEmpty&&value.Length==0))throw new FilePolicyException("INVALID_ARGUMENT",$"Required string argument: {key}.");return value;}
    private static JsonNode Canonical(JsonNode node) => node switch {JsonObject obj=>new JsonObject(obj.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new KeyValuePair<string,JsonNode?>(p.Key,p.Value==null?null:Canonical(p.Value)))),JsonArray arr=>new JsonArray(arr.Select(p=>p==null?null:Canonical(p)).ToArray()),_=>node.DeepClone()};
    private static string Token()=>Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
    // Only recovery JSON metadata uses this bounded whole read; project text uses StreamText.
    private static byte[] ReadBytes(FileStream stream) {if(stream.Length>1024*1024)throw new FilePolicyException("BACKUP_FAILED","Recovery metadata exceeds its safety limit.");stream.Position=0;var bytes=new byte[checked((int)stream.Length)];stream.ReadExactly(bytes);if(stream.ReadByte()!=-1)throw new FilePolicyException("BACKUP_FAILED","Recovery metadata changed while reading.");return bytes;}
    public void Dispose(){if(disposed)return;gate.Wait();try{if(disposed)return;disposed=true;DisposeExploration();journal?.Dispose();fs?.Dispose();stateFs?.Dispose();}finally{gate.Release();}}
    private sealed record Receipt(string Path,string Identity,string Hash,DateTimeOffset ReadAt,string Encoding);
    private sealed record ReadCursor(string Path,string Identity,string Hash,long Offset,int Line,DateTimeOffset Created);
}
