using System.Net;
using System.Text.Json;
using ChatGptBridge.LocalShared;

namespace ChatGptBridge.LocalRouter;

public sealed record RouterOptions
{
    public string BaseUrl { get; init; } = "";
    public string PublicBaseUrl { get; init; } = "";
    public string TunnelId { get; init; } = "";
    public string TunnelResource { get; init; } = "";
    public string ClientId { get; init; } = "chatgptbridge-local";
    public string[] RedirectUris { get; init; } = [];
    public bool IsPublic => !string.IsNullOrEmpty(PublicBaseUrl);
    public string McpResource => PublicOrigin.GetLeftPart(UriPartial.Authority) + "/mcp";
    public Uri Origin => RouterAddress.Validate(BaseUrl);
    public Uri PublicOrigin => IsPublic ? ValidatePublicOrigin(PublicBaseUrl) : Origin;
    public string Issuer => PublicOrigin.GetLeftPart(UriPartial.Authority) + "/";
    public bool IsResourceAllowed(string resource) => resource == McpResource || (!IsPublic && !string.IsNullOrEmpty(TunnelResource) && resource == TunnelResource);
    public void Validate()
    {
        var origin=Origin;
        if(origin.Port<1024||!IPAddress.TryParse(origin.Host,out var ip) || ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork
            ||!(PrivateV4(ip)||(IsPublic&&IPAddress.IsLoopback(ip)))) throw new ArgumentException("Router는 이 PC의 사설 IPv4 주소로 설정하세요.");
        if(IsPublic)
        {
            _=PublicOrigin;
            if(TunnelId.Length!=0||TunnelResource.Length!=0)
                throw new ArgumentException("Public HTTPS and Secure MCP Tunnel require separate Router configurations.");
        }
        if(!IsPublic &&
            !System.Text.RegularExpressions.Regex.IsMatch(TunnelId, "^tunnel_[a-f0-9]{32}$"))
            throw new ArgumentException("별도 LocalPilot tunnel ID를 확인하세요.");
        if(!IsPublic &&
            (!Uri.TryCreate(TunnelResource,UriKind.Absolute,out var external)||external.Scheme!="https"
            ||external.UserInfo.Length!=0||external.Query.Length!=0||external.Fragment.Length!=0
            ||!external.AbsolutePath.EndsWith("/v1/mcp/"+TunnelId,StringComparison.Ordinal)))
            throw new ArgumentException("실제 Tunnel MCP resource URL을 확인하세요.");
        foreach(var redirect in RedirectUris)ValidateCallback(redirect);
    }
    public static Uri ValidatePublicOrigin(string value)
        =>RouterAddress.ValidatePublic(value);
    private static bool PrivateV4(IPAddress ip)
    {var b=ip.GetAddressBytes();return b[0]==10||(b[0]==172&&b[1]>=16&&b[1]<=31)||(b[0]==192&&b[1]==168);}
    public static void ValidateCallback(string value)
    {
        if(!Uri.TryCreate(value,UriKind.Absolute,out var u)||u.Scheme!="https"||u.Host!="chatgpt.com"
            ||!u.IsDefaultPort||u.UserInfo.Length!=0||u.Query.Length!=0||u.Fragment.Length!=0||value.Contains('*')
            ||!(u.AbsolutePath.StartsWith("/connector/oauth/",StringComparison.Ordinal)&&u.AbsolutePath.Length>"/connector/oauth/".Length
                ||u.AbsolutePath=="/connector_platform_oauth_redirect"))
            throw new ArgumentException("ChatGPT 앱 관리 화면의 정확한 HTTPS callback URL을 등록하세요. 와일드카드는 금지합니다.");
    }
    public static RouterOptions Load(string directory)
    {
        var value=JsonSerializer.Deserialize<RouterOptions>(File.ReadAllText(Path.Combine(directory,"router.json")),LocalJson.Options)
            ??throw new InvalidDataException("Router configuration missing.");
        value.Validate();return value;
    }
    public void Save(string directory)
    {
        Validate();
        var path=Path.Combine(directory,"router.json");
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(this,LocalJson.Options));
        File.Move(temp,path,true);
    }
}
public sealed record RouterSecrets(string TlsPkcs12,string SigningPkcs12,string EncryptionPkcs12,string RootCertificatePem,string ClientSecret);
