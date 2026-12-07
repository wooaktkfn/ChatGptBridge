using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ChatGptBridge.LocalRouter;

public static class CertificateFactory
{
    public static RouterSecrets Create(IPAddress ip)
    {
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMinutes(-5);var expires=now.AddDays(90);
        using var caKey=RSA.Create(3072);
        var caReq=new CertificateRequest("CN=ChatGptBridge LocalPilot CA",caKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,true,0,true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey,false));
        using var ca=caReq.CreateSelfSigned(now,expires);
        using var tlsKey=RSA.Create(3072);
        var tlsReq=new CertificateRequest("CN=ChatGptBridge LocalPilot Router",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        tlsReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        tlsReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyEncipherment,true));
        tlsReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") },true));
        var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(ip);tlsReq.CertificateExtensions.Add(san.Build());
        using var leaf=tlsReq.Create(ca,now,expires,RandomNumberGenerator.GetBytes(16));
        using var tls=leaf.CopyWithPrivateKey(tlsKey);
        return new(Convert.ToBase64String(tls.Export(X509ContentType.Pkcs12)),
            NewOauthCertificate("ChatGptBridge Local OAuth Signing",true,now,expires),
            NewOauthCertificate("ChatGptBridge Local OAuth Encryption",false,now,expires),
            ca.ExportCertificatePem(),ChatGptBridge.LocalShared.SecretValues.NewSecret());
    }
    private static string NewOauthCertificate(string name,bool signing,DateTimeOffset from,DateTimeOffset to)
    {
        using var key=RSA.Create(3072);
        var req=new CertificateRequest("CN="+name,key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(signing?X509KeyUsageFlags.DigitalSignature:X509KeyUsageFlags.KeyEncipherment,true));
        using var cert=req.CreateSelfSigned(from,to);return Convert.ToBase64String(cert.Export(X509ContentType.Pkcs12));
    }
    public static X509Certificate2 LoadPrivate(string value)
        => X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(value),null,X509KeyStorageFlags.EphemeralKeySet);

    // Windows Schannel cannot use an EphemeralKeySet private key for SslStream/Kestrel TLS.
    // UserKeySet uses the current-user key store for the certificate lifetime; without
    // PersistKeySet the imported private key is removed when the certificate is disposed.
    public static X509Certificate2 LoadTlsPrivate(string value)
        => X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(value),null,
            OperatingSystem.IsWindows()?X509KeyStorageFlags.UserKeySet:X509KeyStorageFlags.EphemeralKeySet);
}
