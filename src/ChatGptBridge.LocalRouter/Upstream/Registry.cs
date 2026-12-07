using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace ChatGptBridge.Gateway;

public record EmployeeRecord(string EmployeeId,bool Active,string? ActiveDeviceId);
public record DeviceEnrollment(string DeviceId,string DeviceSecret);
public record DeviceRecord(string DeviceId,string EmployeeId,string Name,string CredentialHash,bool Revoked,string? CurrentWorkspaceId=null);
public record WorkspaceRecord(string WorkspaceId,string EmployeeId,string DeviceId,string RootHash="",bool Retired=false);
public record OperationRecord(string WorkspaceId,string OperationId,string EmployeeId,string DeviceId,string PayloadHash,string Status,JsonObject? Receipt=null);
public interface IRegistry
{
 Task InitializeAsync();
 Task AllowEmployeeAsync(string id,string subject);
 Task DisableEmployeeAsync(string id);
 Task<EmployeeRecord?> ResolveEmployeeAsync(string subject);
 Task<EmployeeRecord?> GetEmployeeAsync(string id);
 Task<DeviceEnrollment> EnrollAsync(string employeeId,string deviceName);
 Task<DeviceRecord?> GetDeviceAsync(string id);
 Task<DeviceRecord?> AuthenticateDeviceAsync(string id,string secret);
 Task RevokeDeviceAsync(string id);
 Task<bool> ActivateDeviceAsync(string employeeId,string deviceId);
 Task RegisterWorkspaceAsync(WorkspaceRecord workspace);
 Task RegisterWorkspaceSetAsync(string deviceId,string employeeId,IReadOnlyList<WorkspaceRecord> workspaces,string? selectedWorkspaceId);
 Task<WorkspaceRecord?> GetWorkspaceAsync(string id);
 Task<OperationRecord?> GetOperationAsync(string workspace,string operation);
 Task<bool> ReserveOperationAsync(OperationRecord record);
 Task CompleteOperationAsync(string workspace,string operation,string status,JsonObject? receipt);
}
public static class CredentialHash
{
 public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
 public static bool Matches(string value,string hash)=>CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(value)),Encoding.ASCII.GetBytes(hash));
}
/// <summary>Explicit test/development injection only. LocalPilot production wiring uses SqliteRegistry, not this test fixture.</summary>
public sealed class InMemoryRegistry:IRegistry
{
 private readonly object gate=new();private readonly Dictionary<string,EmployeeRecord> employees=[];private readonly Dictionary<string,string> subjects=[];private readonly Dictionary<string,DeviceRecord> devices=[];private readonly Dictionary<string,WorkspaceRecord> workspaces=[];private readonly Dictionary<(string,string),OperationRecord> operations=[];
 public Task InitializeAsync()=>Task.CompletedTask;
 public Task AllowEmployeeAsync(string id,string subject){lock(gate){if(subjects.TryGetValue(subject,out var existing)&&existing!=id)throw new InvalidOperationException("Subject is already assigned.");subjects[subject]=id;employees[id]=employees.TryGetValue(id,out var e)?e with{Active=true}:new(id,true,null);}return Task.CompletedTask;}
 public Task DisableEmployeeAsync(string id){lock(gate){if(employees.TryGetValue(id,out var e))employees[id]=e with{Active=false};}return Task.CompletedTask;}
 public Task<EmployeeRecord?> ResolveEmployeeAsync(string subject){lock(gate)return Task.FromResult(subjects.TryGetValue(subject,out var id)?employees.GetValueOrDefault(id):null);}
 public Task<EmployeeRecord?> GetEmployeeAsync(string id){lock(gate)return Task.FromResult(employees.GetValueOrDefault(id));}
 public Task<DeviceEnrollment> EnrollAsync(string employeeId,string deviceName){lock(gate){if(!employees.TryGetValue(employeeId,out var e)||!e.Active)throw new UnauthorizedAccessException();var id=Guid.NewGuid().ToString("N");var secret=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));devices[id]=new(id,employeeId,deviceName,CredentialHash.Hash(secret),false);return Task.FromResult(new DeviceEnrollment(id,secret));}}
 public Task<DeviceRecord?> GetDeviceAsync(string id){lock(gate)return Task.FromResult(devices.GetValueOrDefault(id));}
 public async Task<DeviceRecord?> AuthenticateDeviceAsync(string id,string secret){var d=await GetDeviceAsync(id);var e=d is null?null:await GetEmployeeAsync(d.EmployeeId);return d is{Revoked:false}&&e is{Active:true}&&CredentialHash.Matches(secret,d.CredentialHash)?d:null;}
 public Task RevokeDeviceAsync(string id){lock(gate){if(devices.TryGetValue(id,out var d))devices[id]=d with{Revoked=true};}return Task.CompletedTask;}
 public Task<bool> ActivateDeviceAsync(string employeeId,string id)
 {
  lock(gate)
  {
   if(!employees.TryGetValue(employeeId,out var e)||!e.Active||!devices.TryGetValue(id,out var d)||d.EmployeeId!=employeeId||d.Revoked)return Task.FromResult(false);
   if(e.ActiveDeviceId!=id)
   {
    foreach(var workspace in workspaces.Values.Where(w=>w.DeviceId==id||w.DeviceId==e.ActiveDeviceId).ToArray())workspaces[workspace.WorkspaceId]=workspace with{Retired=true};
    foreach(var deviceId in new[]{e.ActiveDeviceId,id})if(deviceId is not null&&devices.TryGetValue(deviceId,out var selected))devices[deviceId]=selected with{CurrentWorkspaceId=null};
   }
   employees[employeeId]=e with{ActiveDeviceId=id};return Task.FromResult(true);
  }
 }
 public Task RegisterWorkspaceAsync(WorkspaceRecord w)=>RegisterWorkspaceSetAsync(w.DeviceId,w.EmployeeId,[w],w.WorkspaceId);
 public Task RegisterWorkspaceSetAsync(string deviceId,string employeeId,IReadOnlyList<WorkspaceRecord> snapshot,string? selectedWorkspaceId)
 {
  var incoming=WorkspaceSnapshots.Validate(deviceId,employeeId,snapshot,selectedWorkspaceId);
  lock(gate)
  {
   if(!devices.TryGetValue(deviceId,out var d)||d.EmployeeId!=employeeId||d.Revoked||!employees.TryGetValue(employeeId,out var e)||!e.Active)throw new UnauthorizedAccessException();
   foreach(var w in incoming)WorkspaceSnapshots.ValidateExisting(w,workspaces.GetValueOrDefault(w.WorkspaceId));
   var ids=incoming.Select(w=>w.WorkspaceId).ToHashSet(StringComparer.Ordinal);
   foreach(var old in workspaces.Values.Where(w=>w.DeviceId==deviceId&&!ids.Contains(w.WorkspaceId)).ToArray())workspaces[old.WorkspaceId]=old with{Retired=true};
   foreach(var w in incoming)workspaces[w.WorkspaceId]=w;
   devices[deviceId]=d with{CurrentWorkspaceId=selectedWorkspaceId};
  }
  return Task.CompletedTask;
 }
 public Task<WorkspaceRecord?> GetWorkspaceAsync(string id){lock(gate)return Task.FromResult(workspaces.GetValueOrDefault(id));}
 public Task<OperationRecord?> GetOperationAsync(string w,string op){lock(gate)return Task.FromResult(operations.GetValueOrDefault((w,op)));}
 public Task<bool> ReserveOperationAsync(OperationRecord r){lock(gate)return Task.FromResult(operations.TryAdd((r.WorkspaceId,r.OperationId),r));}
 public Task CompleteOperationAsync(string w,string op,string status,JsonObject? receipt){lock(gate){if(operations.TryGetValue((w,op),out var r)&&r.Status is not("completed" or "failed")&&status is "completed" or "failed" or "outcome_unknown")operations[(w,op)]=r with{Status=status,Receipt=receipt};}return Task.CompletedTask;}
}

/// <summary>Shared snapshot checks run before either registry mutates durable state.</summary>
internal static class WorkspaceSnapshots
{
 internal static bool ValidId(string? value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=128&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_');
 internal static WorkspaceRecord[] Validate(string deviceId,string employeeId,IReadOnlyList<WorkspaceRecord> snapshot,string? selectedWorkspaceId)
 {
  if(snapshot is null||snapshot.Count>32)throw new UnauthorizedAccessException("Invalid workspace snapshot.");
  var incoming=snapshot.ToArray();var ids=new HashSet<string>(StringComparer.Ordinal);var roots=new HashSet<string>(StringComparer.Ordinal);
  foreach(var w in incoming)
   if(w is null||!ValidId(w.WorkspaceId)||w.DeviceId!=deviceId||w.EmployeeId!=employeeId||w.Retired||!ids.Add(w.WorkspaceId)||w.RootHash is null||!roots.Add(w.RootHash))throw new UnauthorizedAccessException("Invalid workspace snapshot.");
  if(selectedWorkspaceId is not null&&!ids.Contains(selectedWorkspaceId))throw new UnauthorizedAccessException("Selected workspace is not registered.");
  return incoming;
 }
 internal static void ValidateExisting(WorkspaceRecord incoming,WorkspaceRecord? existing)
 {
  if(existing is not null&&(existing.Retired||existing!=incoming))throw new UnauthorizedAccessException("Workspace ownership, root and retirement are immutable.");
 }
}
