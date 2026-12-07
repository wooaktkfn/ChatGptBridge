using System.Security.Claims;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
namespace ChatGptBridge.Gateway;
public interface IAgentConnection{Task<ToolResult> DispatchAsync(AgentEnvelope request,CancellationToken ct);void Close();}
public static class BridgeIdentity
{
 public static string? Subject(ClaimsPrincipal user)=>user.FindFirstValue("sub");
 public static bool HasScope(ClaimsPrincipal user,string scope)=>user.FindAll("scope").SelectMany(c=>c.Value.Split(' ',StringSplitOptions.RemoveEmptyEntries)).Concat(user.FindAll("scp").SelectMany(c=>c.Value.Split(' ',StringSplitOptions.RemoveEmptyEntries))).Contains(scope,StringComparer.Ordinal);
}
public sealed class GatewayRouter(IRegistry store,TimeSpan? requestTimeout=null)
{
 private sealed record Lease(long Epoch,AgentHello Hello,IReadOnlyList<AgentProject> Projects,IAgentConnection Connection);
 private readonly object gate=new();private readonly Dictionary<string,Lease> connections=[];private long epoch;
 private readonly SemaphoreSlim registrationGate=new(1,1);
 public async Task<long> ConnectAsync(string id,AgentHello hello,IAgentConnection connection)
 {
  await registrationGate.WaitAsync();
  try
  {
   var d=await store.GetDeviceAsync(id);if(d is null||d.Revoked||hello.DeviceId!=id||(await store.GetEmployeeAsync(d.EmployeeId)) is not{Active:true})throw new UnauthorizedAccessException();
   var projects=ValidateHello(hello);var selected=string.IsNullOrEmpty(hello.WorkspaceId)?null:hello.WorkspaceId;
   await store.RegisterWorkspaceSetAsync(id,d.EmployeeId,projects.Select(p=>new WorkspaceRecord(p.WorkspaceId,d.EmployeeId,id,CredentialHash.Hash(p.ProjectRoot))).ToArray(),selected);
   // Store immutable copies: callers cannot mutate authorization metadata after registration.
   hello=hello with{Projects=hello.Projects is null?null:projects};
   lock(gate){if(connections.Remove(id,out var previous)&&previous.Connection!=connection)previous.Connection.Close();var next=++epoch;connections[id]=new(next,hello,projects,connection);return next;}
  }
  finally{registrationGate.Release();}
 }
 private static AgentProject[] ValidateHello(AgentHello hello)
 {
  var projects=hello.Projects?.ToArray()??[new(hello.WorkspaceId,"Project",hello.ProjectRoot,hello.WritesEnabled)];
  if(projects.Length>32)throw new UnauthorizedAccessException("Too many projects.");
  var ids=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var roots=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var p in projects)
  {
   if(p is null||!WorkspaceSnapshots.ValidId(p.WorkspaceId)||!ids.Add(p.WorkspaceId)||string.IsNullOrWhiteSpace(p.Name)||p.Name.Length>80||p.Name.Any(char.IsControl)||!names.Add(p.Name.Trim())||!roots.Add(NormalizeRoot(p.ProjectRoot)))throw new UnauthorizedAccessException("Invalid project snapshot.");
  }
  if(!string.IsNullOrEmpty(hello.WorkspaceId)&&!ids.Contains(hello.WorkspaceId))throw new UnauthorizedAccessException("Selected project is missing.");
  return projects;
 }
 private static string NormalizeRoot(string? root)
 {
  if(string.IsNullOrWhiteSpace(root)||root.Length>32767||root.Any(char.IsControl))throw new UnauthorizedAccessException("Invalid project root.");
  var normalized=root.Replace('\\','/');
  var windows=normalized.Length>=3&&char.IsAsciiLetter(normalized[0])&&normalized[1]==':'&&normalized[2]=='/';
  if(root.StartsWith('\\')||normalized.StartsWith("//",StringComparison.Ordinal)||(!windows&&!normalized.StartsWith('/'))||normalized.Split('/').Any(p=>p is "." or ".."))throw new UnauthorizedAccessException("Project root must be local and absolute.");
  return string.Join('/',normalized.Split('/',StringSplitOptions.RemoveEmptyEntries));
 }

 public void Disconnect(string id,long lease){lock(gate){if(connections.TryGetValue(id,out var current)&&current.Epoch==lease)connections.Remove(id);}}
 public void RevokeConnection(string id){lock(gate){if(connections.Remove(id,out var lease))lease.Connection.Close();}}
 public async Task DisableConnectionsAsync(string employeeId){string[] ids;lock(gate)ids=connections.Keys.ToArray();foreach(var id in ids)if((await store.GetDeviceAsync(id))?.EmployeeId==employeeId)RevokeConnection(id);}
 public async Task<ToolResult> ExecuteAsync(ClaimsPrincipal user,string tool,JsonObject args,CancellationToken cancellationToken=default)
 {
  if(!BridgeProtocol.Tools.Contains(tool))return ToolResult.Fail("UNKNOWN_TOOL","Unsupported tool.");var write=BridgeProtocol.Writes.Contains(tool);
  if(!BridgeIdentity.HasScope(user,write?BridgeProtocol.WriteScope:BridgeProtocol.ReadScope))return ToolResult.Fail("FORBIDDEN","Required scope is missing.");
  await registrationGate.WaitAsync(cancellationToken);var authorizationHeld=true;
  try
  {
  var employee=await store.ResolveEmployeeAsync(BridgeIdentity.Subject(user)??"");if(employee is not{Active:true})return ToolResult.Fail("FORBIDDEN","Employee access is not active.");
  var workspace=args["workspace_id"]?.GetValue<string>();var operation=args["operation_id"]?.GetValue<string>();var deviceId=employee.ActiveDeviceId;
  var discovery=tool is "project_info" or "list_projects";
  WorkspaceRecord? owned=null;
  if(!discovery||workspace is not null)
  {
   owned=workspace is null?null:await store.GetWorkspaceAsync(workspace);
   if(owned is null||owned.EmployeeId!=employee.EmployeeId)return ToolResult.Fail("WORKSPACE_CHANGED","Call list_projects to discover available projects.");
   if(tool=="get_operation_status")deviceId=owned.DeviceId;
   else if(owned.Retired||owned.DeviceId!=employee.ActiveDeviceId)return ToolResult.Fail("WORKSPACE_CHANGED","The workspace generation has changed.");
  }
  if(deviceId is null)return ToolResult.Fail("AGENT_OFFLINE","No active device.");
  Lease? lease;lock(gate)connections.TryGetValue(deviceId,out lease);
  var device=await store.GetDeviceAsync(deviceId);
  if(tool=="get_operation_status"&&workspace is not null&&operation is not null)
  {
   var known=await store.GetOperationAsync(workspace,operation);
   if(known is not null&&(device is null||device.Revoked||lease is null||known.Status is "completed" or "failed"))return CachedStatus(known);
  }
  if(device is null||device.Revoked)return ToolResult.Fail("AGENT_OFFLINE","Device is unavailable.");
  if(lease is null)return ToolResult.Fail("AGENT_OFFLINE","Agent is offline. Requests are never queued.");
  AgentProject? project=null;
  if(tool!="get_operation_status")
  {
   // Every discovery response must belong to the current durable generation too.
   foreach(var p in lease.Projects)
   {
    var record=await store.GetWorkspaceAsync(p.WorkspaceId);
    if(record is null||record.Retired||record.EmployeeId!=employee.EmployeeId||record.DeviceId!=deviceId)return ToolResult.Fail("WORKSPACE_CHANGED","Selected PC requires fresh workspace generations.");
   }
   if(tool=="project_info"&&workspace is null)
   {
    if(lease.Projects.Count>1)return ToolResult.Fail("PROJECT_SELECTION_REQUIRED","Call list_projects and supply an explicit workspace_id.");
    workspace=lease.Projects.SingleOrDefault()?.WorkspaceId;
   }
   if(tool!="list_projects")
   {
    if(lease.Projects.Count==0)return ToolResult.Fail("NO_PROJECTS","No projects are registered.");
    project=lease.Projects.FirstOrDefault(p=>p.WorkspaceId==workspace);
    if(project is null)return ToolResult.Fail("WORKSPACE_CHANGED","Project is absent from the current connection.");
    args=args.DeepClone().AsObject();args["workspace_id"]=workspace;
   }
  }
  if(lease.Hello.Paused)return ToolResult.Fail("AGENT_PAUSED","Agent is paused locally.");
  if(write&&project is not{WritesEnabled:true})return ToolResult.Fail("WRITES_DISABLED","Local user has not enabled writes for this project.");
  if(tool=="list_projects"&&lease.Hello.Projects is null)
   return ToolResult.Ok(new(){["projects"]=new JsonArray(lease.Projects.Select(p=>(JsonNode)new JsonObject{["workspace_id"]=p.WorkspaceId,["name"]=p.Name,["projectRoot"]=p.ProjectRoot,["writesEnabled"]=p.WritesEnabled,["paused"]=lease.Hello.Paused}).ToArray())});
  if(write)
  {
   if(!BridgeProtocol.ContentWithinLimit(tool,args))return ToolResult.Fail("PAYLOAD_TOO_LARGE","Send at most 128 KiB UTF-8 per edit; use replace_text for a small change.");
   if(string.IsNullOrWhiteSpace(operation))return ToolResult.Fail("INVALID_ARGUMENT","operation_id is required.");
   var payloadHash=CredentialHash.Hash(tool+"\n"+CanonicalJson(args));var record=new OperationRecord(workspace!,operation,employee.EmployeeId,deviceId,payloadHash,"outcome_unknown");
   if(!await store.ReserveOperationAsync(record)){var existing=await store.GetOperationAsync(workspace!,operation);if(existing?.PayloadHash!=payloadHash)return ToolResult.Fail("OPERATION_ID_REUSED","Operation ID already identifies another payload.");return existing.Status is "completed" or "failed"?CachedStatus(existing,true):ToolResult.Fail("OUTCOME_UNKNOWN","Operation has already been dispatched. Query get_operation_status; do not replay the write.");}
  }
  var timeout=requestTimeout??BridgeProtocol.RequestTimeout(tool);
  using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(timeout);
  try
  {
   // Recheck lease immediately before dispatch. Agent also validates its local generation before save.
   lock(gate){if(!connections.TryGetValue(deviceId,out var current)||current.Epoch!=lease.Epoch)return ToolResult.Fail("AGENT_OFFLINE","Connection lease was replaced before dispatch.");}
   var request=new AgentEnvelope("request",Guid.NewGuid().ToString("N"),new JsonObject{["tool"]=tool,["arguments"]=args.DeepClone(),["timeout_ms"]=(long)timeout.TotalMilliseconds});
   var dispatch=lease.Connection.DispatchAsync(request,deadline.Token);
   registrationGate.Release();authorizationHeld=false;
   var result=await dispatch;
   if(write)await store.CompleteOperationAsync(workspace!,operation!,ResultStatus(result),Receipt(result,workspace!,operation!));
   if(tool=="get_operation_status"&&workspace is not null&&operation is not null&&result.Data?["status"]?.GetValue<string>() is { } status)await store.CompleteOperationAsync(workspace,operation,status,Receipt(result,workspace,operation));
   return result;
  }
  catch(Exception e) when(e is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException)
  {return ToolResult.Fail(write?"OUTCOME_UNKNOWN":cancellationToken.IsCancellationRequested?"CANCELLED":deadline.IsCancellationRequested?"TIMEOUT":"AGENT_OFFLINE",write?"Response was lost after dispatch. Query get_operation_status before retrying.":cancellationToken.IsCancellationRequested?"Request was cancelled.":deadline.IsCancellationRequested?"Request deadline exceeded. Retry a smaller range or search scope.":"Agent did not respond.");}
  }
  finally{if(authorizationHeld)registrationGate.Release();}
 }
 private static ToolResult CachedStatus(OperationRecord known,bool write=false)
 {
  var receipt=known.Receipt?.DeepClone().AsObject()??new JsonObject{["workspace_id"]=known.WorkspaceId,["operation_id"]=known.OperationId,["status"]=known.Status};
  if(write&&known.Status=="failed")return new(true,receipt["error_code"]?.GetValue<string>()??"OPERATION_FAILED","Previously recorded operation failed; it was not redispatched.",receipt);
  return known.Status=="outcome_unknown"?new(true,"OUTCOME_UNKNOWN","Query the original Agent to recover this operation.",receipt):ToolResult.Ok(receipt);
 }
 private static string CanonicalJson(JsonNode? node)=>node switch{JsonObject o=>"{"+string.Join(",",o.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>System.Text.Json.JsonSerializer.Serialize(x.Key)+":"+CanonicalJson(x.Value)))+"}",JsonArray a=>"["+string.Join(",",a.Select(CanonicalJson))+"]",null=>"null",_=>node.ToJsonString()};
 private static string ResultStatus(ToolResult result)=>result.ErrorCode=="OUTCOME_UNKNOWN"?"outcome_unknown":result.IsError?"failed":"completed";
 private static JsonObject Receipt(ToolResult result,string w,string op){var r=new JsonObject{["workspace_id"]=w,["operation_id"]=op,["status"]=ResultStatus(result),["error_code"]=result.ErrorCode};foreach(var name in new[]{"sha256","before_sha256","after_sha256","modified_at","completed_at","status","verified","error_code"})if(result.Data?[name] is{} value)r[name]=value.DeepClone();return r;}
}
