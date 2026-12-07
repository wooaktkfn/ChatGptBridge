using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using ChatGptBridge.LocalRouter;
using ChatGptBridge.LocalShared;
using Xunit;

public sealed class OAuthHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Configured_resource_reaches_approval_form_and_unconfigured_resource_is_rejected(bool tunnelResource)
    {
        await WithHost(async (http, options, _, _) =>
        {
            async Task<HttpResponseMessage> Authorize(string resource)
            {
                using var query = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = options.ClientId, ["redirect_uri"] = options.RedirectUris.Single(),
                    ["response_type"] = "code", ["state"] = "bounded-test-state", ["scope"] = "files:read",
                    ["code_challenge"] = new string('a', 43), ["code_challenge_method"] = "S256", ["resource"] = resource
                });
                return await http.GetAsync(options.BaseUrl + "/connect/authorize?" + await query.ReadAsStringAsync());
            }
            using var accepted = await Authorize(tunnelResource ? options.TunnelResource : options.McpResource);
            Assert.True(accepted.StatusCode == HttpStatusCode.OK,
                accepted.StatusCode == HttpStatusCode.OK ? "" : await accepted.Content.ReadAsStringAsync());
            var hasPairInput = (await accepted.Content.ReadAsStringAsync()).Contains("name=\"pair_code\"");
            Assert.True(hasPairInput, "Approval form is required; token-bearing HTML is omitted from diagnostics.");
            // Chromium applies form-action to the OAuth redirect after the local POST.
            // The callback must be allowed without allowing arbitrary external destinations.
            var formTargets = accepted.Headers.GetValues("Content-Security-Policy").Single()
                .Split(';').Select(part => part.Trim()).Single(part => part.StartsWith("form-action "))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            Assert.Equal(new[] { "'self'" }.Concat(options.RedirectUris), formTargets);
            using var rejected = await Authorize("https://foreign.example/mcp");
            Assert.True(rejected.StatusCode == HttpStatusCode.BadRequest || rejected.StatusCode == HttpStatusCode.Redirect);
            var rejectedHasPairInput = (await rejected.Content.ReadAsStringAsync()).Contains("name=\"pair_code\"");
            Assert.False(rejectedHasPairInput);
            Assert.DoesNotContain("foreign.example", rejected.Headers.GetValues("Content-Security-Policy").Single());
        });
    }

    [Fact]
    public async Task Discovery_does_not_advertise_unsupported_oidc_scopes()
    {
        await WithHost(async (http, options, _, _) =>
        {
            var metadata = await http.GetFromJsonAsync<JsonObject>(options.BaseUrl + "/.well-known/oauth-authorization-server");
            var scopes = metadata!["scopes_supported"]!.AsArray().Select(n => n!.GetValue<string>());
            Assert.DoesNotContain("openid", scopes);
            Assert.Contains("files:read", scopes);
            Assert.Contains("offline_access", scopes);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pair_approval_exchanges_pkce_code_and_discovers_authenticated_mcp_tools(bool tunnelResource)
    {
        await WithHost(async (http, options, registry, secrets) =>
        {
            var credential = new LocalDeviceCredential(Guid.NewGuid().ToString("N"), SecretValues.NewSecret());
            var invitation = await registry.CreateInvitationAsync("oauth-test", DateTimeOffset.UtcNow.AddHours(1));
            await registry.AcceptInvitationAsync(new(invitation, credential.DeviceId, credential.DeviceSecret, "Test PC"));
            var pair = await registry.CreatePairCodeAsync(credential.DeviceId, credential.DeviceSecret);
            var verifier = new string('v', 64);
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var form = new Dictionary<string, string>
            {
                ["client_id"] = options.ClientId, ["redirect_uri"] = options.RedirectUris.Single(),
                ["response_type"] = "code", ["state"] = "bounded-test-state", ["scope"] = "files:read files:write offline_access",
                ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["resource"] = tunnelResource ? options.TunnelResource : options.McpResource
            };
            using var query = new FormUrlEncodedContent(form);
            using var approval = await http.GetAsync(options.BaseUrl + "/connect/authorize?" + await query.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
            var html = await approval.Content.ReadAsStringAsync();
            foreach (Match field in Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">"))
                form[WebUtility.HtmlDecode(field.Groups[1].Value)] = WebUtility.HtmlDecode(field.Groups[2].Value);
            form["pair_code"] = pair.Code; form["decision"] = "approve";
            using var approved = await http.PostAsync(options.BaseUrl + "/connect/authorize", new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
            var response = approved.Headers.Location!.Query.TrimStart('?').Split('&')
                .Select(item => item.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            Assert.True(response.GetValueOrDefault("iss") == options.Issuer);
            Assert.True(response.GetValueOrDefault("state") == form["state"]);
            using var exchange = await http.PostAsync(options.BaseUrl + "/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = options.ClientId, ["client_secret"] = secrets.ClientSecret,
                ["code"] = response["code"], ["redirect_uri"] = options.RedirectUris.Single(), ["code_verifier"] = verifier,
                ["resource"] = form["resource"]
            }));
            Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
            var token = await exchange.Content.ReadFromJsonAsync<JsonObject>();
            Assert.True(token!["refresh_token"] is not null);
            http.DefaultRequestHeaders.Authorization = new("Bearer", token["access_token"]!.GetValue<string>());
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            async Task<JsonObject> Rpc(string method, JsonObject parameters)
            {
                using var result = await http.PostAsJsonAsync(options.McpResource, new JsonObject
                    { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters });
                Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                var body = await result.Content.ReadAsStringAsync();
                var data = result.Content.Headers.ContentType?.MediaType == "text/event-stream"
                    ? body.Split('\n').First(line => line.StartsWith("data: "))[6..] : body;
                var message = JsonNode.Parse(data)!.AsObject();
                Assert.True(message["error"] is null);
                return message["result"]!.AsObject();
            }
            await Rpc("initialize", new()
            {
                ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "local-regression", ["version"] = "1" }
            });
            http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
            var discovered = (await Rpc("tools/list", new()))["tools"]!.AsArray();
            var tools = discovered.Select(n => n!["name"]!.GetValue<string>()).Order().ToArray();
            Assert.Equal(new[] { "compare_artifacts", "create_file", "find_files", "get_file_info", "get_operation_status", "inspect_package", "inspect_pe", "inspect_revit_addins", "list_files", "list_projects", "project_info", "read_file", "read_file_range", "replace_text", "search_text", "write_file" }, tools);
            foreach(var name in new[]{"read_file_range","find_files","search_text"})
            {
                var schema=discovered.Single(n=>n!["name"]!.GetValue<string>()==name)!["inputSchema"]!;
                Assert.Contains(schema["required"]!.AsArray(),p=>p!.GetValue<string>()=="workspace_id");
                Assert.True(schema["properties"]!.AsObject().ContainsKey("cursor"));
            }
        });
    }

    private static async Task WithHost(Func<HttpClient, RouterOptions, SqliteRegistry, RouterSecrets, Task> test)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var options = new RouterOptions
        {
            BaseUrl = $"https://127.0.0.1:{number}",
            TunnelResource = "https://api.openai.com/v1/mcp/tunnel_0123456789abcdef0123456789abcdef",
            RedirectUris = ["https://chatgpt.com/connector_platform_oauth_redirect"]
        };
        var directory = Path.Combine(Path.GetTempPath(), "chatgptbridge-local-oauth-tests", Guid.NewGuid().ToString("N"));
        var secrets = CertificateFactory.Create(IPAddress.Loopback);
        using var root = X509Certificate2.CreateFromPem(secrets.RootCertificatePem);
        var registry = new SqliteRegistry(Path.Combine(directory, "routing.sqlite"));
        await registry.InitializeAsync();
        using var stopping = new CancellationTokenSource();
        var server = RouterHost.RunAsync(options, secrets, directory, registry, stopping.Token);
        using var http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(certificate);
            }
        }) { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            var ready = false;
            for (var attempt = 0; attempt < 100 && !ready; attempt++)
            {
                if (server.IsCompleted) await server;
                try { using var health = await http.GetAsync(options.BaseUrl + "/health/ready"); ready = health.IsSuccessStatusCode; }
                catch (HttpRequestException) { }
                if (!ready) await Task.Delay(50);
            }
            Assert.True(ready, "Isolated Router did not become ready.");
            await test(http, options, registry, secrets);
        }
        finally { await stopping.CancelAsync(); await server; }
    }
}
