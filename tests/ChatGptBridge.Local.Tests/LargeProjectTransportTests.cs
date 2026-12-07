using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Gateway;
using ChatGptBridge.LocalRouter;
using ModelContextProtocol.Server;
using ChatGptBridge.LocalShared;
using System.Threading.Channels;
using Xunit;

public sealed class LargeProjectTransportTests
{
    private static ClaimsPrincipal User(string scope="files:read") => new(new ClaimsIdentity([new("sub","subject"),new("scope",scope)],"test"));
    private static async Task<(GatewayRouter Router,Connection Agent,SqliteRegistry Store)> Setup(TimeSpan? timeout=null)
    {
        var store=new SqliteRegistry(Path.Combine(Path.GetTempPath(),"cgb-transport-tests",Guid.NewGuid().ToString("N"),"routing.sqlite"));
        await store.InitializeAsync();await store.AllowEmployeeAsync("employee","subject");
        var device=await store.EnrollAsync("employee","pc");await store.ActivateDeviceAsync("employee",device.DeviceId);
        var router=new GatewayRouter(store,timeout);var agent=new Connection();
        await router.ConnectAsync(device.DeviceId,new(device.DeviceId,"a","C:\\Alpha",false,false,"test",[new("a","Alpha","C:\\Alpha",false),new("b","Beta","C:\\Beta",true)]),agent);
        return(router,agent,store);
    }
    [Theory][InlineData("read_file_range")][InlineData("find_files")][InlineData("search_text")][InlineData("get_file_info")][InlineData("inspect_pe")][InlineData("inspect_revit_addins")][InlineData("inspect_package")][InlineData("compare_artifacts")]
    public async Task New_read_tools_retain_explicit_workspace_and_read_scope(string tool)
    {
        var(router,agent,_)=await Setup();var args=new JsonObject{["workspace_id"]="b",["path"]="source.cjs",["query"]="initialize",["pattern"]="*.cjs"};
        Assert.Equal("FORBIDDEN",(await router.ExecuteAsync(User("files:write"),tool,args)).ErrorCode);
        Assert.Equal("WORKSPACE_CHANGED",(await router.ExecuteAsync(User(),tool,new(){["workspace_id"]="foreign"})).ErrorCode);
        Assert.False((await router.ExecuteAsync(User(),tool,args)).IsError);
        var request=Assert.Single(agent.Sent);Assert.Equal("b",request.Payload!["arguments"]!["workspace_id"]!.GetValue<string>());
        Assert.Equal(tool,request.Payload["tool"]!.GetValue<string>());
    }
    [Fact] public async Task Expired_read_reports_timeout_instead_of_offline()
    {
        var(router,agent,_)=await Setup(TimeSpan.FromMilliseconds(25));agent.Wait=true;
        Assert.Equal("TIMEOUT",(await router.ExecuteAsync(User(),"read_file",new(){["workspace_id"]="b"})).ErrorCode);
    }
    [Fact] public async Task Caller_cancelled_read_is_distinct_from_timeout()
    {
        var(router,agent,_)=await Setup();agent.Wait=true;using var cancel=new CancellationTokenSource();
        var pending=router.ExecuteAsync(User(),"read_file",new(){["workspace_id"]="b"},cancel.Token);
        await agent.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));cancel.Cancel();
        Assert.Equal("CANCELLED",(await pending).ErrorCode);
    }
    [Theory][InlineData("create_file")][InlineData("write_file")][InlineData("replace_text")]
    public async Task Oversized_utf8_edit_is_rejected_before_reserving_operation(string tool)
    {
        var(router,agent,store)=await Setup();var args=new JsonObject{["workspace_id"]="b",["operation_id"]="large",["content"]=new string('한',44000),["old_text"]=new string('한',44000),["new_text"]=""};
        Assert.Equal("PAYLOAD_TOO_LARGE",(await router.ExecuteAsync(User("files:read files:write"),tool,args)).ErrorCode);
        Assert.Empty(agent.Sent);Assert.Null(await store.GetOperationAsync("b","large"));
    }
    [Fact] public async Task Router_socket_rejects_oversized_outbound_envelope()
    {
        using var wire=new WireSocket();using var socket=new AgentSocket(wire);
        await Assert.ThrowsAsync<IOException>(()=>socket.SendAsync(new("request","id",new JsonObject{["text"]=new string('x',4*1024*1024)}),default));
        Assert.Empty(wire.Sent);
    }
    [Fact] public async Task Cancelling_dispatched_request_sends_correlated_cancel_envelope()
    {
        using var wire=new WireSocket();using var socket=new AgentSocket(wire);using var cancel=new CancellationTokenSource();
        var dispatch=socket.DispatchAsync(new("request","correlation",new JsonObject()),cancel.Token);
        await wire.FirstSend.Task.WaitAsync(TimeSpan.FromSeconds(5));cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>dispatch);
        Assert.Collection(wire.Sent,e=>Assert.Equal("request",e.Kind),e=>{Assert.Equal("cancel",e.Kind);Assert.Equal("correlation",e.RequestId);});
    }
    [Theory][InlineData("ReadFileRange","read_file_range")][InlineData("FindFiles","find_files")][InlineData("SearchText","search_text")]
    public void New_tools_are_discoverable_with_workspace_parameter(string method,string name)
    {
        var info=typeof(McpTools).GetMethod(method);Assert.NotNull(info);
        var tool=info.GetCustomAttribute<McpServerToolAttribute>();Assert.NotNull(tool);Assert.Equal(name,tool.Name);Assert.True(tool.ReadOnly);
        var schema=McpServerTool.Create(info,new McpTools(null!,null!,null!)).ProtocolTool.InputSchema;
        Assert.True(schema.GetProperty("properties").TryGetProperty("workspace_id",out _));
        Assert.Contains(schema.GetProperty("required").EnumerateArray(),p=>p.GetString()=="workspace_id");
        Assert.False(schema.GetProperty("properties").TryGetProperty("cancellationToken",out _));
    }
    [Theory][InlineData(false,false,"TIMEOUT")][InlineData(true,false,"CANCELLED")][InlineData(false,true,"TIMEOUT")]
    public async Task Local_request_deadline_or_cancel_frame_reaches_file_work(bool cancelFrame,bool returnCancellation,string code)
    {
        using var wire=new WireSocket();var service=new WaitingService{ReturnCancellation=returnCancellation};using var stop=new CancellationTokenSource();
        using var runtime=new LocalAgentRuntime(new(){Credential=new("device","secret")},service,(_,_)=>{});
        wire.Incoming.Writer.TryWrite(new("hello_ack"));
        var serve=(Task)typeof(LocalAgentRuntime).GetMethod("ServeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(runtime,[wire,stop.Token])!;
        try
        {
            wire.Incoming.Writer.TryWrite(new("request","local-id",new JsonObject{["tool"]="read_file_range",["arguments"]=new JsonObject{["workspace_id"]="b",["path"]="a.cjs"},["timeout_ms"]=cancelFrame?5000:25}));
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if(cancelFrame)wire.Incoming.Writer.TryWrite(new("cancel","local-id"));
            var response=await wire.Response.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(code,response.Payload!.Deserialize<ToolResult>(BridgeJson.Options)!.ErrorCode);
            Assert.True(service.Cancelled);
        }
        finally{stop.Cancel();try{await serve;}catch(OperationCanceledException){}}
    }
    private sealed class WaitingService:IBridgeFileService
    {
        public TaskCompletionSource Started{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);public bool Cancelled;public bool ReturnCancellation;
        public async Task<ToolResult> ExecuteAsync(string tool,JsonObject args,CancellationToken ct=default)
        {Started.TrySetResult();try{await Task.Delay(Timeout.Infinite,ct);}catch(OperationCanceledException){Cancelled=true;if(ReturnCancellation)return ToolResult.Fail("CANCELLED","Operation cancelled.");throw;}return ToolResult.Ok(new());}
    }
    private sealed class Connection:IAgentConnection
    {
        public bool Wait;public List<AgentEnvelope> Sent{get;}=[];public TaskCompletionSource Dispatched{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> DispatchAsync(AgentEnvelope envelope,CancellationToken ct){Sent.Add(envelope);Dispatched.TrySetResult();if(Wait)await Task.Delay(Timeout.Infinite,ct);return ToolResult.Ok(new());}
        public void Close(){}
    }
    private sealed class WireSocket:WebSocket
    {
        public List<AgentEnvelope> Sent{get;}=[];public TaskCompletionSource FirstSend{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<AgentEnvelope> Incoming{get;}=Channel.CreateUnbounded<AgentEnvelope>();public TaskCompletionSource<AgentEnvelope> Response{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override WebSocketCloseStatus? CloseStatus=>null;public override string? CloseStatusDescription=>null;public override WebSocketState State=>WebSocketState.Open;public override string? SubProtocol=>null;
        public override void Abort(){}public override void Dispose(){}
        public override Task CloseAsync(WebSocketCloseStatus status,string? description,CancellationToken ct)=>Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status,string? description,CancellationToken ct)=>Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,CancellationToken ct){var e=await Incoming.Reader.ReadAsync(ct);var bytes=JsonSerializer.SerializeToUtf8Bytes(e,BridgeJson.Options);bytes.CopyTo(buffer.AsSpan());return new(bytes.Length,WebSocketMessageType.Text,true);}
        public override Task SendAsync(ArraySegment<byte> buffer,WebSocketMessageType type,bool end,CancellationToken ct){var envelope=JsonSerializer.Deserialize<AgentEnvelope>(buffer.AsSpan(),BridgeJson.Options)!;Sent.Add(envelope);FirstSend.TrySetResult();if(envelope.Kind=="response")Response.TrySetResult(envelope);return Task.CompletedTask;}
    }
}
