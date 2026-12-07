using System.Security.Claims;
using ChatGptBridge.LocalShared;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace ChatGptBridge.LocalRouter;

public static class LocalAuthorization
{
    public static LocalLink? ReadLink(ClaimsPrincipal principal)
    {
        if(principal.Identity?.IsAuthenticated!=true)return null;
        var employee=principal.GetClaim("cgb_employee");
        var device=principal.GetClaim("cgb_device");
        var generation=principal.GetClaim("cgb_generation");
        if(employee is null||device is null||!long.TryParse(generation,out var number)
            ||principal.GetClaim(Claims.Subject)!="local:"+employee)return null;
        return new(employee,device,number);
    }
    public static ClaimsPrincipal CreatePrincipal(LocalLink link,IEnumerable<string> scopes,IEnumerable<string> resources)
    {
        var identity=new ClaimsIdentity("ChatGptBridge.LocalPair",Claims.Name,Claims.Role);
        identity.AddClaim(new Claim(Claims.Subject,"local:"+link.EmployeeId));
        identity.AddClaim(new Claim("cgb_employee",link.EmployeeId).SetDestinations(Destinations.AccessToken));
        identity.AddClaim(new Claim("cgb_device",link.DeviceId).SetDestinations(Destinations.AccessToken));
        identity.AddClaim(new Claim("cgb_generation",link.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)).SetDestinations(Destinations.AccessToken));
        var principal=new ClaimsPrincipal(identity);principal.SetScopes(scopes);principal.SetResources(resources);return principal;
    }
    public static ClaimsPrincipal ForRouter(ClaimsPrincipal user)
    {
        var identity=new ClaimsIdentity("ChatGptBridge.ValidatedOAuth");
        identity.AddClaim(new Claim("sub",user.GetClaim(Claims.Subject)??""));
        identity.AddClaim(new Claim("scope",string.Join(" ",user.GetScopes())));
        return new(identity);
    }
}
