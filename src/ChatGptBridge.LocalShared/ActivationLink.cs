using System.Globalization;

namespace ChatGptBridge.LocalShared;

public static class ActivationLink
{
    public static bool IsEmployeeId(string? value)=>value is {Length:>0 and <=64}
        &&value.All(c=>c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
    public static EnrollmentFile Parse(string value)
    {
        const string error="활성화 링크의 형식·도메인·유효기간을 확인하세요. 관리자에게 새 링크를 받으세요.";
        if(value.Length>4096||value.Any(char.IsWhiteSpace)||!Uri.TryCreate(value,UriKind.Absolute,out var uri)
            ||uri.UserInfo.Length!=0)throw new ArgumentException(error);
        string server,fields;bool protocol=uri.Scheme=="chatgptbridge";
        if(protocol)
        {
            if(uri.Host!="activate"||uri.Port!=-1||uri.AbsolutePath is not ("" or "/")||uri.Fragment.Length!=0)
                throw new ArgumentException(error);
            fields=uri.Query.TrimStart('?');server="";
        }
        else
        {
            if(uri.Scheme!="https"||uri.AbsolutePath!="/activate"||uri.Query.Length!=0)
                throw new ArgumentException(error);
            server=uri.GetLeftPart(UriPartial.Authority);fields=uri.Fragment.TrimStart('#');
        }
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var item in fields.Split('&'))
        {
            var pair=item.Split('=',2);
            if(pair.Length!=2||!values.TryAdd(Uri.UnescapeDataString(pair[0]),Uri.UnescapeDataString(pair[1])))
                throw new ArgumentException(error);
        }
        var allowed=protocol?new[]{"server","ticket","employee","expires"}:new[]{"ticket","employee","expires"};
        if(values.Count!=allowed.Length||allowed.Any(k=>!values.ContainsKey(k)))throw new ArgumentException(error);
        if(protocol)server=values["server"];
        server=RouterAddress.ValidatePublic(server).GetLeftPart(UriPartial.Authority);
        if(!long.TryParse(values["expires"],NumberStyles.None,CultureInfo.InvariantCulture,out var seconds)
            ||seconds<0||seconds>253402300799)throw new ArgumentException(error);
        var enrollment=new EnrollmentFile(1,new(server.TrimEnd('/'),"",""),values["ticket"],DateTimeOffset.FromUnixTimeSeconds(seconds),values["employee"]);
        enrollment.Validate();return enrollment;
    }
    public static string BuildWeb(EnrollmentFile enrollment)
    {
        enrollment.Validate();var origin=RouterAddress.ValidatePublic(enrollment.Profile.RouterBaseUrl).GetLeftPart(UriPartial.Authority);
        return origin+"/activate#"+Fields(enrollment);
    }
    public static string BuildProtocol(EnrollmentFile enrollment)
    {
        enrollment.Validate();var origin=RouterAddress.ValidatePublic(enrollment.Profile.RouterBaseUrl).GetLeftPart(UriPartial.Authority);
        return "chatgptbridge://activate?server="+Uri.EscapeDataString(origin)+"&"+Fields(enrollment);
    }
    private static string Fields(EnrollmentFile enrollment)=>"ticket="+enrollment.Invitation+"&employee="+Uri.EscapeDataString(enrollment.EmployeeId)
        +"&expires="+enrollment.ExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
