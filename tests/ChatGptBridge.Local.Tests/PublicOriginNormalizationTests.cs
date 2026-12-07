using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using Xunit;

public sealed class PublicOriginNormalizationTests
{
    [Fact]
    public void Unicode_company_domain_uses_browser_IDNA_authority_for_issuer_and_activation()
    {
        var options=new RouterOptions {BaseUrl="https://127.0.0.1:54644",PublicBaseUrl="https://회사.com"};
        options.Validate();
        Assert.Equal("xn--vf4b131b.com",options.PublicOrigin.Authority);
        Assert.Equal("https://xn--vf4b131b.com/",options.Issuer);
        var registration=new EnrollmentFile(1,new CompanyProfile("https://회사.com","",""),new string('a',64),DateTimeOffset.UtcNow.AddHours(1),"employee-a");
        var web=ActivationLink.BuildWeb(registration);
        Assert.StartsWith("https://xn--vf4b131b.com/activate#",web);
        Assert.Equal("https://xn--vf4b131b.com",ActivationLink.Parse(web).Profile.RouterBaseUrl);
    }
}
