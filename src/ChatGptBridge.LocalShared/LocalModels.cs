using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatGptBridge.Client;

namespace ChatGptBridge.LocalShared;

public static class LocalVersion { public const string Value = "0.4.0"; }

public static class SecretValues
{
    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    public static bool IsSecret(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool IsId(string? value) => value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool EqualsHash(string value, string expectedHash)
    {
        if (expectedHash.Length != 64) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(value)), Encoding.ASCII.GetBytes(expectedHash));
    }
}

public static class RouterAddress
{
    public static Uri Validate(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.AbsolutePath != "/" || (uri.Port != 443 && uri.Port is < 1024 or > 65535))
            throw new ArgumentException("Router 주소는 HTTPS origin이어야 합니다.");
        return uri;
    }
    public static Uri ValidatePublic(string value)
    {
        var uri=Validate(value);var host=uri.IdnHost;
        if(uri.Port!=443||Uri.CheckHostName(host)!=UriHostNameType.Dns||!host.Contains('.')||host.EndsWith('.')
            ||new[]{".local",".localhost",".internal"}.Any(s=>host.EndsWith(s,StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("활성화 링크에는 공인 HTTPS 회사 도메인(443)이 필요합니다.");
        return new UriBuilder(uri){Host=host}.Uri;
    }
    public static Uri Endpoint(string origin, string path) => new(Validate(origin), path.TrimStart('/'));
}

public sealed record CompanyProfile(string RouterBaseUrl, string RootCertificatePem, string RootCertificateSha256)
{
    [JsonIgnore] public bool UsesSystemTrust=>RootCertificatePem.Length==0&&RootCertificateSha256.Length==0;
    public void Validate()
    {
        RouterAddress.Validate(RouterBaseUrl);
        if(UsesSystemTrust){RouterAddress.ValidatePublic(RouterBaseUrl);return;}
        if (RootCertificatePem.Length > 16384 || !RootCertificatePem.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            || !SecretValues.IsSecret(RootCertificateSha256)) throw new ArgumentException("회사 인증서 정보를 확인하세요.");
    }
}
public sealed record EnrollmentFile(int Version, CompanyProfile Profile, string Invitation, DateTimeOffset ExpiresAt, string EmployeeId)
{
    public void Validate()
    {
        if (Version != 1 || !SecretValues.IsSecret(Invitation) || ExpiresAt <= DateTimeOffset.UtcNow
            ||!ActivationLink.IsEmployeeId(EmployeeId))
            throw new ArgumentException("등록파일의 형식 또는 유효기간을 확인하세요. 관리자에게 새 파일을 받으세요.");
        Profile.Validate();
    }
}
public sealed record LocalDeviceCredential(string DeviceId, string DeviceSecret);
public sealed record EnrollmentRequest(string Invitation, string DeviceId, string DeviceSecret, string DeviceName);
public sealed record EnrollmentResponse(string DeviceId, string EmployeeId);
public sealed record PairCodeResponse(string Code, DateTimeOffset ExpiresAt);
public sealed record LocalLink(string EmployeeId, string DeviceId, long Generation);
public sealed record LocalState
{
    public CompanyProfile? Profile { get; init; }
    public LocalDeviceCredential? Credential { get; init; }
    public EnrollmentFile? PendingEnrollment { get; init; }
    public bool Enrolled { get; init; }
    public string? EnrollmentInvitationHash { get; init; }
    public ClientSettings Catalog { get; init; } = new() { Projects = [] };
    public LocalState BeginEnrollment(EnrollmentFile registration)
    {
        registration.Validate();
        if(Enrolled&&Profile==registration.Profile&&EnrollmentInvitationHash==SecretValues.Hash(registration.Invitation))return this;
        var samePending=PendingEnrollment?.Invitation==registration.Invitation&&Profile==registration.Profile&&Credential is not null;
        return this with{
            Profile=registration.Profile,PendingEnrollment=registration,Enrolled=false,EnrollmentInvitationHash=null,
            Credential=samePending?Credential:new(Guid.NewGuid().ToString("N"),SecretValues.NewSecret()),
            Catalog=samePending?Catalog:Catalog.ForNewEnrollment()
        };
    }
}
public static class LocalJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { MaxDepth = 32, WriteIndented = true };
}
