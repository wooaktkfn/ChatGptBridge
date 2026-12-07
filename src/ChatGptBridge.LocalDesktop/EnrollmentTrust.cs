using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ChatGptBridge.LocalShared;
using W=System.Windows;

namespace ChatGptBridge.LocalDesktop;

internal static class EnrollmentTrust
{
    public static bool Confirm(EnrollmentFile enrollment)
    {
        enrollment.Validate();
        if(enrollment.Profile.UsesSystemTrust)
            return W.MessageBox.Show($"직원: {enrollment.EmployeeId}\n회사 연결 주소: {enrollment.Profile.RouterBaseUrl}\n\n"
                +"관리자에게 받은 본인용 링크와 회사 도메인인지 확인하세요. 이 PC를 직원 계정에 등록합니다.\n"
                +"프로젝트 폴더와 파일 수정 허용은 등록 후 직접 선택합니다.","직원 PC 활성화",
                W.MessageBoxButton.OKCancel,W.MessageBoxImage.Information)==W.MessageBoxResult.OK;
        using var root=X509Certificate2.CreateFromPem(enrollment.Profile.RootCertificatePem);
        var hash=Convert.ToHexStringLower(SHA256.HashData(root.RawData));
        if(hash!=enrollment.Profile.RootCertificateSha256||root.HasPrivateKey
            ||root.NotAfter.ToUniversalTime()<=DateTime.UtcNow||root.NotBefore.ToUniversalTime()>DateTime.UtcNow
            ||!root.Extensions.OfType<X509BasicConstraintsExtension>().Any(x=>x.CertificateAuthority))
            throw new ArgumentException("등록파일의 CA 인증서·해시·유효기간이 올바르지 않습니다.");
        var text=$"직원: {enrollment.EmployeeId}\nRouter: {enrollment.Profile.RouterBaseUrl}\n\nCA SHA256:\n{hash}\n\n"
            +"관리자가 별도 채널로 제공한 지문과 일치하는지 확인하세요.\n이 CA를 현재 Windows 사용자의 신뢰 루트에 등록합니다.\n"
            +"출처가 불명확하거나 지문이 다르면 취소하세요. 프로젝트 수정 허용은 별도로 선택합니다.";
        if(W.MessageBox.Show(text,"회사 연결 신뢰 확인",W.MessageBoxButton.OKCancel,W.MessageBoxImage.Warning)!=W.MessageBoxResult.OK)return false;
        using var store=new X509Store(StoreName.Root,StoreLocation.CurrentUser);store.Open(OpenFlags.ReadWrite);
        if(!store.Certificates.Cast<X509Certificate2>().Any(c=>c.RawData.SequenceEqual(root.RawData)))store.Add(root);
        return true;
    }
}
