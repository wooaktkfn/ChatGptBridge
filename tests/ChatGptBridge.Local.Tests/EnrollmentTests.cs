using ChatGptBridge.Gateway;
using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using Xunit;

public sealed class EnrollmentTests
{
    private static SqliteRegistry NewStore()
    {
        var path = Path.Combine(Path.GetTempPath(), "chatgptbridge-local-tests", Guid.NewGuid().ToString("N"), "router.sqlite");
        var store = new SqliteRegistry(path);
        store.InitializeAsync().GetAwaiter().GetResult();
        return store;
    }
    private static EnrollmentRequest Request(string invitation, string? id = null, string? secret = null)
        => new(invitation, id ?? Guid.NewGuid().ToString("N"), secret ?? SecretValues.NewSecret(), "Test PC");

    [Fact]
    public async Task Invitation_enrollment_retries_return_same_device_not_another_device()
    {
        var store = NewStore();
        var invitation = await store.CreateInvitationAsync("employee-a", DateTimeOffset.UtcNow.AddHours(1));
        var request = Request(invitation);
        var first = await store.AcceptInvitationAsync(request);
        var retry = await store.AcceptInvitationAsync(request);
        Assert.Equal(first.DeviceId, retry.DeviceId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.AcceptInvitationAsync(Request(invitation)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.AcceptInvitationAsync(request with { DeviceSecret = SecretValues.NewSecret() }));
    }

    [Fact]
    public async Task Expired_invitation_is_rejected()
    {
        var store = NewStore();
        var invitation = await store.CreateInvitationAsync("employee-a", DateTimeOffset.UtcNow.AddSeconds(-1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.AcceptInvitationAsync(Request(invitation)));
    }

    [Fact]
    public async Task Pair_code_is_one_use_and_relink_invalidates_previous_generation()
    {
        var store = NewStore();
        var request = Request(await store.CreateInvitationAsync("employee-a", DateTimeOffset.UtcNow.AddHours(1)));
        await store.AcceptInvitationAsync(request);
        var code = await store.CreatePairCodeAsync(request.DeviceId, request.DeviceSecret);
        var link = await store.RedeemPairCodeAsync(code.Code);
        Assert.NotNull(link);
        Assert.Null(await store.RedeemPairCodeAsync(code.Code));
        Assert.True(await store.IsLinkCurrentAsync(link!));
        var secondCode = await store.CreatePairCodeAsync(request.DeviceId, request.DeviceSecret);
        var next = await store.RedeemPairCodeAsync(secondCode.Code);
        Assert.NotNull(next);
        Assert.False(await store.IsLinkCurrentAsync(link!));
        Assert.True(await store.IsLinkCurrentAsync(next!));
    }

    [Fact]
    public async Task Revoked_device_cannot_refresh_pair_or_replay_old_enrollment()
    {
        var store = NewStore();
        var request = Request(await store.CreateInvitationAsync("employee-a", DateTimeOffset.UtcNow.AddHours(1)));
        await store.AcceptInvitationAsync(request);
        var code = await store.CreatePairCodeAsync(request.DeviceId, request.DeviceSecret);
        var link = await store.RedeemPairCodeAsync(code.Code);
        await store.RevokeDeviceAsync(request.DeviceId);
        Assert.Null(await store.AuthenticateDeviceAsync(request.DeviceId, request.DeviceSecret));
        Assert.False(await store.IsLinkCurrentAsync(link!));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.AcceptInvitationAsync(request));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.CreatePairCodeAsync(request.DeviceId, request.DeviceSecret));
    }

    [Fact]
    public async Task Workspace_ownership_and_retirement_survive_reopening_store()
    {
        var store = NewStore();
        var a = Request(await store.CreateInvitationAsync("employee-a", DateTimeOffset.UtcNow.AddHours(1)));
        var b = Request(await store.CreateInvitationAsync("employee-b", DateTimeOffset.UtcNow.AddHours(1)));
        await store.AcceptInvitationAsync(a); await store.AcceptInvitationAsync(b);
        var w = new WorkspaceRecord("workspace-a", "employee-a", a.DeviceId, "root-hash");
        await store.RegisterWorkspaceSetAsync(a.DeviceId, "employee-a", [w], w.WorkspaceId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.RegisterWorkspaceSetAsync(b.DeviceId, "employee-b", [w with { DeviceId=b.DeviceId, EmployeeId="employee-b" }], w.WorkspaceId));
        await store.RegisterWorkspaceSetAsync(a.DeviceId, "employee-a", [], null);
        var reopened = new SqliteRegistry(store.DatabasePath);
        await reopened.InitializeAsync();
        Assert.True((await reopened.GetWorkspaceAsync(w.WorkspaceId))!.Retired);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            reopened.RegisterWorkspaceSetAsync(a.DeviceId, "employee-a", [w], w.WorkspaceId));
    }

    [Fact]
    public async Task Router_operation_receipt_never_stores_file_body()
    {
        var store = NewStore();
        var operation = new OperationRecord("w", "op", "e", "d", "payload-hash", "outcome_unknown");
        Assert.True(await store.ReserveOperationAsync(operation));
        Assert.False(await store.ReserveOperationAsync(operation));
        await store.CompleteOperationAsync("w", "op", "completed", new() { ["status"]="completed", ["sha256"]="ok", ["content"]="DO NOT STORE" });
        Assert.Null((await store.GetOperationAsync("w", "op"))!.Receipt!["content"]);
    }
}
