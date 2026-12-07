using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using Xunit;

public sealed class ActivationRegistryTests
{
    private static async Task<SqliteRegistry> Store()
    {
        var store=new SqliteRegistry(Path.Combine(Path.GetTempPath(),"cgb-activation",Guid.NewGuid().ToString("N"),"registry.sqlite"));
        await store.InitializeAsync();return store;
    }
    private static EnrollmentRequest Device(string ticket)=>new(ticket,Guid.NewGuid().ToString("N"),SecretValues.NewSecret(),"Activation test PC");

    [Fact]
    public async Task Issuing_replacement_link_invalidates_unused_old_link_and_does_not_affect_other_employee()
    {
        var store=await Store();
        var old=await store.CreateInvitationAsync("employee-a",DateTimeOffset.UtcNow.AddHours(1));
        var other=await store.CreateInvitationAsync("employee-b",DateTimeOffset.UtcNow.AddHours(1));
        var replacement=await store.CreateInvitationAsync("employee-a",DateTimeOffset.UtcNow.AddHours(1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.AcceptInvitationAsync(Device(old)));
        Assert.Equal("employee-a",(await store.AcceptInvitationAsync(Device(replacement))).EmployeeId);
        Assert.Equal("employee-b",(await store.AcceptInvitationAsync(Device(other))).EmployeeId);
    }

    [Fact]
    public async Task Used_link_cannot_reactivate_previous_PC_after_replacement_PC_enrollment()
    {
        var store=await Store();
        var first=Device(await store.CreateInvitationAsync("employee-a",DateTimeOffset.UtcNow.AddHours(1)));
        await store.AcceptInvitationAsync(first);
        var pair=await store.CreatePairCodeAsync(first.DeviceId,first.DeviceSecret);
        var grant=await store.RedeemPairCodeAsync(pair.Code);
        var second=Device(await store.CreateInvitationAsync("employee-a",DateTimeOffset.UtcNow.AddHours(1)));
        await store.AcceptInvitationAsync(second);
        Assert.False(await store.IsLinkCurrentAsync(grant!));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.AcceptInvitationAsync(first));
        Assert.Equal(second.DeviceId,(await store.GetEmployeeAsync("employee-a"))!.ActiveDeviceId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.AcceptInvitationAsync(Device(second.Invitation)));
    }

    [Fact]
    public async Task Link_retry_survives_restart_but_disabled_employee_is_rejected()
    {
        var store=await Store();
        var request=Device(await store.CreateInvitationAsync("employee-a",DateTimeOffset.UtcNow.AddHours(1)));
        var result=await store.AcceptInvitationAsync(request);
        var reopened=new SqliteRegistry(store.DatabasePath);await reopened.InitializeAsync();
        Assert.Equal(result,await reopened.AcceptInvitationAsync(request));
        await reopened.DisableEmployeeAsync("employee-a");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>reopened.AcceptInvitationAsync(request));
    }
}
