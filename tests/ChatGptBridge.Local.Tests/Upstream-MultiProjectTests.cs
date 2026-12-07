using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Gateway;
using Xunit;
using ChatGptBridge.LocalRouter;

namespace ChatGptBridge.Gateway.Tests;

public sealed class MultiProjectTests
{
    private static SqliteRegistry CreateStore()
    {
        var path=Path.Combine(Path.GetTempPath(),"chatgptbridge-local-routing-tests",Guid.NewGuid().ToString("N"),"routing.sqlite");
        var store=new SqliteRegistry(path);store.InitializeAsync().GetAwaiter().GetResult();return store;
    }

    private static ClaimsPrincipal User(string scope = "files:read files:write") => new(new ClaimsIdentity([new("sub", "subject"), new("scope", scope)], "test"));
    private static AgentHello Hello(string device, string selected = "a", params (string Id, string Name, string Root, bool Writes)[] projects)
    {
        var entries = projects.Length == 0 ? new[] { ("a", "Alpha", "C:\\Alpha", false), ("b", "Beta", "C:\\Beta", true) } : projects;
        return JsonSerializer.Deserialize<AgentHello>(JsonSerializer.Serialize(new { deviceId = device, workspaceId = selected, projectRoot = "C:\\Alpha", writesEnabled = false, paused = false, agentVersion = "test", projects = entries.Select(p => new { workspaceId = p.Item1, name = p.Item2, projectRoot = p.Item3, writesEnabled = p.Item4 }) }), BridgeJson.Options)!;
    }
    private static async Task<(SqliteRegistry Store, DeviceEnrollment Device, GatewayRouter Router)> Setup()
    {
        var store = CreateStore(); await store.AllowEmployeeAsync("employee", "subject");
        var device = await store.EnrollAsync("employee", "pc"); await store.ActivateDeviceAsync("employee", device.DeviceId);
        return (store, device, new GatewayRouter(store));
    }
    [Fact] public async Task Each_root_dispatches_independently_and_selection_does_not_retire_siblings()
    {
        var (store, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), connection);
        foreach (var id in new[] { "a", "b" }) Assert.False((await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = id, ["path"] = "same.cs" })).IsError);
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId, "b"), connection);
        Assert.False((await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = "a", ["path"] = "same.cs" })).IsError);
        Assert.Equal("b", (await store.GetDeviceAsync(device.DeviceId))!.CurrentWorkspaceId);
        Assert.Equal(new[] { "a", "b", "a" }, connection.Sent.Select(x => x.Payload!["arguments"]!["workspace_id"]!.GetValue<string>()));
    }
    [Fact] public async Task Write_consent_is_per_project_even_when_another_project_is_selected()
    {
        var (_, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), connection);
        Assert.Equal("WRITES_DISABLED", (await router.ExecuteAsync(User(), "create_file", new() { ["workspace_id"] = "a", ["operation_id"] = "same" })).ErrorCode);
        Assert.False((await router.ExecuteAsync(User(), "create_file", new() { ["workspace_id"] = "b", ["operation_id"] = "same" })).IsError);
        Assert.Single(connection.Sent);
    }
    [Fact] public async Task Project_discovery_requires_read_scope_and_explicit_choice_when_ambiguous()
    {
        var (_, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), connection);
        Assert.Equal("FORBIDDEN", (await router.ExecuteAsync(User("files:write"), "list_projects", new())).ErrorCode);
        var list = await router.ExecuteAsync(User("files:read"), "list_projects", new());
        Assert.False(list.IsError); Assert.Equal("list_projects", Assert.Single(connection.Sent).Payload!["tool"]!.GetValue<string>());
        connection.Sent.Clear();
        Assert.Equal("PROJECT_SELECTION_REQUIRED", (await router.ExecuteAsync(User(), "project_info", new())).ErrorCode);
        Assert.False((await router.ExecuteAsync(User(), "project_info", new() { ["workspace_id"] = "b" })).IsError);
        Assert.Equal("b", Assert.Single(connection.Sent).Payload!["arguments"]!["workspace_id"]!.GetValue<string>());
    }
    [Fact] public async Task Rejected_snapshot_is_atomic_and_does_not_replace_the_live_connection()
    {
        var (store, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), connection);
        var bad = Hello(device.DeviceId, "c", ("c", "Gamma", "C:\\Gamma", false), ("b", "Beta", "C:\\Changed", true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConnectAsync(device.DeviceId, bad, new Connection()));
        Assert.Null(await store.GetWorkspaceAsync("c")); Assert.False(connection.Closed);
        Assert.False((await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = "a" })).IsError);
    }
    [Theory]
    [InlineData("duplicate-root-separators")][InlineData("rooted-without-drive")][InlineData("duplicate-id")][InlineData("duplicate-name")][InlineData("duplicate-root")][InlineData("relative-root")][InlineData("unc-root")][InlineData("too-many")][InlineData("bad-id")][InlineData("bad-name")]
    public async Task Malformed_snapshots_are_rejected_before_any_registration(string kind)
    {
        var (store, device, router) = await Setup();
        var entries = new[] { ("a", "Alpha", "C:\\Alpha", false), ("b", "Beta", "C:\\Beta", true) };
        entries = kind switch {
            "duplicate-root-separators" => [("a", "Alpha", "C:\\Alpha\\Sub", false), ("b", "Beta", "c:/alpha//sub", true)],
            "rooted-without-drive" => [("a", "Alpha", "\\Alpha", false)],
            "duplicate-id" => [entries[0], ("a", "Beta", "C:\\Beta", true)],
            "duplicate-name" => [entries[0], ("b", "ALPHA", "C:\\Beta", true)],
            "duplicate-root" => [entries[0], ("b", "Beta", "c:/alpha/", true)],
            "relative-root" => [("a", "Alpha", "relative", false)],
            "unc-root" => [("a", "Alpha", "\\\\server\\share", false)],
            "too-many" => Enumerable.Range(0, 33).Select(i => ("w" + i, "Project " + i, "C:\\Root" + i, false)).ToArray(),
            "bad-id" => [("../a", "Alpha", "C:\\Alpha", false)],
            "bad-name" => [("a", new string('x',81), "C:\\Alpha", false)], _ => entries };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConnectAsync(device.DeviceId, Hello(device.DeviceId, entries[0].Item1, entries), new Connection()));
        Assert.Null(await store.GetWorkspaceAsync(entries[0].Item1));
    }
    [Fact] public async Task Removed_project_cannot_be_reintroduced_but_owned_status_survives()
    {
        var (_, device, router) = await Setup();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), new Connection());
        await router.ExecuteAsync(User(), "create_file", new() { ["workspace_id"] = "b", ["operation_id"] = "op" });
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId, "a", ("a", "Alpha", "C:\\Alpha", false)), new Connection());
        Assert.Equal("WORKSPACE_CHANGED", (await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = "b" })).ErrorCode);
        Assert.False((await router.ExecuteAsync(User(), "get_operation_status", new() { ["workspace_id"] = "b", ["operation_id"] = "op" })).IsError);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), new Connection()));
    }
    [Fact] public async Task Device_switch_retires_every_root_on_both_devices()
    {
        var (store, first, router) = await Setup(); var second = await store.EnrollAsync("employee", "other");
        await router.ConnectAsync(first.DeviceId, Hello(first.DeviceId), new Connection());
        await router.ConnectAsync(second.DeviceId, Hello(second.DeviceId, "c", ("c", "Gamma", "C:\\Gamma", false), ("d", "Delta", "C:\\Delta", false)), new Connection());
        await store.ActivateDeviceAsync("employee", second.DeviceId);
        Assert.Equal("WORKSPACE_CHANGED", (await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = "d" })).ErrorCode);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConnectAsync(second.DeviceId, Hello(second.DeviceId, "c", ("c", "Gamma", "C:\\Gamma", false)), new Connection()));
        await store.ActivateDeviceAsync("employee", first.DeviceId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConnectAsync(first.DeviceId, Hello(first.DeviceId, "b", ("b", "Beta", "C:\\Beta", true)), new Connection()));
    }
    [Fact] public async Task Empty_snapshot_retires_all_roots_and_history_remains_readable()
    {
        var (store, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), connection);
        await router.ExecuteAsync(User(), "create_file", new() { ["workspace_id"] = "b", ["operation_id"] = "op" });
        await router.ConnectAsync(device.DeviceId, new(device.DeviceId, "", "", false, false, "test", []), connection);
        Assert.True((await store.GetWorkspaceAsync("a"))!.Retired); Assert.True((await store.GetWorkspaceAsync("b"))!.Retired);
        Assert.Null((await store.GetDeviceAsync(device.DeviceId))!.CurrentWorkspaceId);
        Assert.Equal("NO_PROJECTS", (await router.ExecuteAsync(User(), "project_info", new())).ErrorCode);
        Assert.False((await router.ExecuteAsync(User(), "get_operation_status", new() { ["workspace_id"] = "b", ["operation_id"] = "op" })).IsError);
    }
    [Fact] public async Task Legacy_agent_lists_singleton_without_sending_an_unsupported_tool()
    {
        var (_, device, router) = await Setup(); var connection = new Connection();
        await router.ConnectAsync(device.DeviceId, new(device.DeviceId, "legacy", "C:\\Legacy", true, false, "0.1.0"), connection);
        var result = await router.ExecuteAsync(User(), "list_projects", new());
        Assert.Equal("legacy", Assert.Single(result.Data!["projects"]!.AsArray())!["workspace_id"]!.GetValue<string>());
        Assert.Empty(connection.Sent);
        Assert.False((await router.ExecuteAsync(User(), "project_info", new())).IsError);
        Assert.Single(connection.Sent);
    }
    [Fact] public async Task Concurrent_snapshot_registration_cannot_publish_an_older_lease_after_the_newer_snapshot()
    {
        var store = new BlockingRegistry(); await store.AllowEmployeeAsync("employee", "subject");
        var device = await store.EnrollAsync("employee", "pc"); await store.ActivateDeviceAsync("employee", device.DeviceId);
        var router = new GatewayRouter(store); var first = new Connection(); var second = new Connection();
        var oldConnect = router.ConnectAsync(device.DeviceId, Hello(device.DeviceId), first);
        await store.FirstSnapshotCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newConnect = router.ConnectAsync(device.DeviceId, Hello(device.DeviceId, "a", ("a", "Alpha", "C:\\Alpha", false)), second);
        Assert.False(newConnect.IsCompleted); Assert.Equal(1, store.Registrations);
        store.ReleaseFirst.SetResult(); await Task.WhenAll(oldConnect, newConnect);
        Assert.True(first.Closed); Assert.False(second.Closed); Assert.True((await store.GetWorkspaceAsync("b"))!.Retired);
        Assert.False((await router.ExecuteAsync(User(), "read_file", new() { ["workspace_id"] = "a" })).IsError);
        Assert.Empty(first.Sent); Assert.Single(second.Sent);
    }
    [Fact] public async Task Registry_rejects_malformed_set_without_retiring_or_creating_any_records()
    {
        var (store, device, _) = await Setup();
        var a = new WorkspaceRecord("a", "employee", device.DeviceId, "root-a");
        var b = new WorkspaceRecord("b", "employee", device.DeviceId, "root-b");
        await store.RegisterWorkspaceSetAsync(device.DeviceId, "employee", [a, b], "a");
        var c = new WorkspaceRecord("c", "employee", device.DeviceId, "root-c");
        foreach (var bad in new[] { new[] { c, b with { Retired = true } }, new[] { c, b with { EmployeeId = "foreign" } }, new[] { c, c }, new[] { c, b with { RootHash = "root-c" } } })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.RegisterWorkspaceSetAsync(device.DeviceId, "employee", bad, "c"));
        Assert.Null(await store.GetWorkspaceAsync("c")); Assert.False((await store.GetWorkspaceAsync("a"))!.Retired);
        await store.RegisterWorkspaceAsync(a); Assert.True((await store.GetWorkspaceAsync("b"))!.Retired);
    }
    private sealed class BlockingRegistry : IRegistry
    {
        private readonly SqliteRegistry inner = CreateStore();
        public TaskCompletionSource FirstSnapshotCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Registrations { get; private set; }
        public async Task RegisterWorkspaceSetAsync(string deviceId, string employeeId, IReadOnlyList<WorkspaceRecord> workspaces, string? selectedWorkspaceId)
        {
            Registrations++; await inner.RegisterWorkspaceSetAsync(deviceId, employeeId, workspaces, selectedWorkspaceId);
            if (Registrations == 1) { FirstSnapshotCommitted.SetResult(); await ReleaseFirst.Task; }
        }
        public Task InitializeAsync() => inner.InitializeAsync();
        public Task AllowEmployeeAsync(string id, string subject) => inner.AllowEmployeeAsync(id, subject);
        public Task DisableEmployeeAsync(string id) => inner.DisableEmployeeAsync(id);
        public Task<EmployeeRecord?> ResolveEmployeeAsync(string subject) => inner.ResolveEmployeeAsync(subject);
        public Task<EmployeeRecord?> GetEmployeeAsync(string id) => inner.GetEmployeeAsync(id);
        public Task<DeviceEnrollment> EnrollAsync(string employeeId, string deviceName) => inner.EnrollAsync(employeeId, deviceName);
        public Task<DeviceRecord?> GetDeviceAsync(string id) => inner.GetDeviceAsync(id);
        public Task<DeviceRecord?> AuthenticateDeviceAsync(string id, string secret) => inner.AuthenticateDeviceAsync(id, secret);
        public Task RevokeDeviceAsync(string id) => inner.RevokeDeviceAsync(id);
        public Task<bool> ActivateDeviceAsync(string employeeId, string deviceId) => inner.ActivateDeviceAsync(employeeId, deviceId);
        public Task RegisterWorkspaceAsync(WorkspaceRecord workspace) => inner.RegisterWorkspaceAsync(workspace);
        public Task<WorkspaceRecord?> GetWorkspaceAsync(string id) => inner.GetWorkspaceAsync(id);
        public Task<OperationRecord?> GetOperationAsync(string workspace, string operation) => inner.GetOperationAsync(workspace, operation);
        public Task<bool> ReserveOperationAsync(OperationRecord record) => inner.ReserveOperationAsync(record);
        public Task CompleteOperationAsync(string workspace, string operation, string status, JsonObject? receipt) => inner.CompleteOperationAsync(workspace, operation, status, receipt);
    }
    private sealed class Connection : IAgentConnection
    {
        public List<AgentEnvelope> Sent { get; } = []; public bool Closed { get; private set; }
        public void Close() => Closed = true;
        public Task<ToolResult> DispatchAsync(AgentEnvelope request, CancellationToken ct) { Sent.Add(request); return Task.FromResult(ToolResult.Ok(new() { ["workspace_id"] = request.Payload!["arguments"]!["workspace_id"]?.DeepClone() })); }
    }
}
