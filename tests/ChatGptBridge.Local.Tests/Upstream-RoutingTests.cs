using System.Security.Claims;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Gateway;
using Xunit;
using ChatGptBridge.LocalRouter;

namespace ChatGptBridge.Gateway.Tests;

public class RoutingTests
{
    private static SqliteRegistry CreateStore()
    {
        var path=Path.Combine(Path.GetTempPath(),"chatgptbridge-local-routing-tests",Guid.NewGuid().ToString("N"),"routing.sqlite");
        var store=new SqliteRegistry(path);store.InitializeAsync().GetAwaiter().GetResult();return store;
    }

    private static ClaimsPrincipal User(string subject, string scope = "files:read files:write") => new(new ClaimsIdentity([new("sub", subject), new("scope",scope)],"test"));
    private static AgentHello Hello(string device, string workspace) => new(device,workspace,"C:\\Project",true,false,"test");
    [Fact] public async Task Foreign_workspace_cannot_dispatch_to_another_employee()
    {
        var s=CreateStore(); await s.AllowEmployeeAsync("a","subject-a"); await s.AllowEmployeeAsync("b","subject-b");
        var da=await s.EnrollAsync("a","pc-a"); var db=await s.EnrollAsync("b","pc-b");
        await s.ActivateDeviceAsync("a",da.DeviceId); await s.ActivateDeviceAsync("b",db.DeviceId);
        var router=new GatewayRouter(s); var a=new FakeConnection();var b=new FakeConnection();
        await router.ConnectAsync(da.DeviceId,Hello(da.DeviceId,"wa"),a);await router.ConnectAsync(db.DeviceId,Hello(db.DeviceId,"wb"),b);
        var result=await router.ExecuteAsync(User("subject-a"),"read_file",new(){["workspace_id"]="wb",["path"]="x.cs"});
        Assert.Equal("WORKSPACE_CHANGED",result.ErrorCode);Assert.Empty(b.Sent);
    }
    [Fact] public async Task Offline_write_is_rejected_without_queue()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");
        await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s);var c=new FakeConnection();var lease=await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),c);r.Disconnect(d.DeviceId,lease);
        var result=await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w",["operation_id"]="op",["path"]="x.cs",["content"]="x"});
        Assert.Equal("AGENT_OFFLINE",result.ErrorCode);Assert.Empty(c.Sent);
    }
    [Fact] public async Task Old_disconnect_does_not_remove_replacement_connection()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s);
        var old=await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),new FakeConnection());var current=new FakeConnection();await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),current);r.Disconnect(d.DeviceId,old);
        var result=await r.ExecuteAsync(User("subject-a"),"project_info",new());Assert.False(result.IsError);Assert.Single(current.Sent);
    }
    [Fact] public async Task Timeout_after_dispatch_reports_unknown_and_uses_own_request_correlation()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s,TimeSpan.FromMilliseconds(30));var c=new FakeConnection{Reply=false};await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),c);
        var result=await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w",["operation_id"]="op"});Assert.Equal("OUTCOME_UNKNOWN",result.ErrorCode);Assert.NotEqual("op",Assert.Single(c.Sent).RequestId);
    }
    [Fact] public async Task Connecting_second_device_does_not_change_explicit_active_selection()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d1=await s.EnrollAsync("a","first");var d2=await s.EnrollAsync("a","second");await s.ActivateDeviceAsync("a",d1.DeviceId);var r=new GatewayRouter(s);var c1=new FakeConnection();var c2=new FakeConnection();await r.ConnectAsync(d1.DeviceId,Hello(d1.DeviceId,"w1"),c1);await r.ConnectAsync(d2.DeviceId,Hello(d2.DeviceId,"w2"),c2);
        await r.ExecuteAsync(User("subject-a"),"project_info",new());Assert.Single(c1.Sent);Assert.Empty(c2.Sent);
    }
    [Fact] public async Task Scope_and_disabled_employee_are_checked_on_every_request()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var r=new GatewayRouter(s);
        Assert.Equal("FORBIDDEN",(await r.ExecuteAsync(User("subject-a","files:read"),"create_file",new())).ErrorCode);
        await s.DisableEmployeeAsync("a");Assert.Equal("FORBIDDEN",(await r.ExecuteAsync(User("subject-a"),"project_info",new())).ErrorCode);
    }
    [Fact] public async Task Device_credentials_are_hashed_and_revocation_blocks_authentication()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");
        Assert.NotEqual(d.DeviceSecret,(await s.GetDeviceAsync(d.DeviceId))!.CredentialHash);Assert.NotNull(await s.AuthenticateDeviceAsync(d.DeviceId,d.DeviceSecret));Assert.Null(await s.AuthenticateDeviceAsync(d.DeviceId,"wrong"));await s.RevokeDeviceAsync(d.DeviceId);Assert.Null(await s.AuthenticateDeviceAsync(d.DeviceId,d.DeviceSecret));
    }
    [Fact] public async Task Unknown_agent_result_remains_unknown_in_owned_status_history_after_root_change()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);
        var r=new GatewayRouter(s);var c=new FakeConnection{Result=ToolResult.Fail("OUTCOME_UNKNOWN","unknown")};await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"old"),c);
        await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="old",["operation_id"]="op"});
        Assert.Equal("outcome_unknown",(await s.GetOperationAsync("old","op"))!.Status);
        var lease=await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"new"),new FakeConnection());r.Disconnect(d.DeviceId,lease);
        var status=await r.ExecuteAsync(User("subject-a"),"get_operation_status",new(){["workspace_id"]="old",["operation_id"]="op"});Assert.True(status.IsError);Assert.Equal("OUTCOME_UNKNOWN",status.ErrorCode);Assert.Equal("outcome_unknown",status.Data!["status"]!.GetValue<string>());
    }
    [Fact] public async Task Reused_operation_id_with_changed_payload_never_dispatches_again()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s);var c=new FakeConnection();await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),c);
        await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w",["operation_id"]="op",["content"]="first"});
        var changed=await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w",["operation_id"]="op",["content"]="changed"});Assert.Equal("OPERATION_ID_REUSED",changed.ErrorCode);Assert.Single(c.Sent);
    }
    [Fact] public async Task Enrollment_does_not_automatically_select_a_device()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");await s.EnrollAsync("a","pc");Assert.Null((await s.GetEmployeeAsync("a"))!.ActiveDeviceId);
    }
    [Fact] public async Task Copied_workspace_cannot_be_registered_by_another_device()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");await s.AllowEmployeeAsync("b","subject-b");var da=await s.EnrollAsync("a","pc");var db=await s.EnrollAsync("b","pc");var r=new GatewayRouter(s);await r.ConnectAsync(da.DeviceId,Hello(da.DeviceId,"w"),new FakeConnection());await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>r.ConnectAsync(db.DeviceId,Hello(db.DeviceId,"w"),new FakeConnection()));
    }
    [Fact] public async Task Retired_workspace_cannot_be_reactivated_after_server_restart()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s);await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"old"),new FakeConnection());await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"new"),new FakeConnection());var restarted=new GatewayRouter(s);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>restarted.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"old"),new FakeConnection()));
    }
    [Fact] public async Task Workspace_is_immutably_bound_to_root_across_server_restart()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");var r=new GatewayRouter(s);await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),new FakeConnection());var restarted=new GatewayRouter(s);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>restarted.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w") with{ProjectRoot="C:\\Other"},new FakeConnection()));
    }
    [Fact] public async Task Concurrent_duplicate_write_is_never_redispatched_and_lost_result_stays_unknown()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s,TimeSpan.FromMilliseconds(100));var c=new FakeConnection{Reply=false};await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),c);var args=new JsonObject{["workspace_id"]="w",["operation_id"]="op",["content"]="one"};
        var first=r.ExecuteAsync(User("subject-a"),"create_file",args);while(c.Sent.Count==0)await Task.Yield();var duplicate=await r.ExecuteAsync(User("subject-a"),"create_file",args);Assert.Equal("OUTCOME_UNKNOWN",duplicate.ErrorCode);Assert.Single(c.Sent);Assert.Equal("OUTCOME_UNKNOWN",(await first).ErrorCode);Assert.Equal("outcome_unknown",(await s.GetOperationAsync("w","op"))!.Status);
    }
    [Fact] public async Task Completed_duplicate_write_returns_receipt_without_dispatch_and_revoked_device_keeps_owned_history()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s);var c=new FakeConnection();await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),c);var args=new JsonObject{["workspace_id"]="w",["operation_id"]="op",["content"]="one"};await r.ExecuteAsync(User("subject-a"),"create_file",args);var duplicate=await r.ExecuteAsync(User("subject-a"),"create_file",args);Assert.False(duplicate.IsError);Assert.Single(c.Sent);
        await s.RevokeDeviceAsync(d.DeviceId);var status=await r.ExecuteAsync(User("subject-a"),"get_operation_status",new(){["workspace_id"]="w",["operation_id"]="op"});Assert.False(status.IsError);Assert.Equal("completed",status.Data!["status"]!.GetValue<string>());
    }
    [Fact] public async Task Live_status_recovers_unknown_to_durable_completed_metadata_without_persisting_file_body()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d=await s.EnrollAsync("a","pc");await s.ActivateDeviceAsync("a",d.DeviceId);var r=new GatewayRouter(s,TimeSpan.FromMilliseconds(30));await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),new FakeConnection{Reply=false});await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w",["operation_id"]="op",["content"]="secret source text"});
        var receipt=new FakeConnection{Result=ToolResult.Ok(new(){["status"]="completed",["sha256"]=new string('a',64),["content"]="secret source text"})};var lease=await r.ConnectAsync(d.DeviceId,Hello(d.DeviceId,"w"),receipt);var status=await r.ExecuteAsync(User("subject-a"),"get_operation_status",new(){["workspace_id"]="w",["operation_id"]="op"});Assert.False(status.IsError);r.Disconnect(d.DeviceId,lease);await s.RevokeDeviceAsync(d.DeviceId);
        var cached=await r.ExecuteAsync(User("subject-a"),"get_operation_status",new(){["workspace_id"]="w",["operation_id"]="op"});Assert.False(cached.IsError);Assert.Equal("completed",cached.Data!["status"]!.GetValue<string>());Assert.False(cached.Data.ContainsKey("content"));Assert.DoesNotContain("secret source text",(await s.GetOperationAsync("w","op"))!.Receipt!.ToJsonString());
    }
    [Fact] public async Task Switching_devices_permanently_retires_old_workspace_but_keeps_owner_status()
    {
        var s=CreateStore();await s.AllowEmployeeAsync("a","subject-a");var d1=await s.EnrollAsync("a","first");var d2=await s.EnrollAsync("a","second");await s.ActivateDeviceAsync("a",d1.DeviceId);var r=new GatewayRouter(s);await r.ConnectAsync(d1.DeviceId,Hello(d1.DeviceId,"w1"),new FakeConnection());await r.ExecuteAsync(User("subject-a"),"create_file",new(){["workspace_id"]="w1",["operation_id"]="op"});
        await s.ActivateDeviceAsync("a",d2.DeviceId);await r.ConnectAsync(d2.DeviceId,Hello(d2.DeviceId,"w2"),new FakeConnection());await s.ActivateDeviceAsync("a",d1.DeviceId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>r.ConnectAsync(d1.DeviceId,Hello(d1.DeviceId,"w1"),new FakeConnection()));
        await r.ConnectAsync(d1.DeviceId,Hello(d1.DeviceId,"w3"),new FakeConnection());Assert.Equal("WORKSPACE_CHANGED",(await r.ExecuteAsync(User("subject-a"),"read_file",new(){["workspace_id"]="w1",["path"]="x.cs"})).ErrorCode);Assert.False((await r.ExecuteAsync(User("subject-a"),"get_operation_status",new(){["workspace_id"]="w1",["operation_id"]="op"})).IsError);
    }
    private sealed class FakeConnection:IAgentConnection
    {
        public ToolResult? Result{get;init;} public bool Reply {get;init;}=true;public List<AgentEnvelope> Sent{get;}=[];
        public Task<ToolResult> DispatchAsync(AgentEnvelope request,CancellationToken ct){Sent.Add(request);return Reply?Task.FromResult(Result??ToolResult.Ok(new(){["workspace_id"]="w"})):Wait(ct);}
        private static async Task<ToolResult> Wait(CancellationToken ct){await Task.Delay(Timeout.Infinite,ct);return ToolResult.Ok(new());}
        public void Close(){}
    }
}
