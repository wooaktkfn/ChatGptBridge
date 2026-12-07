using ChatGptBridge.LocalShared;
using ChatGptBridge.LocalRouter;
using Xunit;
public sealed class ConfigurationTests
{
    [Theory]
    [InlineData("http://192.168.0.10:54643")]
    [InlineData("https://user:secret@192.168.0.10:54643")]
    [InlineData("https://192.168.0.10:54643/unexpected")]
    [InlineData("https://192.168.0.10:54643?token=secret")]
    public void Unsafe_router_origins_fail_closed(string uri)
        => Assert.Throws<ArgumentException>(() => RouterAddress.Validate(uri));
    [Theory]
    [InlineData("https://evil.test/callback")]
    [InlineData("https://chatgpt.com/connector/oauth/*")]
    [InlineData("https://chatgpt.com@evil.test/connector/oauth/a")]
    public void Callback_must_be_explicit_ChatGPT_https_uri(string uri)
        => Assert.Throws<ArgumentException>(() => RouterOptions.ValidateCallback(uri));
    [Fact]
    public void Unknown_resource_is_not_accepted()
    {
        var c = new RouterOptions { BaseUrl="https://192.168.0.10:54643", TunnelResource="https://api.openai.com/v1/mcp/tunnel_0123456789abcdef0123456789abcdef" };
        Assert.True(c.IsResourceAllowed(c.McpResource));
        Assert.False(c.IsResourceAllowed("https://evil.test/mcp"));
        Assert.False(c.IsResourceAllowed(c.McpResource + "/"));
    }
}
