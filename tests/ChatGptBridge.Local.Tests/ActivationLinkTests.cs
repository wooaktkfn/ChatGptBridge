using ChatGptBridge.LocalShared;
using Xunit;

public sealed class ActivationLinkTests
{
    private static readonly string Ticket=new('a',64);
    private static string Web=>"https://bridge.company.test/activate#ticket="+Ticket+"&employee=employee-01&expires=4102444800";
    [Fact]
    public void Reopening_an_already_completed_activation_does_not_replace_the_device()
    {
        var registration=ActivationLink.Parse(Web);
        var pending=new LocalState().BeginEnrollment(registration);
        var enrolled=pending with{Enrolled=true,PendingEnrollment=null,EnrollmentInvitationHash=SecretValues.Hash(Ticket)};
        var repeated=enrolled.BeginEnrollment(registration);
        Assert.True(repeated.Enrolled);
        Assert.Null(repeated.PendingEnrollment);
        Assert.Equal(enrolled.Credential,repeated.Credential);
        Assert.Same(enrolled.Catalog,repeated.Catalog);
    }
    [Fact]
    public void Pending_activation_reuses_device_identity_after_a_lost_response()
    {
        var registration=ActivationLink.Parse(Web);
        var pending=new LocalState().BeginEnrollment(registration);
        var retry=pending.BeginEnrollment(registration);
        Assert.False(retry.Enrolled);
        Assert.Equal(pending.Credential,retry.Credential);
        Assert.True(SecretValues.IsId(retry.Credential!.DeviceId));
        Assert.True(SecretValues.IsSecret(retry.Credential.DeviceSecret));
        Assert.Equal(registration,retry.PendingEnrollment);
        Assert.Equal(registration.Profile,retry.Profile);
        var replacement=retry.BeginEnrollment(registration with{Invitation=new string('b',64)});
        Assert.NotEqual(retry.Credential,replacement.Credential);
    }
    [Fact]
    public void Web_and_protocol_links_produce_same_public_enrollment()
    {
        var registration=ActivationLink.Parse(Web);
        var protocol=ActivationLink.Parse("chatgptbridge://activate?server=https%3A%2F%2Fbridge.company.test&ticket="+Ticket+"&employee=employee-01&expires=4102444800");
        Assert.Equal(registration,protocol);
        Assert.Equal("employee-01",registration.EmployeeId);
        Assert.Equal(Ticket,registration.Invitation);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4102444800),registration.ExpiresAt);
        Assert.Equal(Web,ActivationLink.BuildWeb(registration));
        Assert.Equal("",registration.Profile.RootCertificatePem);
        Assert.Equal(registration,ActivationLink.Parse("chatgptbridge://activate?server=https%3A%2F%2FBRIDGE.company.test%2F&ticket="+Ticket+"&employee=employee-01&expires=4102444800"));
    }

    [Theory]
    [InlineData("&ticket=duplicate")]
    [InlineData("&unexpected=value")]
    [InlineData("&employee=other")]
    public void Ambiguous_or_unknown_fields_are_rejected(string addition)
        =>Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web+addition));

    [Fact]
    public void Expired_tickets_and_private_servers_are_rejected()
    {
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("4102444800","1")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("bridge.company.test","127.0.0.1")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("/activate#","/activate?")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("employee-01","other%2Femployee")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("/activate#","/different#")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web.Replace("4102444800","not-a-date")));
        Assert.Throws<ArgumentException>(()=>ActivationLink.Parse(Web+new string('x',4096)));
    }

    [Fact]
    public void Public_company_origin_uses_system_certificate_trust()
    {
        var profile=new CompanyProfile("https://bridge.company.test","","");
        profile.Validate();
        Assert.Equal("https://bridge.company.test/mcp",RouterAddress.Endpoint(profile.RouterBaseUrl,"mcp").AbsoluteUri);
    }

    [Theory]
    [InlineData("https://192.168.0.40:54643")]
    [InlineData("https://localhost")]
    [InlineData("https://router.internal")]
    [InlineData("https://bridge.company.test:54643")]
    public void Empty_certificate_information_cannot_silently_trust_a_private_or_nonstandard_origin(string origin)
        =>Assert.Throws<ArgumentException>(()=>new CompanyProfile(origin,"","").Validate());
}
