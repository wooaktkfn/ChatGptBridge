using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using ChatGptBridge.Contracts;
namespace ChatGptBridge.Gateway;
public sealed class AgentSocket(WebSocket socket):IAgentConnection,IDisposable
{
 private readonly ConcurrentDictionary<string,TaskCompletionSource<ToolResult>> pending=new();private readonly SemaphoreSlim sendLock=new(1,1);private readonly CancellationTokenSource lifetime=new();
 public async Task<ToolResult> DispatchAsync(AgentEnvelope request,CancellationToken ct)
 {
  var tcs=new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
  if(!pending.TryAdd(request.RequestId!,tcs))throw new InvalidOperationException();
  using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);var sent=false;
  try{await SendAsync(request,linked.Token);sent=true;return await tcs.Task.WaitAsync(linked.Token);}
  catch(OperationCanceledException) when(sent&&ct.IsCancellationRequested&&!lifetime.IsCancellationRequested)
  {
   // Cancellation is a separate frame: the receive loop must remain free while local work stops.
   using var cancelDeadline=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);cancelDeadline.CancelAfter(TimeSpan.FromSeconds(1));
   try{await SendAsync(new("cancel",request.RequestId),cancelDeadline.Token);}catch(Exception e) when(e is OperationCanceledException or IOException or WebSocketException){}
   throw;
  }
  finally{pending.TryRemove(request.RequestId!,out _);}
 }
 public async Task SendAsync(AgentEnvelope envelope,CancellationToken ct){var bytes=JsonSerializer.SerializeToUtf8Bytes(envelope,BridgeJson.Options);if(bytes.Length>BridgeProtocol.MaxMessageBytes)throw new IOException("Agent message limit.");await sendLock.WaitAsync(ct);try{await socket.SendAsync(bytes,WebSocketMessageType.Text,true,ct);}finally{sendLock.Release();}}
 public async Task<AgentEnvelope?> ReceiveAsync(CancellationToken ct){using var bytes=new MemoryStream();var buffer=new byte[8192];while(true){var r=await socket.ReceiveAsync(buffer,ct);if(r.MessageType==WebSocketMessageType.Close)return null;if(r.MessageType!=WebSocketMessageType.Text||bytes.Length+r.Count>BridgeProtocol.MaxMessageBytes)throw new IOException("Invalid Agent message.");bytes.Write(buffer,0,r.Count);if(r.EndOfMessage)break;}return JsonSerializer.Deserialize<AgentEnvelope>(bytes.ToArray(),BridgeJson.Options)??throw new IOException("Invalid Agent envelope.");}
 public void Reply(AgentEnvelope message){if(message.RequestId is not null&&pending.TryGetValue(message.RequestId,out var tcs)){var result=message.Payload?.Deserialize<ToolResult>(BridgeJson.Options);if(result is not null)tcs.TrySetResult(result);}}
 public void Close(){lifetime.Cancel();socket.Abort();foreach(var p in pending.Values)p.TrySetException(new IOException("Connection closed."));}
 public void Dispose(){Close();lifetime.Dispose();sendLock.Dispose();socket.Dispose();}
}
