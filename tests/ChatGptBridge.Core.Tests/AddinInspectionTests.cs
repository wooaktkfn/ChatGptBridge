using System.Text;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Core;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class AddinInspectionTests : IDisposable
{
    private readonly string home=Path.Combine(Path.GetTempPath(),"cgb-addins-"+Guid.NewGuid().ToString("N"));
    private readonly BridgeFileService service;
    private string Root=>Path.Combine(home,"project");
    public AddinInspectionTests()
    {
        Directory.CreateDirectory(Root);
        service=new(new FileServiceOptions{Root=Root,StateDirectory=Path.Combine(home,"state"),WorkspaceId="w",DeviceId="d",AllowUnsupportedPlatformForTests=true});
    }
    private Task<ToolResult> Inspect(string directory="")=>service.ExecuteAsync("inspect_revit_addins",new JsonObject{["workspace_id"]="w",["directory"]=directory});
    private void Put(string name,string xml,Encoding? encoding=null)=>File.WriteAllText(Path.Combine(Root,name),xml,encoding??new UTF8Encoding(false));
    private static string Manifest(string assembly="plugin.dll",string id="a")=>$"<RevitAddIns><AddIn Type=\"Application\"><Name>Example</Name><AddInId>{id}</AddInId><Assembly>{assembly}</Assembly><VendorDescription>never-return-secret</VendorDescription></AddIn></RevitAddIns>";

    [Fact] public async Task ParsesUtf16MultipleNodesAndChecksAssembliesWithoutLoading()
    {
        File.WriteAllBytes(Path.Combine(Root,"plugin.dll"),[1,2,3]);
        Put("utf16.addin","<?xml version=\"1.0\" encoding=\"utf-16\"?><RevitAddIns><AddIn Type=\"Application\"><Name>한국어</Name><AddInId>first</AddInId><Assembly>plugin.dll</Assembly></AddIn><AddIn Type=\"Command\"><AddInId>second</AddInId><Assembly>missing.dll</Assembly></AddIn></RevitAddIns>",Encoding.Unicode);
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        var entries=result.Data!["addins"]!.AsArray();Assert.Equal(2,entries.Count);
        Assert.Equal("한국어",entries[0]!["name"]!.GetValue<string>());
        Assert.Equal("exists",entries[0]!["assembly_status"]!.GetValue<string>());
        Assert.Equal("missing_or_unavailable",entries[1]!["assembly_status"]!.GetValue<string>());
    }
    [Fact] public async Task FindsDuplicateIdsAndReferencesAcrossManifestsAndOnlyReturnsSelectedFields()
    {
        Put("one.addin",Manifest());Put("two.addin",Manifest("./plugin.dll","A"));
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.Single(result.Data!["duplicate_ids"]!.AsArray());Assert.Single(result.Data["duplicate_assemblies"]!.AsArray());
        Assert.DoesNotContain("never-return-secret",result.Data.ToJsonString());
        Assert.False(result.Data["truncated"]!.GetValue<bool>());
    }
    [Fact] public async Task ExternalAndTraversingReferencesAreReportedWithoutFollowingThem()
    {
        File.WriteAllBytes(Path.Combine(home,"outside.dll"),[1]);
        Put("relative.addin",Manifest("../outside.dll"));Put("absolute.addin",Manifest(Path.Combine(home,"outside.dll"),"b"));
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.All(result.Data!["addins"]!.AsArray(),node=>Assert.Equal("external_reference",node!["assembly_status"]!.GetValue<string>()));
    }
    [Fact] public async Task AbsoluteAndParentRelativeReferencesInsideRootAreValidated()
    {
        Directory.CreateDirectory(Path.Combine(Root,"2027"));File.WriteAllBytes(Path.Combine(Root,"plugin.dll"),[0]);
        Put("2027/relative.addin",Manifest("../plugin.dll"));Put("absolute.addin",Manifest(Path.Combine(Root,"plugin.dll"),"b"));
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.All(result.Data!["addins"]!.AsArray(),node=>Assert.Equal("exists",node!["assembly_status"]!.GetValue<string>()));
    }
    [Fact] public async Task MalformedAndDtdManifestsWarnIndividuallyAndDoNotExposeXml()
    {
        Put("valid.addin",Manifest());Put("broken.addin","<RevitAddIns><secret>never-return-secret");
        Put("dtd.addin","<!DOCTYPE x [<!ENTITY private SYSTEM 'file:///never-read'>]><RevitAddIns>&private;</RevitAddIns>");
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.Single(result.Data!["addins"]!.AsArray());Assert.Equal(2,result.Data["warnings"]!.AsArray().Count);
        Assert.DoesNotContain("never-return-secret",result.Data.ToJsonString());Assert.DoesNotContain("file:///",result.Data.ToJsonString());
    }
    [Fact] public async Task MissingRequiredFieldsAndOversizedManifestProduceBoundedWarnings()
    {
        Put("empty.addin","<RevitAddIns><AddIn Type=\"Command\"/></RevitAddIns>");Put("huge.addin",new string('x',1024*1024+1));
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.Equal("missing",result.Data!["addins"]![0]!["assembly_status"]!.GetValue<string>());
        Assert.Contains(result.Data["warnings"]!.AsArray(),node=>node!["code"]!.GetValue<string>()=="MISSING_ADDIN_ID");
        Assert.Contains(result.Data["warnings"]!.AsArray(),node=>node!["code"]!.GetValue<string>()=="FILE_TOO_LARGE");
    }
    [Fact] public async Task EntryLimitIsExplicitAndOutputIsBounded()
    {
        Put("many.addin","<RevitAddIns>"+string.Concat(Enumerable.Range(0,205).Select(i=>$"<AddIn><AddInId>{i}</AddInId><Assembly>missing.dll</Assembly></AddIn>"))+"</RevitAddIns>");
        var result=await Inspect();Assert.False(result.IsError,result.ErrorCode);
        Assert.InRange(result.Data!["addins"]!.AsArray().Count,1,200);Assert.True(result.Data["truncated"]!.GetValue<bool>());
        Assert.True(Encoding.UTF8.GetByteCount(result.Data.ToJsonString())<=128*1024);
    }
    [Theory] [InlineData("../")] [InlineData("C:/Windows")] public async Task CannotInspectUnregisteredDirectories(string directory)=>Assert.True((await Inspect(directory)).IsError);
    public void Dispose(){service.Dispose();Directory.Delete(home,true);}
}
