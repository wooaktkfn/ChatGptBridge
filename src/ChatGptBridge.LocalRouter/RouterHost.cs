using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.RateLimiting;
using ChatGptBridge.Contracts;
using ChatGptBridge.Gateway;
using ChatGptBridge.LocalShared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace ChatGptBridge.LocalRouter;

public static class RouterHost
{
    public static async Task RunAsync(RouterOptions options,RouterSecrets secrets,string directory,SqliteRegistry registry,CancellationToken cancellationToken=default)
    {
        await using var app=await BuildAsync(options,secrets,directory,registry);
        Console.WriteLine("ChatGptBridge Local Router ready: "+options.BaseUrl+" (Ctrl+C to stop).");
        await app.RunAsync(cancellationToken);
    }
    public static async Task<WebApplication> BuildAsync(RouterOptions options,RouterSecrets secrets,string directory,SqliteRegistry registry,Action<IServiceCollection>? configureServices=null)
    {
        var tls=CertificateFactory.LoadTlsPrivate(secrets.TlsPkcs12);
        var signing=CertificateFactory.LoadPrivate(secrets.SigningPkcs12);
        var encryption=CertificateFactory.LoadPrivate(secrets.EncryptionPkcs12);
        if(tls.NotAfter.ToUniversalTime()<=DateTime.UtcNow||signing.NotAfter.ToUniversalTime()<=DateTime.UtcNow)
            throw new InvalidOperationException("Pilot certificates expired. Do not bypass certificate validation.");
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions { Args=[],ContentRootPath=directory });
        // No HTTP logging providers: OAuth query strings, bearer tokens and file bodies must not enter logs.
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Limits.MaxRequestBodySize=BridgeProtocol.MaxMessageBytes;
            k.Limits.MaxRequestHeadersTotalSize=32*1024;
            k.Listen(IPAddress.Parse(options.Origin.Host),options.Origin.Port,listen=>listen.UseHttps(tls));
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<IRegistry>(registry);
        builder.Services.AddSingleton<GatewayRouter>();
        builder.Services.AddHttpContextAccessor();
        if(options.IsPublic)
        {
            builder.Services.AddSingleton<ChatGptClientMetadata>();
            builder.Services.AddHttpClient(ChatGptClientMetadata.HttpClientName,client=>client.Timeout=TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler{AllowAutoRedirect=false,MaxResponseHeadersLength=16});
        }
        builder.Services.AddDbContext<OAuthDatabase>(db=>{
            db.UseSqlite("Data Source="+Path.Combine(directory,"oauth.sqlite"));
            db.UseOpenIddict();
        });
        builder.Services.AddOpenIddict()
            .AddCore(core=>core.UseEntityFrameworkCore().UseDbContext<OAuthDatabase>())
            .AddServer(server=>{
                server.SetIssuer(options.Issuer);
                server.SetAuthorizationEndpointUris("/connect/authorize")
                    .SetTokenEndpointUris("/connect/token")
                    .SetRevocationEndpointUris("/connect/revoke");
                server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
                server.RegisterScopes("files:read","files:write",Scopes.OfflineAccess);
                // PC pairing uses OAuth scopes, not an OIDC identity/login service.
                server.Configure(o=>o.Scopes.Remove(Scopes.OpenId));
                var resources=new[]{options.McpResource,options.TunnelResource}.Where(r=>r.Length!=0).ToArray();
                server.RegisterResources(resources);
                if(options.IsPublic)
                {
                    server.AddEventHandler<OpenIddictServerEvents.ProcessAuthenticationContext>(handler=>handler
                        .SetOrder(OpenIddictServerHandlers.ValidateClientId.Descriptor.Order-100)
                        .UseScopedHandler<ChatGptClientMetadata.AuthenticationHandler>());
                    server.Configure(o=>{
                        o.ClientAuthenticationMethods.Clear();
                        o.ClientAuthenticationMethods.UnionWith([ClientAuthenticationMethods.None,ClientAuthenticationMethods.ClientSecretPost,ClientAuthenticationMethods.ClientSecretBasic]);
                    });
                    server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler=>handler
                    .SetOrder(OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order+100)
                    .UseInlineHandler(context=>{
                        context.Metadata["client_id_metadata_document_supported"]=true;
                        return ValueTask.CompletedTask;
                    }));
                }
                server.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2));
                server.SetAccessTokenLifetime(TimeSpan.FromMinutes(10));
                server.SetRefreshTokenLifetime(TimeSpan.FromDays(7));
                server.AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
                server.UseReferenceAccessTokens().UseReferenceRefreshTokens();
                server.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough();
            })
            .AddValidation(validation=>{
                validation.UseLocalServer();
                validation.AddAudiences(new[]{options.McpResource,options.TunnelResource}.Where(r=>r.Length!=0).ToArray());
                validation.EnableTokenEntryValidation();
                validation.UseAspNetCore();
            });
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddAuthorization();
        var dataProtection=builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory,"dataprotection")))
            .SetApplicationName("ChatGptBridge.LocalRouter");
        if(OperatingSystem.IsWindows())dataProtection.ProtectKeysWithDpapi();
        builder.Services.AddAntiforgery(a=>{
            a.FormFieldName="cgb_csrf";
            a.Cookie.Name="__Host-ChatGptBridgeLocal-CSRF";a.Cookie.SecurePolicy=CookieSecurePolicy.Always;
            a.Cookie.SameSite=SameSiteMode.Strict;a.Cookie.HttpOnly=true;a.Cookie.Path="/";
        });
        builder.Services.AddRateLimiter(l=>{
            l.RejectionStatusCode=429;
            l.AddFixedWindowLimiter("authorize",o=>{o.PermitLimit=60;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            l.AddFixedWindowLimiter("token",o=>{o.PermitLimit=240;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            l.AddFixedWindowLimiter("enroll",o=>{o.PermitLimit=30;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            l.GlobalLimiter=PartitionedRateLimiter.Create<HttpContext,string>(c=>
                RateLimitPartition.GetFixedWindowLimiter("pilot",_=>new FixedWindowRateLimiterOptions
                { PermitLimit=1200,Window=TimeSpan.FromMinutes(1),QueueLimit=0 }));
        });
        builder.Services.AddMcpServer(o=>o.ServerInstructions=BridgeProtocol.Instructions)
            .WithHttpTransport(o=>o.SessionMode=HttpServerSessionMode.Stateless).WithTools<McpTools>();
        configureServices?.Invoke(builder.Services);
        var app=builder.Build();
        app.Lifetime.ApplicationStopped.Register(()=>{tls.Dispose();signing.Dispose();encryption.Dispose();});
        using(var scope=app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<OAuthDatabase>().Database.EnsureCreatedAsync();
            await ConfigureClientAsync(scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>(),options,secrets);
        }
        app.Use(async (context,next)=>{
            context.Response.Headers.CacheControl="no-store";
            context.Response.Headers["X-Content-Type-Options"]="nosniff";
            context.Response.Headers["Referrer-Policy"]="no-referrer";
            // Chromium also checks the redirect after the approval POST against form-action.
            // Use only configured callbacks; OpenIddict still requires an exact redirect URI match.
            context.Response.Headers["Content-Security-Policy"]=$"default-src 'none'; form-action 'self' {string.Join(' ',options.RedirectUris)}; frame-ancestors 'none'; base-uri 'none'";
            if(!context.Request.IsHttps||
                !string.Equals(context.Request.Host.Value,options.PublicOrigin.Authority,StringComparison.OrdinalIgnoreCase))
            {context.Response.StatusCode=400;return;}
            try {await next(context);}
            catch(Exception) when(!context.Response.HasStarted)
            {context.Response.StatusCode=500;await context.Response.WriteAsync("LOCAL_ROUTER_ERROR");}
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        // A fixed company app never receives an unauthenticated "pick a PC" tool.
        app.Use(async (context,next)=>{
            if(context.Request.Path=="/mcp")
            {
                var link=LocalAuthorization.ReadLink(context.User);
                if(context.User.Identity?.IsAuthenticated!=true||link is null||!await registry.IsLinkCurrentAsync(link))
                {
                    context.Response.StatusCode=401;
                    context.Response.Headers.WWWAuthenticate=$"Bearer resource_metadata=\"{options.PublicOrigin.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource/mcp\", scope=\"files:read files:write\"";
                    return;
                }
            }
            await next(context);
        });
        app.UseAuthorization();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval=TimeSpan.FromSeconds(15) });
        app.MapGet("/health/ready",async ()=>{
            await registry.GetEmployeeAsync("__health__");
            return Results.Json(new {status="ready",version=LocalVersion.Value,oauthConfigured=options.IsPublic||options.RedirectUris.Length>0});
        });
        object Metadata()=>new {
            resource=options.McpResource,authorization_servers=new[]{options.Issuer},
            scopes_supported=new[]{"files:read","files:write"},bearer_methods_supported=new[]{"header"}
        };
        app.MapGet("/.well-known/oauth-protected-resource/mcp",()=>Results.Json(Metadata()));
        app.MapGet("/.well-known/oauth-protected-resource",()=>Results.Json(Metadata()));
        OAuthEndpoints.Map(app,options);
        ActivationEndpoints.Map(app,options);
        app.MapPost("/api/local/enroll",async Task<IResult> (EnrollmentRequest request)=>{
            try {return Results.Json(await registry.AcceptInvitationAsync(request));}
            catch(Exception e) when(e is ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Results.Unauthorized();}
        }).RequireRateLimiting("enroll");
        app.MapPost("/api/local/pair",async Task<IResult> (HttpContext c)=>{
            var auth=DeviceAuth(c);
            if(auth is null)return Results.Unauthorized();
            try{return Results.Json(await registry.CreatePairCodeAsync(auth.DeviceId,auth.DeviceSecret));}
            catch(UnauthorizedAccessException){return Results.Unauthorized();}
        }).RequireRateLimiting("authorize");
        app.MapPost("/api/local/unlink",async Task<IResult> (HttpContext c)=>{
            var auth=DeviceAuth(c);
            if(auth is null||await registry.AuthenticateDeviceAsync(auth.DeviceId,auth.DeviceSecret) is null)return Results.Unauthorized();
            await registry.UnlinkAsync(auth.DeviceId);
            return Results.NoContent();
        });
        app.Map("/agent",(HttpContext c,GatewayRouter router)=>HandleAgentAsync(c,registry,router));
        app.MapMcp("/mcp").RequireAuthorization();
        return app;
    }
    private static async Task ConfigureClientAsync(IOpenIddictApplicationManager manager,RouterOptions config,RouterSecrets secrets)
    {
        if(config.RedirectUris.Length==0)return;
        var descriptor=new OpenIddictApplicationDescriptor {
            ClientId=config.ClientId,ClientSecret=secrets.ClientSecret,
            ClientType=ClientTypes.Confidential,ConsentType=ConsentTypes.Explicit,DisplayName="ChatGptBridge LocalPilot"
        };
        foreach(var uri in config.RedirectUris)descriptor.RedirectUris.Add(new Uri(uri));
        descriptor.Permissions.UnionWith([
            Permissions.Endpoints.Authorization,Permissions.Endpoints.Token,Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode,Permissions.GrantTypes.RefreshToken,
            Permissions.Prefixes.Resource+config.McpResource,Permissions.Prefixes.Resource+config.TunnelResource,
            Permissions.ResponseTypes.Code,Permissions.Prefixes.Scope+"files:read",Permissions.Prefixes.Scope+"files:write"
        ]);
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
        var current=await manager.FindByClientIdAsync(config.ClientId);
        if(current is null)await manager.CreateAsync(descriptor);else await manager.UpdateAsync(current,descriptor);
    }
    private static LocalDeviceCredential? DeviceAuth(HttpContext context)
    {
        var id=context.Request.Headers["X-ChatGptBridge-Device"].ToString();
        var header=context.Request.Headers.Authorization.ToString();
        if(!SecretValues.IsId(id)||!header.StartsWith("Bearer ",StringComparison.Ordinal))return null;
        var secret=header[7..];return SecretValues.IsSecret(secret)?new(id,secret):null;
    }
    private static async Task HandleAgentAsync(HttpContext context,SqliteRegistry registry,GatewayRouter router)
    {
        var credential=DeviceAuth(context);
        if(!context.WebSockets.IsWebSocketRequest||credential is null||
            await registry.AuthenticateDeviceAsync(credential.DeviceId,credential.DeviceSecret) is null)
        {context.Response.StatusCode=401;return;}
        using var socket=new AgentSocket(await context.WebSockets.AcceptWebSocketAsync());
        long lease=0;
        try
        {
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var message=await socket.ReceiveAsync(deadline.Token);
                if(message?.Kind!="hello"||message.Payload?.Deserialize<AgentHello>(BridgeJson.Options) is not{} hello)
                    throw new IOException("Agent hello required.");
                var device=await registry.GetDeviceAsync(credential.DeviceId);
                if(device is null||(await registry.GetEmployeeAsync(device.EmployeeId))?.ActiveDeviceId!=device.DeviceId)
                    throw new UnauthorizedAccessException();
                lease=await router.ConnectAsync(credential.DeviceId,hello,socket);
                await socket.SendAsync(new("hello_ack"),deadline.Token);
            }
            while(!context.RequestAborted.IsCancellationRequested)
            {
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var message=await socket.ReceiveAsync(idle.Token);if(message is null)break;
                var device=await registry.AuthenticateDeviceAsync(credential.DeviceId,credential.DeviceSecret);
                if(device is null||(await registry.GetEmployeeAsync(device.EmployeeId))?.ActiveDeviceId!=device.DeviceId)break;
                if(message.Kind=="heartbeat")await socket.SendAsync(new("heartbeat_ack"),idle.Token);
                else if(message.Kind=="response")socket.Reply(message);
                else throw new IOException("Unsupported agent envelope.");
            }
        }
        catch(Exception e) when(e is IOException or OperationCanceledException or WebSocketException or JsonException or UnauthorizedAccessException) { }
        finally {router.Disconnect(credential.DeviceId,lease);socket.Close();}
    }
}
