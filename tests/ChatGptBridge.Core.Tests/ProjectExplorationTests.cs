using System.Text;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Core;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class ProjectExplorationTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "cgb-explore-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeFileService service;
    private readonly Clock clock = new();
    private string Root => Path.Combine(home, "project");
    public ProjectExplorationTests()
    {
        Directory.CreateDirectory(Root);
        service = new(new FileServiceOptions { Root=Root, StateDirectory=Path.Combine(home,"state"), WorkspaceId="w", DeviceId="d", AllowUnsupportedPlatformForTests=true, TimeProvider=clock });
    }
    private Task<ToolResult> Call(string tool, params (string, object?)[] fields)
    {
        var args=new JsonObject { ["workspace_id"]="w" };
        foreach(var (key,value) in fields) args[key]=System.Text.Json.JsonSerializer.SerializeToNode(value);
        return service.ExecuteAsync(tool,args);
    }
    [Fact]
    public async Task ListingResumesBeyondTenThousandWithoutDuplicates()
    {
        for(var i=0;i<10025;i++) File.WriteAllText(Path.Combine(Root,$"f{i:00000}.txt"),"");
        var paths=new HashSet<string>(); string? cursor=null;
        do {
            var page=await Call("list_files",("cursor",cursor)); Assert.False(page.IsError,page.ErrorCode);
            var files=page.Data!["files"]!.AsArray(); Assert.InRange(files.Count,0,200);
            foreach(var file in files) Assert.True(paths.Add(file!.GetValue<string>()));
            cursor=page.Data["cursor"]?.GetValue<string>();
        } while(cursor!=null);
        Assert.Equal(10025,paths.Count);
    }
    [Fact]
    public async Task FindMatchesFilenameGlobsAndPrunesExcludedTrees()
    {
        Directory.CreateDirectory(Path.Combine(Root,"src")); Directory.CreateDirectory(Path.Combine(Root,"node_modules"));
        File.WriteAllText(Path.Combine(Root,"src","zoom.test.cs"),""); File.WriteAllText(Path.Combine(Root,"src","other.txt"),"");
        File.WriteAllText(Path.Combine(Root,"node_modules","hidden.test.cs"),""); File.WriteAllText(Path.Combine(Root,"credentials.json"),"secret");
        var page=await Call("find_files",("pattern","*.test.cs")); Assert.False(page.IsError,page.ErrorCode);
        Assert.Equal("src/zoom.test.cs",Assert.Single(page.Data!["files"]!.AsArray())!.GetValue<string>());
    }
    [Fact]
    public async Task CursorPinsArgumentsAndExpires()
    {
        for(var i=0;i<205;i++)File.WriteAllText(Path.Combine(Root,$"f{i}.txt"),"");
        var page=await Call("find_files",("pattern","*.txt")); Assert.False(page.IsError,page.ErrorCode);
        var cursor=page.Data!["cursor"]!.GetValue<string>();
        Assert.Equal("INVALID_CURSOR",(await Call("find_files",("pattern","*.cs"),("cursor",cursor))).ErrorCode);
        page=await Call("find_files",("pattern","*.txt")); cursor=page.Data!["cursor"]!.GetValue<string>();
        clock.Now+=TimeSpan.FromMinutes(16);
        Assert.Equal("INVALID_CURSOR",(await Call("find_files",("pattern","*.txt"),("cursor",cursor))).ErrorCode);
    }
    [Fact]
    public async Task LiteralSearchReturnsLinesButNeverInvalidBinaryOrSecrets()
    {
        File.WriteAllText(Path.Combine(Root,"ok.txt"),"first\r\nneedle 한국어\r\nlast needle\n");
        File.WriteAllBytes(Path.Combine(Root,"invalid.txt"),Encoding.UTF8.GetBytes("needle\n").Concat(new byte[]{0xff}).ToArray());
        File.WriteAllBytes(Path.Combine(Root,"binary.txt"),Encoding.UTF8.GetBytes("needle\0"));
        File.WriteAllText(Path.Combine(Root,"credentials.json"),"needle");
        var results=new List<JsonNode>(); string? cursor=null;
        do { var page=await Call("search_text",("query","needle"),("cursor",cursor)); Assert.False(page.IsError,page.ErrorCode); results.AddRange(page.Data!["matches"]!.AsArray().Select(n=>n!)); cursor=page.Data["cursor"]?.GetValue<string>(); }while(cursor!=null);
        Assert.Equal(2,results.Count); Assert.All(results,m=>Assert.Equal("ok.txt",m["path"]!.GetValue<string>()));
        Assert.Equal(new[]{2L,3L},results.Select(m=>m["line"]!.GetValue<long>()));
    }
    [Fact]
    public async Task SearchHandlesLongLinesAndContinuesResultsWithinOneFile()
    {
        File.WriteAllText(Path.Combine(Root,"long.txt"),new string('a',2*1024*1024)+"needle\n"+string.Concat(Enumerable.Repeat("needle\n",130)));
        var count=0; string? cursor=null; var calls=0;
        do { var page=await Call("search_text",("query","needle"),("cursor",cursor)); Assert.False(page.IsError,page.ErrorCode); var matches=page.Data!["matches"]!.AsArray(); Assert.InRange(matches.Count,0,100); Assert.True(Encoding.UTF8.GetByteCount(page.Data.ToJsonString())<=65536); Assert.All(matches,m=>Assert.True(m!["preview"]!.GetValue<string>().Length<=512)); count+=matches.Count; cursor=page.Data["cursor"]?.GetValue<string>(); Assert.True(++calls<100); }while(cursor!=null);
        Assert.Equal(131,count);
    }
    [Fact]
    public async Task TraversalReachesOrdinaryDeepSourceTrees()
    {
        var relative=string.Join('/',Enumerable.Repeat("d",50));
        var directory=Path.Combine(Root,relative.Replace('/',Path.DirectorySeparatorChar));
        Directory.CreateDirectory(directory);File.WriteAllText(Path.Combine(directory,"deep.txt"),"text");
        var page=await Call("find_files",("pattern","deep.txt"));Assert.False(page.IsError,page.ErrorCode);
        var found=new List<string>(); do {found.AddRange(page.Data!["files"]!.AsArray().Select(n=>n!.GetValue<string>()));if(page.Data["cursor"] is not {} cursor)break;page=await Call("find_files",("pattern","deep.txt"),("cursor",cursor.GetValue<string>()));Assert.False(page.IsError,page.ErrorCode);}while(true);
        Assert.Equal(relative+"/deep.txt",Assert.Single(found));
    }
    [Fact]
    public async Task InvalidSuffixAfterValidationPageCannotExposeEarlierMatch()
    {
        var bytes=Encoding.UTF8.GetBytes("needle\n"+new string('a',5*1024*1024)).Concat(new byte[]{0xff}).ToArray();
        File.WriteAllBytes(Path.Combine(Root,"invalid.txt"),bytes);
        var first=await Call("search_text",("query","needle"));Assert.False(first.IsError,first.ErrorCode);
        Assert.Empty(first.Data!["matches"]!.AsArray());var cursor=first.Data["cursor"]?.GetValue<string>();Assert.NotNull(cursor);
        var calls=0;
        while(cursor!=null)
        {
            var page=await Call("search_text",("query","needle"),("cursor",cursor));Assert.False(page.IsError,page.ErrorCode);
            Assert.Empty(page.Data!["matches"]!.AsArray());cursor=page.Data["cursor"]?.GetValue<string>();Assert.True(++calls<100);
        }
    }
    [Fact]
    public async Task SearchPreservesUtf16AndCrLfLineNumbers()
    {
        File.WriteAllText(Path.Combine(Root,"unicode.txt"),"한국어\r\nneedle 😀\r\nneedle 마지막",Encoding.BigEndianUnicode);
        var page=await Call("search_text",("query","needle"));Assert.False(page.IsError,page.ErrorCode);
        var matches=page.Data!["matches"]!.AsArray();Assert.Equal(2,matches.Count);
        Assert.Equal(2,matches[0]!["line"]!.GetValue<long>());Assert.Equal(3,matches[1]!["line"]!.GetValue<long>());
        Assert.Equal("needle 😀",matches[0]!["preview"]!.GetValue<string>());
    }
    [Fact]
    public async Task CursorCapacityEvictsOldestTraversal()
    {
        for(var i=0;i<205;i++)File.WriteAllText(Path.Combine(Root,$"f{i}.txt"),"");
        string? oldest=null,newest=null;
        for(var i=0;i<33;i++)
        {
            var page=await Call("list_files");Assert.False(page.IsError,page.ErrorCode);
            newest=page.Data!["cursor"]!.GetValue<string>();oldest??=newest;
        }
        Assert.Equal("INVALID_CURSOR",(await Call("list_files",("cursor",oldest))).ErrorCode);
        Assert.False((await Call("list_files",("cursor",newest))).IsError);
    }
    [Fact]
    public async Task SearchHonorsConfiguredReadCeilingAndReportsOmittedFiles()
    {
        File.WriteAllText(Path.Combine(Root,"large.txt"),"needle "+new string('a',100));
        using var limited=new BridgeFileService(new FileServiceOptions {Root=Root,StateDirectory=Path.Combine(home,"limited-state"),WorkspaceId="limited",DeviceId="d",AllowUnsupportedPlatformForTests=true,MaxReadFileBytes=8,MaxWriteFileBytes=8});
        var page=await limited.ExecuteAsync("search_text",new JsonObject{["workspace_id"]="limited",["query"]="needle"});
        Assert.False(page.IsError,page.ErrorCode);Assert.Empty(page.Data!["matches"]!.AsArray());Assert.True(page.Data["truncated"]!.GetValue<bool>());
    }
    public void Dispose() { service.Dispose(); Directory.Delete(home,true); }
    private sealed class Clock : TimeProvider { public DateTimeOffset Now=DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow()=>Now; }
}
