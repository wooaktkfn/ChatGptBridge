using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace ChatGptBridge.LocalShared;

public sealed class DeviceApi : IDisposable
{
    // Never follow redirects carrying an enrollment ticket or device credential.
    private readonly HttpClient http=new(new HttpClientHandler {AllowAutoRedirect=false}) {Timeout=TimeSpan.FromSeconds(20)};
    public async Task EnrollAsync(LocalState state,CancellationToken ct=default)
    {
        var invitation=state.PendingEnrollment??throw new InvalidOperationException("직원 활성화 링크가 필요합니다.");
        var credential=state.Credential??throw new InvalidOperationException("Device identity required.");
        using var response=await http.PostAsJsonAsync(RouterAddress.Endpoint(invitation.Profile.RouterBaseUrl,"api/local/enroll"),
            new EnrollmentRequest(invitation.Invitation,credential.DeviceId,credential.DeviceSecret,Environment.MachineName),LocalJson.Options,ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("PC 등록이 거부되었습니다. 활성화 링크의 만료·사용 여부와 Router 상태를 확인하세요.");
        var result=await response.Content.ReadFromJsonAsync<EnrollmentResponse>(LocalJson.Options,ct);
        if(result?.DeviceId!=credential.DeviceId||result.EmployeeId!=invitation.EmployeeId)
            throw new InvalidOperationException("PC 등록 응답이 일치하지 않습니다.");
    }
    public async Task<PairCodeResponse> PairAsync(LocalState state,CancellationToken ct=default)
    {
        using var request=Authenticated(state,"api/local/pair");
        using var response=await http.SendAsync(request,ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("연결 코드를 받을 수 없습니다. PC 등록과 Router 연결을 확인하세요.");
        return await response.Content.ReadFromJsonAsync<PairCodeResponse>(LocalJson.Options,ct)
            ??throw new InvalidOperationException("연결 코드 응답이 없습니다.");
    }
    public async Task UnlinkAsync(LocalState state,CancellationToken ct=default)
    {
        using var request=Authenticated(state,"api/local/unlink");
        using var response=await http.SendAsync(request,ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("연결 해제 결과를 확인할 수 없습니다. 관리자에게 철회를 요청하세요.");
    }
    private static HttpRequestMessage Authenticated(LocalState state,string path)
    {
        if(!state.Enrolled||state.Profile is null||state.Credential is null)throw new InvalidOperationException("먼저 PC를 등록하세요.");
        var message=new HttpRequestMessage(HttpMethod.Post,RouterAddress.Endpoint(state.Profile.RouterBaseUrl,path));
        message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",state.Credential.DeviceSecret);
        message.Headers.Add("X-ChatGptBridge-Device",state.Credential.DeviceId);return message;
    }
    public void Dispose()=>http.Dispose();
}
