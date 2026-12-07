using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace ChatGptBridge.LocalRouter;

/// <summary>Only ChatGPT's published HTTPS identity is accepted; an employee never supplies a client secret.</summary>
public sealed class ChatGptClientMetadata(IHttpClientFactory clients,RouterOptions options) : IDisposable
{
    public const string HttpClientName="ChatGptCimd";
    private static readonly Regex ClientUrl=new("^https://chatgpt\\.com/oauth/(?:(?<callback>[-_A-Za-z0-9]{1,128})/)?client\\.json$",RegexOptions.CultureInvariant);
    private readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=256});
    // ponytail: one registration lock prevents duplicate SQLite clients; split by client if traffic warrants it.
    private readonly SemaphoreSlim registrations=new(1,1);

    public async Task EnsureAsync(string clientId,IOpenIddictApplicationManager manager,CancellationToken cancellationToken)
    {
        var match=ClientUrl.Match(clientId);
        if(!match.Success)throw new InvalidDataException("Unsupported client metadata URL.");
        await registrations.WaitAsync(cancellationToken);
        try
        {
            if(!cache.TryGetValue(clientId,out OpenIddictApplicationDescriptor? descriptor))
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var fetchToken=deadline.Token;
                using var client=clients.CreateClient(HttpClientName);
                using var response=await client.GetAsync(clientId,HttpCompletionOption.ResponseHeadersRead,fetchToken);
                if(response.StatusCode!=System.Net.HttpStatusCode.OK||response.Content.Headers.ContentLength>32*1024)
                    throw new InvalidDataException("Client metadata unavailable.");
                await using var stream=await response.Content.ReadAsStreamAsync(fetchToken);
                using var buffer=new MemoryStream();
                var bytes=new byte[4096];
                while(true)
                {
                    var count=await stream.ReadAsync(bytes,fetchToken);if(count==0)break;
                    if(buffer.Length+count>32*1024)throw new InvalidDataException("Client metadata too large.");
                    buffer.Write(bytes,0,count);
                }
                using var document=JsonDocument.Parse(buffer.ToArray(),new JsonDocumentOptions{MaxDepth=16});
                var root=document.RootElement;
                if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=root.EnumerateObject().Count()
                    ||String(root,"client_id")!=clientId||!Values(root,"grant_types").Contains("authorization_code")
                    ||!Values(root,"response_types").Contains("code"))
                    throw new InvalidDataException("Invalid client metadata identity or flow.");
                var methods=root.TryGetProperty("token_endpoint_auth_methods_supported",out _)
                    ?Values(root,"token_endpoint_auth_methods_supported"):[String(root,"token_endpoint_auth_method")??"none"];
                if(!methods.Contains("none"))throw new InvalidDataException("Public PKCE token exchange is required.");
                var expected=match.Groups["callback"].Success
                    ?"https://chatgpt.com/connector/oauth/"+match.Groups["callback"].Value
                    :"https://chatgpt.com/connector_platform_oauth_redirect";
                var redirects=Values(root,"redirect_uris");
                if(redirects.Length==0||redirects.Length>8||redirects.Any(uri=>uri!=expected))
                    throw new InvalidDataException("Unexpected client redirect.");
                descriptor=new OpenIddictApplicationDescriptor{
                    ClientId=clientId,ClientType=ClientTypes.Public,ConsentType=ConsentTypes.Explicit,DisplayName="ChatGPT personal ChatGptBridge connection"};
                foreach(var uri in redirects)descriptor.RedirectUris.Add(new Uri(uri));
                descriptor.Permissions.UnionWith([
                    Permissions.Endpoints.Authorization,Permissions.Endpoints.Token,Permissions.Endpoints.Revocation,
                    Permissions.GrantTypes.AuthorizationCode,Permissions.GrantTypes.RefreshToken,
                    Permissions.Prefixes.Resource+options.McpResource,Permissions.ResponseTypes.Code,
                    Permissions.Prefixes.Scope+"files:read",Permissions.Prefixes.Scope+"files:write"]);
                descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
                cache.Set(clientId,descriptor,new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5)});
            }
            var current=await manager.FindByClientIdAsync(clientId,cancellationToken);
            if(current is null)await manager.CreateAsync(descriptor!,cancellationToken);
            else await manager.UpdateAsync(current,descriptor!,cancellationToken);
        }
        finally{registrations.Release();}
    }
    private static string? String(JsonElement root,string name)=>root.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    private static string[] Values(JsonElement root,string name)
    {
        if(!root.TryGetProperty(name,out var value)||value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>32)
            throw new InvalidDataException("Invalid client metadata array.");
        return value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String?item.GetString()!:throw new InvalidDataException("Invalid client metadata value.")).ToArray();
    }
    public void Dispose(){cache.Dispose();registrations.Dispose();}

    public sealed class AuthenticationHandler(ChatGptClientMetadata metadata,IOpenIddictApplicationManager manager,RouterOptions options)
        : IOpenIddictServerHandler<OpenIddictServerEvents.ProcessAuthenticationContext>
    {
        public async ValueTask HandleAsync(OpenIddictServerEvents.ProcessAuthenticationContext context)
        {
            var clientId=context.ClientId;
            if(!options.IsPublic||string.IsNullOrEmpty(clientId)||clientId==options.ClientId)return;
            try{await metadata.EnsureAsync(clientId,manager,context.CancellationToken);}
            catch(Exception error) when(error is InvalidDataException or JsonException or HttpRequestException or OperationCanceledException or ArgumentException)
            {context.Reject(Errors.InvalidClient,"ChatGPT client metadata could not be validated.");}
        }
    }
}
