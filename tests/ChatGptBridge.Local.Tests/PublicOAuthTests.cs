using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class PublicOAuthTests
{
    [Fact]
    public void Public_router_uses_canonical_https_identity_without_tunnel_or_callback_configuration()
    {
        var options=JsonSerializer.Deserialize<RouterOptions>("""
        {"baseUrl":"https://127.0.0.1:54644","publicBaseUrl":"https://bridge.example.com"}
        """,LocalJson.Options)!;
        Assert.Equal("https://bridge.example.com/mcp",options.McpResource);
        Assert.Equal("https://bridge.example.com/",options.Issuer);
        options.Validate();
        Assert.False(options.IsResourceAllowed("https://127.0.0.1:54644/mcp"));
    }

    [Fact]
    public void Public_router_rejects_tunnel_configuration_and_audience()
    {
        const string id = "tunnel_00000000000000000000000000000001";
        var options = new RouterOptions {
            BaseUrl = "https://127.0.0.1:54644", PublicBaseUrl = "https://bridge.example.com",
            TunnelId = id, TunnelResource = $"https://api.openai.com/v1/mcp/{id}"
        };
        Assert.False(options.IsResourceAllowed(options.TunnelResource));
        Assert.Throws<ArgumentException>(options.Validate);
    }

    [Theory]
    [InlineData("http://bridge.example.com")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://bridge.example.com:54643")]
    [InlineData("https://bridge.example.com/mcp")]
    [InlineData("https://user@bridge.example.com")]
    [InlineData("https://bridge.internal")]
    [InlineData("https://bridge.example.com.")]
    public void Public_identity_rejects_unsafe_or_noncanonical_origins(string origin)
        =>Assert.Throws<ArgumentException>(()=>RouterOptions.ValidatePublicOrigin(origin));

    [Fact]
    public async Task Public_discovery_and_challenge_use_public_origin_and_advertise_secretless_cimd()
    {
        await WithHost(async(http,options,_)=>{
            var metadata=await http.GetFromJsonAsync<JsonObject>("/.well-known/oauth-authorization-server");
            Assert.Equal("https://bridge.example.com/",metadata!["issuer"]!.GetValue<string>());
            Assert.Equal("https://bridge.example.com/connect/token",metadata["token_endpoint"]!.GetValue<string>());
            Assert.True(metadata["client_id_metadata_document_supported"]!.GetValue<bool>());
            Assert.True(metadata["authorization_response_iss_parameter_supported"]!.GetValue<bool>());
            Assert.Contains("none",metadata["token_endpoint_auth_methods_supported"]!.AsArray().Select(v=>v!.GetValue<string>()));
            using var challenge=await http.GetAsync("/mcp");
            Assert.Equal(HttpStatusCode.Unauthorized,challenge.StatusCode);
            Assert.Contains("https://bridge.example.com/.well-known/oauth-protected-resource/mcp",challenge.Headers.WwwAuthenticate.ToString());
            http.DefaultRequestHeaders.Host=options.Origin.Authority;
            using var privateHost=await http.GetAsync("/.well-known/oauth-authorization-server");
            Assert.Equal(HttpStatusCode.BadRequest,privateHost.StatusCode);
        });
    }

    [Fact]
    public async Task Activation_page_does_not_accept_or_echo_credentials_in_http_queries()
    {
        await WithHost(async(http,_,_)=>{
            using var page=await http.GetAsync("/activate");
            Assert.Equal(HttpStatusCode.OK,page.StatusCode);
            Assert.Contains("id=\"launch\"",await page.Content.ReadAsStringAsync());
            using var query=await http.GetAsync("/activate?ticket=sensitive-test-value");
            Assert.Equal(HttpStatusCode.BadRequest,query.StatusCode);
            Assert.DoesNotContain("sensitive-test-value",await query.Content.ReadAsStringAsync());
            using var script=await http.GetAsync("/activate.js");
            Assert.Equal(HttpStatusCode.OK,script.StatusCode);
            var javascript=await script.Content.ReadAsStringAsync();
            Assert.Contains("chatgptbridge://open",javascript);
            Assert.DoesNotContain("chatgptbridge://activate?",javascript);
        });
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("redirect")]
    [InlineData("methods")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("http-redirect")]
    public async Task Invalid_or_redirected_client_metadata_never_reaches_pair_approval(string failure)
    {
        await WithHost(async(http,options,_)=>{
            using var query=new FormUrlEncodedContent(AuthorizeForm("https://chatgpt.com/oauth/client.json",
                "https://chatgpt.com/connector_platform_oauth_redirect",options.McpResource,new string('a',43)));
            using var response=await http.GetAsync("/connect/authorize?"+await query.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);
            Assert.DoesNotContain("name=\"pair_code\"",await response.Content.ReadAsStringAsync());
        },request=>{
            var valid=new JsonObject{["client_id"]=request.RequestUri!.AbsoluteUri,
                ["redirect_uris"]=new JsonArray("https://chatgpt.com/connector_platform_oauth_redirect"),
                ["token_endpoint_auth_methods_supported"]=new JsonArray("none","private_key_jwt"),
                ["token_endpoint_auth_method"]="private_key_jwt",["grant_types"]=new JsonArray("authorization_code","refresh_token"),["response_types"]=new JsonArray("code")};
            if(failure=="identity")valid["client_id"]="https://foreign.example/client.json";
            if(failure=="redirect")valid["redirect_uris"]=new JsonArray("https://chatgpt.com/connector/oauth/not-published");
            if(failure=="methods")valid["token_endpoint_auth_methods_supported"]=new JsonArray("private_key_jwt");
            var json=failure switch{
                "duplicate"=>valid.ToJsonString().Insert(1,"\"client_id\":\"https://foreign.example/client.json\","),
                "malformed"=>"{not-json", "oversized"=>new string('x',32769),_=>valid.ToJsonString()};
            return new HttpResponseMessage(failure=="http-redirect"?HttpStatusCode.Redirect:HttpStatusCode.OK){Content=new StringContent(json,Encoding.UTF8,"application/json")};
        });
    }

    [Theory]
    [InlineData("https://chatgpt.com/oauth/client.json","https://chatgpt.com/connector_platform_oauth_redirect")]
    [InlineData("https://chatgpt.com/oauth/test_callback/client.json","https://chatgpt.com/connector/oauth/test_callback")]
    public async Task Cimd_authorization_uses_exact_metadata_redirect_and_pkce_without_client_secret(string clientId,string redirect)
    {
        await WithHost(async(http,options,registry)=>{
            var credential=new LocalDeviceCredential(Guid.NewGuid().ToString("N"),SecretValues.NewSecret());
            var invitation=await registry.CreateInvitationAsync("personal-test",DateTimeOffset.UtcNow.AddHours(1));
            await registry.AcceptInvitationAsync(new(invitation,credential.DeviceId,credential.DeviceSecret,"Personal Test PC"));
            var pair=await registry.CreatePairCodeAsync(credential.DeviceId,credential.DeviceSecret);
            var verifier=new string('v',64);
            var challenge=Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+','-').Replace('/','_');
            var form=AuthorizeForm(clientId,redirect,options.McpResource,challenge);
            using var query=new FormUrlEncodedContent(form);
            using var approval=await http.GetAsync("/connect/authorize?"+await query.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK,approval.StatusCode);
            Assert.Contains(redirect,approval.Headers.GetValues("Content-Security-Policy").Single());
            var html=await approval.Content.ReadAsStringAsync();
            foreach(Match field in Regex.Matches(html,"<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">"))
                form[WebUtility.HtmlDecode(field.Groups[1].Value)]=WebUtility.HtmlDecode(field.Groups[2].Value);
            form["pair_code"]=pair.Code;form["decision"]="approve";
            using var approved=await http.PostAsync("/connect/authorize",new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.Redirect,approved.StatusCode);
            var response=approved.Headers.Location!.Query.TrimStart('?').Split('&').Select(p=>p.Split('=',2))
                .ToDictionary(p=>p[0],p=>Uri.UnescapeDataString(p[1]));
            Assert.Equal("https://bridge.example.com/",response["iss"]);
            var exchangeForm=new Dictionary<string,string>{["grant_type"]="authorization_code",["client_id"]=clientId,
                ["code"]=response["code"],["redirect_uri"]=redirect,["code_verifier"]=verifier,["resource"]=options.McpResource};
            using var exchange=await http.PostAsync("/connect/token",new FormUrlEncodedContent(exchangeForm));
            Assert.Equal(HttpStatusCode.OK,exchange.StatusCode);
            var token=await exchange.Content.ReadFromJsonAsync<JsonObject>();
            Assert.NotNull(token!["refresh_token"]);
            http.DefaultRequestHeaders.Authorization=new("Bearer",token["access_token"]!.GetValue<string>());
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            using var mcp=await http.PostAsJsonAsync("/mcp",new JsonObject{
                ["jsonrpc"]="2.0",["id"]=1,["method"]="initialize",["params"]=new JsonObject{
                    ["protocolVersion"]="2025-11-25",["capabilities"]=new JsonObject(),
                    ["clientInfo"]=new JsonObject{["name"]="personal-pilot-test",["version"]="1"}}});
            Assert.Equal(HttpStatusCode.OK,mcp.StatusCode);
            using var discovery=await http.PostAsJsonAsync("/mcp",new JsonObject{
                ["jsonrpc"]="2.0",["id"]=2,["method"]="tools/list",["params"]=new JsonObject()});
            Assert.Equal(HttpStatusCode.OK,discovery.StatusCode);
            var responseBody=await discovery.Content.ReadAsStringAsync();
            if(discovery.Content.Headers.ContentType?.MediaType=="text/event-stream")
                responseBody=responseBody.Split('\n').Single(line=>line.StartsWith("data:")).Substring(5).Trim();
            var tools=JsonNode.Parse(responseBody)!["result"]!["tools"]!.AsArray();
            Assert.Equal(ChatGptBridge.Contracts.BridgeProtocol.Tools.Order(),
                tools.Select(tool=>tool!["name"]!.GetValue<string>()).Order());
            await registry.UnlinkAsync(credential.DeviceId);
            using var revoked=await http.GetAsync("/mcp");
            Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
            http.DefaultRequestHeaders.Authorization=null;
            using var refresh=await http.PostAsync("/connect/token",new FormUrlEncodedContent(new Dictionary<string,string>{
                ["grant_type"]="refresh_token",["client_id"]=clientId,["refresh_token"]=token["refresh_token"]!.GetValue<string>()}));
            Assert.Equal(HttpStatusCode.BadRequest,refresh.StatusCode);
        });
    }

    [Theory]
    [InlineData("https://evil.example/client.json","https://chatgpt.com/connector_platform_oauth_redirect","files:read","https://bridge.example.com/mcp","S256")]
    [InlineData("https://chatgpt.com/oauth/client.json?x=1","https://chatgpt.com/connector_platform_oauth_redirect","files:read","https://bridge.example.com/mcp","S256")]
    [InlineData("https://chatgpt.com/oauth/client.json","https://chatgpt.com/connector/oauth/unpublished","files:read","https://bridge.example.com/mcp","S256")]
    [InlineData("https://chatgpt.com/oauth/client.json","https://chatgpt.com/connector_platform_oauth_redirect","openid","https://bridge.example.com/mcp","S256")]
    [InlineData("https://chatgpt.com/oauth/client.json","https://chatgpt.com/connector_platform_oauth_redirect","files:read","https://evil.example/mcp","S256")]
    [InlineData("https://chatgpt.com/oauth/client.json","https://chatgpt.com/connector_platform_oauth_redirect","files:read","https://bridge.example.com/mcp","plain")]
    public async Task Cimd_does_not_allow_unpublished_redirects_foreign_clients_resources_or_weak_pkce(string client,string redirect,string scope,string resource,string method)
    {
        await WithHost(async(http,_,_)=>{
            var form=AuthorizeForm(client,redirect,resource,new string('a',43));
            form["scope"]=scope;form["code_challenge_method"]=method;
            using var query=new FormUrlEncodedContent(form);
            using var response=await http.GetAsync("/connect/authorize?"+await query.ReadAsStringAsync());
            Assert.False(response.StatusCode==HttpStatusCode.OK);
            Assert.DoesNotContain("name=\"pair_code\"",await response.Content.ReadAsStringAsync());
        });
    }

    private static Dictionary<string,string> AuthorizeForm(string client,string redirect,string resource,string challenge)=>new(){
        ["client_id"]=client,["redirect_uri"]=redirect,["response_type"]="code",["state"]="personal-test-state",
        ["scope"]="files:read offline_access",["resource"]=resource,["code_challenge"]=challenge,["code_challenge_method"]="S256"};

    private sealed class MetadataTransport(Func<HttpRequestMessage,HttpResponseMessage>? responseFactory=null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            if(responseFactory is not null)return Task.FromResult(responseFactory(request));
            var client=request.RequestUri!.AbsoluteUri;
            var redirect=client=="https://chatgpt.com/oauth/client.json"?"https://chatgpt.com/connector_platform_oauth_redirect":"https://chatgpt.com/connector/oauth/test_callback";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{
                client_id=client,client_uri="https://chatgpt.com/",redirect_uris=new[]{redirect},
                token_endpoint_auth_method="private_key_jwt",token_endpoint_auth_methods_supported=new[]{"none","private_key_jwt"},
                grant_types=new[]{"authorization_code","refresh_token"},response_types=new[]{"code"},client_name="ChatGPT",
                logo_uri="https://persistent.oaistatic.com/sonic/misc/openai-logo.png",token_endpoint_auth_signing_alg="RS256",jwks_uri="https://chatgpt.com/oauth/jwks.json"})});
        }
    }

    private static async Task WithHost(Func<HttpClient,RouterOptions,SqliteRegistry,Task> test,Func<HttpRequestMessage,HttpResponseMessage>? responseFactory=null)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        var port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
        var options=new RouterOptions{BaseUrl=$"https://127.0.0.1:{port}",PublicBaseUrl="https://bridge.example.com"};
        var directory=Path.Combine(Path.GetTempPath(),"cgb-public-oauth-tests",Guid.NewGuid().ToString("N"));
        var registry=new SqliteRegistry(Path.Combine(directory,"routing.sqlite"));await registry.InitializeAsync();
        var secrets=CertificateFactory.Create(IPAddress.Loopback);
        using var root=X509Certificate2.CreateFromPem(secrets.RootCertificatePem);
        await using var app=await RouterHost.BuildAsync(options,secrets,directory,registry,services=>
            services.AddHttpClient("ChatGptCimd").ConfigurePrimaryHttpMessageHandler(()=>new MetadataTransport(responseFactory)));
        await app.StartAsync();
        using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,
            ServerCertificateCustomValidationCallback=(_,certificate,_,errors)=>{
                // The proxy verifies the backend IP while sending the public HTTP Host.
                if(certificate is null||!certificate.MatchesHostname(options.Origin.Host))return false;
                using var chain=new X509Chain();chain.ChainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);chain.ChainPolicy.RevocationMode=X509RevocationMode.NoCheck;
                return chain.Build(certificate);}}){BaseAddress=options.Origin,Timeout=TimeSpan.FromSeconds(10)};
        http.DefaultRequestHeaders.Host="bridge.example.com";
        try{await test(http,options,registry);}
        finally{await app.StopAsync();}
    }
}
