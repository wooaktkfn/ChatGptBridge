using System.Security.Claims;
using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using OpenIddict.Abstractions;
using Xunit;

public sealed class LocalAuthorizationTests
{
    [Fact]
    public void Anonymous_claim_bag_cannot_supply_routing_identity()
    {
        var user=new ClaimsPrincipal(new ClaimsIdentity([
            new("sub","local:e"),new("cgb_employee","e"),new("cgb_device","d"),new("cgb_generation","1")
        ]));
        Assert.Null(LocalAuthorization.ReadLink(user));
    }
    [Fact]
    public void Subject_must_match_server_issued_employee_identity()
    {
        var link=new LocalLink("employee-a","device-a",2);
        var user=LocalAuthorization.CreatePrincipal(link,["files:read"],["https://192.168.0.10:54643/mcp"]);
        Assert.Equal(link,LocalAuthorization.ReadLink(user));
        user.SetClaim("sub","local:another-employee");
        Assert.Null(LocalAuthorization.ReadLink(user));
    }
    [Fact]
    public async Task Issuing_new_invitation_invalidates_older_unconsumed_invitation()
    {
        var path=Path.Combine(Path.GetTempPath(),"chatgptbridge-local-tests",Guid.NewGuid().ToString("N"),"db.sqlite");
        var store=new SqliteRegistry(path);await store.InitializeAsync();
        var first=await store.CreateInvitationAsync("e",DateTimeOffset.UtcNow.AddHours(1));
        var next=await store.CreateInvitationAsync("e",DateTimeOffset.UtcNow.AddHours(1));
        var identity=new EnrollmentRequest(first,Guid.NewGuid().ToString("N"),SecretValues.NewSecret(),"pc");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.AcceptInvitationAsync(identity));
        Assert.Equal(identity.DeviceId,(await store.AcceptInvitationAsync(identity with{Invitation=next})).DeviceId);
    }
}
