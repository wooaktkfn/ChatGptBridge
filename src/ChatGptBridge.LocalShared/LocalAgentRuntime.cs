using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Client;
using ChatGptBridge.Contracts;

namespace ChatGptBridge.LocalShared;

/// <summary>Authenticated outbound transport. No listener, inbound PC firewall rule, or remote shell.</summary>
public sealed class LocalAgentRuntime(LocalState settings,IBridgeFileService service,Action<bool,bool> setAccess) : IDisposable
{
    private readonly CancellationTokenSource lifetime=new();
    private ClientWebSocket? active;
    public event Action<string>? StatusChanged;
    public async Task RunAsync()
    {
        var ct=lifetime.Token;
        if(settings.Profile is null||settings.Credential is null||!settings.Enrolled)
        {StatusChanged?.Invoke("PC 등록 필요");return;}
        if(settings.Catalog.Paused){setAccess(false,true);StatusChanged?.Invoke("일시 중지");return;}
        var endpoint=new UriBuilder(RouterAddress.Endpoint(settings.Profile.RouterBaseUrl,"agent")){Scheme="wss"}.Uri;
        var attempt=0;
        try
        {
            while(!ct.IsCancellationRequested)
            {
                setAccess(false,true);StatusChanged?.Invoke("Router 연결 중");
                using var socket=new ClientWebSocket();
                socket.Options.SetRequestHeader("X-ChatGptBridge-Device",settings.Credential.DeviceId);
                socket.Options.SetRequestHeader("Authorization","Bearer "+settings.Credential.DeviceSecret);
                socket.Options.KeepAliveInterval=TimeSpan.FromSeconds(15);
                socket.Options.KeepAliveTimeout=TimeSpan.FromSeconds(15);
                active=socket;
                try
                {
                    using var connect=CancellationTokenSource.CreateLinkedTokenSource(ct);connect.CancelAfter(TimeSpan.FromSeconds(20));
                    await socket.ConnectAsync(endpoint,connect.Token);
                    await ServeAsync(socket,ct);attempt=0;
                }
                catch(Exception e) when(e is IOException or WebSocketException or OperationCanceledException or JsonException or InvalidOperationException)
                {if(ct.IsCancellationRequested)break;StatusChanged?.Invoke("오프라인 — Router·인증서·등록 상태 확인");}
                finally {setAccess(false,true);socket.Abort();active=null;}
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30,1<<Math.Min(attempt++,5))),ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        finally {setAccess(false,true);StatusChanged?.Invoke("연결 종료");}
    }
    private async Task ServeAsync(WebSocket socket,CancellationToken stop)
    {
        using var lease=CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var sender=new SemaphoreSlim(1,1);var ct=lease.Token;
        var config=settings.Catalog;var credential=settings.Credential!;
        var projects=config.GetProjects();
        Task? request=null,heartbeat=null;
        CancellationTokenSource? requestDeadline=null;string? requestId=null;var requestCancelled=false;
        var lastAck=DateTimeOffset.UtcNow;
        async Task Send(AgentEnvelope envelope)
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(envelope,BridgeJson.Options);
            if(bytes.Length>BridgeProtocol.MaxMessageBytes)throw new IOException("Message limit.");
            await sender.WaitAsync(ct);
            try{await socket.SendAsync(bytes.AsMemory(),WebSocketMessageType.Text,true,ct);}finally{sender.Release();}
        }
        try
        {
            await Send(new("hello",Payload:JsonSerializer.SerializeToNode(new AgentHello(credential.DeviceId,config.WorkspaceId,
                config.ProjectRoot,config.WritesEnabled,false,LocalVersion.Value,
                projects.Select(p=>new AgentProject(p.WorkspaceId,p.Name,p.ProjectRoot,p.WritesEnabled)).ToArray()),BridgeJson.Options)));
            using(var ackTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                ackTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                if((await ReceiveAsync(socket,ackTimeout.Token))?.Kind!="hello_ack")throw new IOException("Router did not accept the PC.");
            }
            // Access opens only after Router accepted this exact project/device generation.
            var writes=projects.Any(p=>p.WritesEnabled);setAccess(writes,false);
            StatusChanged?.Invoke(writes?"연결됨 — 프로젝트별 수정 허용":"연결됨 — 읽기 전용");
            heartbeat=Heartbeat();
            while(!ct.IsCancellationRequested)
            {
                var envelope=await ReceiveAsync(socket,ct);
                if(envelope is null||envelope.Kind is "revoke" or "lease_lost")break;
                if(envelope.Kind=="heartbeat_ack"){lastAck=DateTimeOffset.UtcNow;continue;}
                if(envelope.Kind=="cancel")
                {
                    if(envelope.RequestId==requestId&&request is{IsCompleted:false}){requestCancelled=true;requestDeadline!.Cancel();}
                    continue;
                }
                if(envelope.Kind!="request"||string.IsNullOrWhiteSpace(envelope.RequestId))throw new IOException("Unsupported Router message.");
                if(request is{IsCompleted:false})
                {await Send(new("response",envelope.RequestId,JsonSerializer.SerializeToNode(ToolResult.Fail("AGENT_BUSY","진행 중인 요청이 있습니다."),BridgeJson.Options)));continue;}
                if(request is not null)await request;
                requestDeadline?.Dispose();requestDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestId=envelope.RequestId;requestCancelled=false;
                var payload=envelope.Payload as JsonObject??throw new IOException("Invalid request.");
                var tool=payload["tool"]?.GetValue<string>()??"";
                var arguments=payload["arguments"] as JsonObject??throw new IOException("Invalid arguments.");
                var timeout=BridgeProtocol.RequestTimeout(tool);
                if(payload["timeout_ms"] is JsonValue milliseconds&&milliseconds.TryGetValue<long>(out var requested))
                    timeout=TimeSpan.FromMilliseconds(Math.Clamp(requested,1,(long)timeout.TotalMilliseconds));
                requestDeadline.CancelAfter(timeout);var requestToken=requestDeadline.Token;
                request=Task.Run(async ()=>{
                    ToolResult result;
                    if(!BridgeProtocol.Tools.Contains(tool))result=ToolResult.Fail("UNKNOWN_TOOL","Unsupported tool.");
                    else if(!BridgeProtocol.ContentWithinLimit(tool,arguments))result=ToolResult.Fail("PAYLOAD_TOO_LARGE","Send at most 128 KiB UTF-8 per edit; use replace_text for a small change.");
                    else try{result=await service.ExecuteAsync(tool,arguments,requestToken);}
                    catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
                    catch(OperationCanceledException) when(requestToken.IsCancellationRequested)
                    {result=ToolResult.Fail(BridgeProtocol.Writes.Contains(tool)?"OUTCOME_UNKNOWN":requestCancelled?"CANCELLED":"TIMEOUT",BridgeProtocol.Writes.Contains(tool)?"Query get_operation_status before retrying the write.":requestCancelled?"Request was cancelled.":"Request deadline exceeded. Retry a smaller range or search scope.");}
                    catch(Exception){result=ToolResult.Fail("LOCAL_OPERATION_FAILED","PC 작업 또는 작업 원장을 확인하세요.");}
                    if(!BridgeProtocol.Writes.Contains(tool)&&result.ErrorCode=="CANCELLED"&&requestToken.IsCancellationRequested&&!requestCancelled&&!ct.IsCancellationRequested)
                        result=ToolResult.Fail("TIMEOUT","Request deadline exceeded. Retry a smaller range or search scope.");
                    if(!ct.IsCancellationRequested)await Send(new("response",envelope.RequestId,JsonSerializer.SerializeToNode(result,BridgeJson.Options)));
                },ct);
            }
        }
        finally
        {
            setAccess(false,true);await lease.CancelAsync();socket.Abort();
            if(request is not null)try{await request;}catch(Exception e) when(e is OperationCanceledException or WebSocketException or IOException){}
            if(heartbeat is not null)try{await heartbeat;}catch(Exception e) when(e is OperationCanceledException or WebSocketException or IOException){}
            requestDeadline?.Dispose();
        }
        async Task Heartbeat()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(15));
                while(await timer.WaitForNextTickAsync(ct))
                {
                    if(DateTimeOffset.UtcNow-lastAck>TimeSpan.FromSeconds(45))break;
                    await Send(new("heartbeat"));
                }
            }
            finally{await lease.CancelAsync();socket.Abort();}
        }
    }
    private static async Task<AgentEnvelope?> ReceiveAsync(WebSocket socket,CancellationToken ct)
    {
        using var data=new MemoryStream();var bytes=new byte[16384];
        while(true)
        {
            var read=await socket.ReceiveAsync(bytes.AsMemory(),ct);
            if(read.MessageType==WebSocketMessageType.Close)return null;
            if(read.MessageType!=WebSocketMessageType.Text||data.Length+read.Count>BridgeProtocol.MaxMessageBytes)throw new IOException("Message limit.");
            data.Write(bytes,0,read.Count);if(read.EndOfMessage)break;
        }
        return JsonSerializer.Deserialize<AgentEnvelope>(data.ToArray(),BridgeJson.Options)??throw new IOException("Invalid envelope.");
    }
    public void Stop(){lifetime.Cancel();active?.Abort();setAccess(false,true);}
    public void Dispose(){Stop();lifetime.Dispose();}
}
