using System.Net;
using System.Text;
using ChatGptBridge.LocalShared;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace ChatGptBridge.LocalRouter;

public static class OAuthEndpoints
{
    private static readonly string[] AllowedScopes=["files:read","files:write","offline_access"];
    public static void Map(WebApplication app,RouterOptions options)
    {
        app.MapMethods("/connect/authorize",["GET","POST"],async Task<IResult> (HttpContext context,IAntiforgery csrf,SqliteRegistry registry)=>
        {
            var request=context.GetOpenIddictServerRequest()??throw new InvalidOperationException("OAuth request unavailable.");
            if(string.IsNullOrWhiteSpace(request.State)||request.State.Length>4096||
                (request.ResponseMode is not null&&request.ResponseMode!=ResponseModes.Query))
                return Error(Errors.InvalidRequest,"A bounded state and query response mode are required.");
            var scopes=request.GetScopes();
            if(!scopes.Contains("files:read")||scopes.Any(s=>!AllowedScopes.Contains(s,StringComparer.Ordinal)))
                return Error(Errors.InvalidScope,"files:read 범위를 포함한 승인된 권한만 요청할 수 있습니다.");
            if(request.CodeChallengeMethod!=CodeChallengeMethods.Sha256)
                return Error(Errors.InvalidRequest,"PKCE S256 is required.");
            var resources=request.GetResources();
            if(resources.IsDefaultOrEmpty||resources.Any(r=>!options.IsResourceAllowed(r)))
                return Error(Errors.InvalidTarget,"This OAuth resource is not configured for this Router.");
            // The request has passed OpenIddict's exact registered redirect validation.
            if(options.IsPublic&&request.RedirectUri is not null)
                context.Response.Headers["Content-Security-Policy"]=$"default-src 'none'; form-action 'self' {request.RedirectUri}; frame-ancestors 'none'; base-uri 'none'";
            if(HttpMethods.IsGet(context.Request.Method))
                return Form(context,csrf,null);

            try { await csrf.ValidateRequestAsync(context); }
            catch(AntiforgeryValidationException) { return Results.BadRequest("승인 화면을 다시 열어 주세요."); }
            var body=await context.Request.ReadFormAsync(context.RequestAborted);
            if(body["decision"]!="approve")return Error(Errors.AccessDenied,"PC connection was not approved.");
            var code=body["pair_code"].ToString();
            if(code.Length>64)return Results.BadRequest("연결 코드 형식을 확인하세요.");
            var link=await registry.RedeemPairCodeAsync(code);
            if(link is null)return Form(context,csrf,"코드가 만료되었거나 이미 사용되었습니다. PC 앱에서 새 코드를 발급하세요.");
            var principal=LocalAuthorization.CreatePrincipal(link,scopes,resources);
            return Results.SignIn(principal,properties:null,OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }).RequireRateLimiting("authorize");

        app.MapPost("/connect/token",async Task<IResult> (HttpContext context,SqliteRegistry registry)=>
        {
            var request=context.GetOpenIddictServerRequest()??throw new InvalidOperationException();
            if(!request.IsAuthorizationCodeGrantType()&&!request.IsRefreshTokenGrantType())
                return Error(Errors.UnsupportedGrantType,"Only authorization code and refresh token grants are supported.");
            var result=await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            var user=result.Principal;var link=user is null?null:LocalAuthorization.ReadLink(user);
            if(!result.Succeeded||user is null||link is null||!await registry.IsLinkCurrentAsync(link))
                return Error(Errors.InvalidGrant,"PC connection is no longer valid. Reconnect the app.");
            var granted=user.GetResources();
            if(granted.IsDefaultOrEmpty||granted.Any(r=>!options.IsResourceAllowed(r)))
                return Error(Errors.InvalidTarget,"Resource no longer allowed.");
            var requested=request.GetResources();
            if(requested.Any(r=>!granted.Contains(r,StringComparer.Ordinal)))
                return Error(Errors.InvalidTarget,"The requested resource differs from the original authorization.");
            // OpenIddict retains the validated authorization-code/refresh-token claims,
            // lifetime, client binding and PKCE state; do not mint a new unbound identity.
            return Results.SignIn(user,properties:null,OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }).RequireRateLimiting("token");
    }
    private static IResult Error(string error,string description)
    {
        var properties=new AuthenticationProperties(new Dictionary<string,string?> {
            [OpenIddictServerAspNetCoreConstants.Properties.Error]=error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription]=description
        });
        return Results.Forbid(properties,[OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }
    private static IResult Form(HttpContext context,IAntiforgery csrf,string? error)
    {
        var token=csrf.GetAndStoreTokens(context);
        var hidden=new StringBuilder();
        // POST requests are extracted from the form by OpenIddict. Preserve the exact
        // validated client/redirect/state/resource/challenge parameters, never an arbitrary return URL.
        var values=HttpMethods.IsGet(context.Request.Method)?context.Request.Query.AsEnumerable():context.Request.Form.AsEnumerable();
        foreach(var (key,items) in values)
        {
            if(key is "pair_code" or "decision" || key==token.FormFieldName)continue;
            foreach(var value in items)hidden.Append("<input type=\"hidden\" name=\"").Append(WebUtility.HtmlEncode(key))
                .Append("\" value=\"").Append(WebUtility.HtmlEncode(value)).Append("\">");
        }
        hidden.Append("<input type=\"hidden\" name=\"").Append(WebUtility.HtmlEncode(token.FormFieldName))
            .Append("\" value=\"").Append(WebUtility.HtmlEncode(token.RequestToken)).Append("\">");
        var html="""
<!doctype html><html lang="ko"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>ChatGptBridge PC 연결</title></head><body>
<main><h1>ChatGPT에 내 PC 연결</h1>
<p>Auth0 계정이나 비밀번호는 필요 없습니다. 본인 PC의 ChatGptBridge에서 ‘ChatGPT 연결코드’를 누르세요.</p>
<p>아래 승인으로 이 ChatGPT 연결이 해당 PC의 등록 프로젝트에 접근합니다.
수정은 PC 앱에서 별도로 허용한 프로젝트에만 가능합니다. 새 연결을 승인하면 이 PC의 이전 ChatGPT 연결은 무효화됩니다.</p>
<p><strong>코드를 채팅에 보내지 마세요. 다른 사람이 보내준 코드를 입력하지 마세요.</strong></p>
<p>%%ERROR%%</p>
<form method="post" action="/connect/authorize">%%HIDDEN%%
<label>PC 앱에 표시된 연결코드 <input name="pair_code" autocomplete="off" maxlength="64" required autofocus></label>
<p><button type="submit" name="decision" value="approve">이 PC 연결 승인</button>
<button type="submit" name="decision" value="deny" formnovalidate>취소</button></p>
</form></main></body></html>
""";
        return Results.Content(html.Replace("%%HIDDEN%%",hidden.ToString()).Replace("%%ERROR%%",WebUtility.HtmlEncode(error??"")), "text/html; charset=utf-8");
    }
}
