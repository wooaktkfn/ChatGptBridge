using System.Text.Json.Nodes;
using Xunit;
namespace ChatGptBridge.Core.Tests;
public sealed class ArtifactAccessTests : IDisposable
{
    private readonly string home=Path.Combine(Path.GetTempPath(),"bridge-artifacts-"+Guid.NewGuid().ToString("N"));
    private readonly BridgeFileService service;
    private string Root=>Path.Combine(home,"project");
    public ArtifactAccessTests(){Directory.CreateDirectory(Root);service=new(new(){Root=Root,StateDirectory=Path.Combine(home,"state"),WorkspaceId="w",DeviceId="d",WritesEnabled=true,AllowUnsupportedPlatformForTests=true});}
    private Task<ChatGptBridge.Contracts.ToolResult> Call(string tool,JsonObject a){a["workspace_id"]="w";return service.ExecuteAsync(tool,a);}
    [Fact]public async Task BinaryIsListableAndHashableButNeverTextReadableOrWritable(){File.WriteAllBytes(Path.Combine(Root,"test.dll"),[0,1,2,3]);var info=await Call("get_file_info",new(){["path"]="test.dll"});Assert.False(info.IsError,info.ErrorCode);Assert.NotNull(info.Data!["sha256"]);Assert.True((await Call("read_file",new(){["path"]="test.dll"})).IsError);var list=await Call("find_files",new(){["pattern"]="*.dll"});Assert.Contains("test.dll",list.Data!.ToJsonString());Assert.True((await Call("create_file",new(){["path"]="other.dll",["content"]="text",["operation_id"]="x"})).IsError);}
    [Fact]public async Task AddinTextIsReadOnlyEvenWithLocalWriteConsent(){File.WriteAllText(Path.Combine(Root,"test.addin"),"<RevitAddIns/>");var read=await Call("read_file",new(){["path"]="test.addin"});Assert.False(read.IsError,read.ErrorCode);var edit=await Call("write_file",new(){["path"]="test.addin",["content"]="changed",["operation_id"]="edit",["expected_sha256"]=read.Data!["sha256"]!.DeepClone(),["read_receipt"]=read.Data["read_receipt"]!.DeepClone()});Assert.Equal("READ_ONLY_FILE",edit.ErrorCode);}
    [Fact]public async Task ComparisonIsRootScopedAndDoesNotFollowTraversal(){File.WriteAllBytes(Path.Combine(Root,"a.dll"),[1,2]);File.WriteAllBytes(Path.Combine(Root,"b.dll"),[1,2]);var same=await Call("compare_artifacts",new(){["path"]="a.dll",["other_path"]="b.dll"});Assert.False(same.IsError,same.ErrorCode);Assert.True(same.Data!["identical"]!.GetValue<bool>());Assert.True((await Call("get_file_info",new(){["path"]="../outside.dll"})).IsError);Assert.True((await Call("get_file_info",new(){["path"]="credentials.dll"})).IsError);}
    [Fact]public async Task DiagnosticLogsNeverReturnRawCredentials(){File.WriteAllText(Path.Combine(Root,"setup.log"),"Authorization: Bearer sensitive-test-token");var read=await Call("read_file",new(){["path"]="setup.log"});Assert.True(read.IsError);Assert.Null(read.Data);Assert.False((await Call("get_file_info",new(){["path"]="setup.log"})).IsError);}
    [Fact]public async Task AddinsSubtreeRemainsReadOnlyUnderBroaderRegisteredRoot(){Directory.CreateDirectory(Path.Combine(Root,"Addins"));var result=await Call("create_file",new(){["path"]="Addins/settings.json",["content"]="{}",["operation_id"]="installation"});Assert.Equal("READ_ONLY_FILE",result.ErrorCode);Assert.False(File.Exists(Path.Combine(Root,"Addins","settings.json")));}
    public void Dispose(){service.Dispose();Directory.Delete(home,true);}
}
