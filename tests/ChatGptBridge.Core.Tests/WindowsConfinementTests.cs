using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Xunit;
namespace ChatGptBridge.Core.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(){if(!OperatingSystem.IsWindows())Skip="Requires real Windows local NTFS; never inferred from Linux fixtures.";}
}
public sealed class WindowsConfinementTests : IDisposable
{
    private readonly string home=Path.Combine(Path.GetTempPath(),"cgb-windows-"+Guid.NewGuid().ToString("N"));
    private BridgeFileService? service;
    private string Root=>Path.Combine(home,"project");
    private void Start(){Directory.CreateDirectory(Root);service=new(new FileServiceOptions{Root=Root,StateDirectory=Path.Combine(home,"state"),WorkspaceId="w",DeviceId="d",WritesEnabled=true});}
    [WindowsFact] public async Task RootRenameCannotKeepServingTheOriginalWorkspace()
    {
        Start();
        var result=await service!.ExecuteAsync("project_info",new());
        Assert.False(result.IsError,result.ErrorCode);
        try { Directory.Move(Root,Root+"-renamed"); }
        catch(IOException) { return; } // Some Windows/NTFS builds block rename while retained handles are open.
        var after=await service.ExecuteAsync("project_info",new());
        Assert.True(after.IsError,"If Windows permits the rename, the service must fail closed on the next request.");
    }
    [WindowsFact] public async Task NativeHardLinkRejectedBeforeReading()
    {
        Start();File.WriteAllText(Path.Combine(home,"outside.txt"),"never disclose");Assert.True(CreateHardLinkW(Path.Combine(Root,"linked.txt"),Path.Combine(home,"outside.txt"),IntPtr.Zero));var result=await service!.ExecuteAsync("read_file",new JsonObject{["workspace_id"]="w",["path"]="linked.txt"});Assert.Equal("PATH_DENIED",result.ErrorCode);Assert.Null(result.Data);
    }
    [WindowsFact] public async Task ExternalWriterLockNeverOverwritten()
    {
        Start();var path=Path.Combine(Root,"file.txt");File.WriteAllText(path,"original");var read=await service!.ExecuteAsync("read_file",new JsonObject{["workspace_id"]="w",["path"]="file.txt"});Assert.False(read.IsError,read.ErrorCode);
        using(var editor=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.Read)){var result=await service.ExecuteAsync("write_file",new JsonObject{["workspace_id"]="w",["path"]="file.txt",["content"]="changed",["operation_id"]="lock",["expected_sha256"]=read.Data!["sha256"]!.DeepClone(),["read_receipt"]=read.Data["read_receipt"]!.DeepClone()});Assert.True(result.IsError);}
        Assert.Equal("original",File.ReadAllText(path));
    }
    public void Dispose(){service?.Dispose();if(Directory.Exists(home))Directory.Delete(home,true);}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool CreateHardLinkW(string name,string existing,IntPtr security);
}
