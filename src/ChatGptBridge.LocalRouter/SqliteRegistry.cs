using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Gateway;
using ChatGptBridge.LocalShared;
using Microsoft.Data.Sqlite;

namespace ChatGptBridge.LocalRouter;

/// <summary>Single-router durable metadata. File bodies and bearer secrets are never stored here.</summary>
public sealed class SqliteRegistry(string databasePath) : IRegistry
{
    public string DatabasePath { get; } = Path.GetFullPath(databasePath);
    private sealed record SubjectRecord(string EmployeeId);
    private sealed record InvitationRecord(string EmployeeId, DateTimeOffset ExpiresAt, string? UsedDeviceId = null);
    private sealed record PairRecord(string DeviceId, DateTimeOffset ExpiresAt);
    private sealed record GenerationRecord(long Value);
    private static readonly HashSet<string> ReceiptFields =
        ["workspace_id", "operation_id", "status", "error_code", "sha256", "before_sha256", "after_sha256", "modified_at", "completed_at", "verified"];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS kv(kind TEXT NOT NULL,id TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(kind,id));";
        q.ExecuteNonQuery();
        return Task.CompletedTask;
    }
    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=DatabasePath, Mode=SqliteOpenMode.ReadWriteCreate, DefaultTimeout=10 }.ToString());
        c.Open();
        using var q=c.CreateCommand(); q.CommandText="PRAGMA synchronous=FULL; PRAGMA busy_timeout=10000;"; q.ExecuteNonQuery();
        return c;
    }
    private T Read<T>(Func<SqliteConnection,T> action) { using var c=Open(); return action(c); }
    private T Tx<T>(Func<SqliteConnection,SqliteTransaction,T> action)
    {
        using var c=Open(); using var t=c.BeginTransaction(); var result=action(c,t); t.Commit(); return result;
    }
    private static T? Get<T>(SqliteConnection c, SqliteTransaction? t, string kind, string id) where T:class
    {
        using var q=c.CreateCommand(); q.Transaction=t; q.CommandText="SELECT value FROM kv WHERE kind=$k AND id=$i";
        q.Parameters.AddWithValue("$k",kind); q.Parameters.AddWithValue("$i",id);
        return q.ExecuteScalar() is string value ? JsonSerializer.Deserialize<T>(value,LocalJson.Options) : null;
    }
    private static List<(string Id,T Value)> All<T>(SqliteConnection c, SqliteTransaction? t, string kind) where T:class
    {
        using var q=c.CreateCommand(); q.Transaction=t; q.CommandText="SELECT id,value FROM kv WHERE kind=$k";
        q.Parameters.AddWithValue("$k",kind); using var r=q.ExecuteReader(); var list=new List<(string,T)>();
        while(r.Read()) list.Add((r.GetString(0),JsonSerializer.Deserialize<T>(r.GetString(1),LocalJson.Options) ?? throw new InvalidDataException("Invalid registry data.")));
        return list;
    }
    private static void Put<T>(SqliteConnection c,SqliteTransaction t,string kind,string id,T value)
    {
        using var q=c.CreateCommand();q.Transaction=t;
        q.CommandText="INSERT INTO kv(kind,id,value) VALUES($k,$i,$v) ON CONFLICT(kind,id) DO UPDATE SET value=excluded.value";
        q.Parameters.AddWithValue("$k",kind);q.Parameters.AddWithValue("$i",id);q.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value,LocalJson.Options));q.ExecuteNonQuery();
    }
    private static void Remove(SqliteConnection c,SqliteTransaction t,string kind,string id)
    {
        using var q=c.CreateCommand();q.Transaction=t;q.CommandText="DELETE FROM kv WHERE kind=$k AND id=$i";
        q.Parameters.AddWithValue("$k",kind);q.Parameters.AddWithValue("$i",id);q.ExecuteNonQuery();
    }
    private static void Allow(SqliteConnection c,SqliteTransaction t,string id,string subject)
    {
        var prior=Get<SubjectRecord>(c,t,"subject",subject);
        if(prior is not null && prior.EmployeeId!=id)throw new InvalidOperationException("Subject is already assigned.");
        Put(c,t,"subject",subject,new SubjectRecord(id));
        var e=Get<EmployeeRecord>(c,t,"employee",id);
        Put(c,t,"employee",id,e is null?new EmployeeRecord(id,true,null):e with{Active=true});
    }
    public Task AllowEmployeeAsync(string id,string subject)
    { Tx((c,t)=>{Allow(c,t,id,subject);return true;});return Task.CompletedTask; }
    public Task DisableEmployeeAsync(string id)
    { Tx((c,t)=>{if(Get<EmployeeRecord>(c,t,"employee",id) is{} e)Put(c,t,"employee",id,e with{Active=false});return true;});return Task.CompletedTask; }
    public Task<EmployeeRecord?> ResolveEmployeeAsync(string subject)=>Task.FromResult(Read(c=>
        Get<SubjectRecord>(c,null,"subject",subject) is{} s ? Get<EmployeeRecord>(c,null,"employee",s.EmployeeId):null));
    public Task<EmployeeRecord?> GetEmployeeAsync(string id)=>Task.FromResult(Read(c=>Get<EmployeeRecord>(c,null,"employee",id)));
    public Task<DeviceRecord?> GetDeviceAsync(string id)=>Task.FromResult(Read(c=>Get<DeviceRecord>(c,null,"device",id)));
    private static DeviceRecord? Auth(SqliteConnection c,SqliteTransaction? t,string id,string secret)
    {
        var d=Get<DeviceRecord>(c,t,"device",id);
        var e=d is null?null:Get<EmployeeRecord>(c,t,"employee",d.EmployeeId);
        return d is{Revoked:false} && e is{Active:true} && CredentialHash.Matches(secret,d.CredentialHash)?d:null;
    }
    public Task<DeviceRecord?> AuthenticateDeviceAsync(string id,string secret)=>Task.FromResult(Read(c=>Auth(c,null,id,secret)));
    public Task<DeviceEnrollment> EnrollAsync(string employeeId,string deviceName)
    {
        var result=Tx((c,t)=>{
            if(Get<EmployeeRecord>(c,t,"employee",employeeId) is not{Active:true})throw new UnauthorizedAccessException();
            var id=Guid.NewGuid().ToString("N");var secret=SecretValues.NewSecret();
            Put(c,t,"device",id,new DeviceRecord(id,employeeId,deviceName,CredentialHash.Hash(secret),false));
            return new DeviceEnrollment(id,secret);
        });
        return Task.FromResult(result);
    }
    private static bool Activate(SqliteConnection c,SqliteTransaction t,string employeeId,string deviceId)
    {
        var e=Get<EmployeeRecord>(c,t,"employee",employeeId);var d=Get<DeviceRecord>(c,t,"device",deviceId);
        if(e is not{Active:true} || d is null || d.EmployeeId!=employeeId || d.Revoked)return false;
        if(e.ActiveDeviceId!=deviceId)
        {
            foreach(var (id,w) in All<WorkspaceRecord>(c,t,"workspace"))
                if(w.DeviceId==deviceId||w.DeviceId==e.ActiveDeviceId)Put(c,t,"workspace",id,w with{Retired=true});
            foreach(var id in new[]{e.ActiveDeviceId,deviceId})
                if(id is not null && Get<DeviceRecord>(c,t,"device",id) is{} existing)
                {Put(c,t,"device",id,existing with{CurrentWorkspaceId=null}); BumpGeneration(c,t,id);}
        }
        Put(c,t,"employee",employeeId,e with{ActiveDeviceId=deviceId});return true;
    }
    public Task<bool> ActivateDeviceAsync(string employeeId,string deviceId)=>Task.FromResult(Tx((c,t)=>Activate(c,t,employeeId,deviceId)));
    public Task RevokeDeviceAsync(string id)
    {
        Tx((c,t)=>{if(Get<DeviceRecord>(c,t,"device",id) is{} d)Put(c,t,"device",id,d with{Revoked=true});BumpGeneration(c,t,id);return true;});
        return Task.CompletedTask;
    }
    public Task RegisterWorkspaceAsync(WorkspaceRecord w)=>RegisterWorkspaceSetAsync(w.DeviceId,w.EmployeeId,[w],w.WorkspaceId);
    public Task RegisterWorkspaceSetAsync(string deviceId,string employeeId,IReadOnlyList<WorkspaceRecord> snapshot,string? selectedWorkspaceId)
    {
        var incoming=WorkspaceSnapshots.Validate(deviceId,employeeId,snapshot,selectedWorkspaceId);
        Tx((c,t)=>{
            var d=Get<DeviceRecord>(c,t,"device",deviceId);
            if(d is null||d.EmployeeId!=employeeId||d.Revoked||Get<EmployeeRecord>(c,t,"employee",employeeId) is not{Active:true})
                throw new UnauthorizedAccessException();
            foreach(var w in incoming)WorkspaceSnapshots.ValidateExisting(w,Get<WorkspaceRecord>(c,t,"workspace",w.WorkspaceId));
            var ids=incoming.Select(w=>w.WorkspaceId).ToHashSet(StringComparer.Ordinal);
            foreach(var (id,w) in All<WorkspaceRecord>(c,t,"workspace"))
                if(w.DeviceId==deviceId&&!ids.Contains(id))Put(c,t,"workspace",id,w with{Retired=true});
            foreach(var w in incoming)Put(c,t,"workspace",w.WorkspaceId,w);
            Put(c,t,"device",deviceId,d with{CurrentWorkspaceId=selectedWorkspaceId});return true;
        });
        return Task.CompletedTask;
    }
    public Task<WorkspaceRecord?> GetWorkspaceAsync(string id)=>Task.FromResult(Read(c=>Get<WorkspaceRecord>(c,null,"workspace",id)));
    private static string OpKey(string workspace,string operation)=>workspace+"\n"+operation;
    public Task<OperationRecord?> GetOperationAsync(string workspace,string operation)=>Task.FromResult(Read(c=>Get<OperationRecord>(c,null,"operation",OpKey(workspace,operation))));
    public Task<bool> ReserveOperationAsync(OperationRecord record)=>Task.FromResult(Tx((c,t)=>{
        var key=OpKey(record.WorkspaceId,record.OperationId);
        if(Get<OperationRecord>(c,t,"operation",key) is not null)return false;
        Put(c,t,"operation",key,record with{Receipt=null});return true;
    }));
    public Task CompleteOperationAsync(string workspace,string operation,string status,JsonObject? receipt)
    {
        Tx((c,t)=>{
            var key=OpKey(workspace,operation);var current=Get<OperationRecord>(c,t,"operation",key);
            if(current is null||current.Status is "completed" or "failed"||status is not("completed" or "failed" or "outcome_unknown"))return false;
            var safe=new JsonObject();
            if(receipt is not null)foreach(var field in receipt)
                if(ReceiptFields.Contains(field.Key))safe[field.Key]=field.Value?.DeepClone();
            Put(c,t,"operation",key,current with{Status=status,Receipt=safe});return true;
        });return Task.CompletedTask;
    }

    public Task<string> CreateInvitationAsync(string employeeId,DateTimeOffset expiresAt)
    {
        if(employeeId.Length is <1 or >64||employeeId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('-' or '_')))
            throw new ArgumentException("직원 식별자는 영문/숫자/-/_ 1~64자입니다.");
        var token=SecretValues.NewSecret();
        Tx((c,t)=>{
            Allow(c,t,employeeId,"local:"+employeeId);
            foreach(var (id,existing) in All<InvitationRecord>(c,t,"invite"))
                if(existing.EmployeeId==employeeId&&existing.UsedDeviceId is null)Remove(c,t,"invite",id);
            Put(c,t,"invite",SecretValues.Hash(token),new InvitationRecord(employeeId,expiresAt));return true;
        });
        return Task.FromResult(token);
    }
    public Task<EnrollmentResponse> AcceptInvitationAsync(EnrollmentRequest request)
    {
        if(!SecretValues.IsSecret(request.Invitation)||!SecretValues.IsId(request.DeviceId)||!SecretValues.IsSecret(request.DeviceSecret)
            ||string.IsNullOrWhiteSpace(request.DeviceName)||request.DeviceName.Length>128||request.DeviceName.Any(char.IsControl))
            throw new UnauthorizedAccessException();
        return Task.FromResult(Tx((c,t)=>{
            var hash=SecretValues.Hash(request.Invitation);var invite=Get<InvitationRecord>(c,t,"invite",hash);
            if(invite is null||invite.ExpiresAt<=DateTimeOffset.UtcNow||Get<EmployeeRecord>(c,t,"employee",invite.EmployeeId) is not{Active:true})
                throw new UnauthorizedAccessException();
            if(invite.UsedDeviceId is not null)
            {
                var d=Auth(c,t,request.DeviceId,request.DeviceSecret);
                if(invite.UsedDeviceId!=request.DeviceId||d is null||d.EmployeeId!=invite.EmployeeId
                    ||Get<EmployeeRecord>(c,t,"employee",invite.EmployeeId)?.ActiveDeviceId!=request.DeviceId)
                    throw new UnauthorizedAccessException();
                return new EnrollmentResponse(d.DeviceId,d.EmployeeId);
            }
            if(Get<DeviceRecord>(c,t,"device",request.DeviceId) is not null)throw new UnauthorizedAccessException();
            Put(c,t,"device",request.DeviceId,new DeviceRecord(request.DeviceId,invite.EmployeeId,request.DeviceName,CredentialHash.Hash(request.DeviceSecret),false));
            if(!Activate(c,t,invite.EmployeeId,request.DeviceId))throw new UnauthorizedAccessException();
            Put(c,t,"invite",hash,invite with{UsedDeviceId=request.DeviceId});
            return new EnrollmentResponse(request.DeviceId,invite.EmployeeId);
        }));
    }
    public Task<PairCodeResponse> CreatePairCodeAsync(string deviceId,string secret)
    {
        var code=Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var expires=DateTimeOffset.UtcNow.AddMinutes(5);
        Tx((c,t)=>{
            var d=Auth(c,t,deviceId,secret);
            if(d is null||Get<EmployeeRecord>(c,t,"employee",d.EmployeeId)?.ActiveDeviceId!=deviceId)throw new UnauthorizedAccessException();
            foreach(var (id,pair) in All<PairRecord>(c,t,"pair"))
                if(pair.DeviceId==deviceId||pair.ExpiresAt<=DateTimeOffset.UtcNow)Remove(c,t,"pair",id);
            Put(c,t,"pair",SecretValues.Hash(code),new PairRecord(deviceId,expires));return true;
        });
        return Task.FromResult(new PairCodeResponse(code,expires));
    }
    public Task<LocalLink?> RedeemPairCodeAsync(string value)
    {
        var code=value.Replace("-","",StringComparison.Ordinal).Replace(" ","",StringComparison.Ordinal).ToUpperInvariant();
        if(code.Length!=24||!code.All(Uri.IsHexDigit))return Task.FromResult<LocalLink?>(null);
        return Task.FromResult(Tx<LocalLink?>((c,t)=>{
            var hash=SecretValues.Hash(code);var p=Get<PairRecord>(c,t,"pair",hash);
            if(p is null||p.ExpiresAt<=DateTimeOffset.UtcNow)return null;
            Remove(c,t,"pair",hash);
            var d=Get<DeviceRecord>(c,t,"device",p.DeviceId);
            var e=d is null?null:Get<EmployeeRecord>(c,t,"employee",d.EmployeeId);
            if(d is null||d.Revoked||e is not{Active:true}||e.ActiveDeviceId!=d.DeviceId)return null;
            return new LocalLink(d.EmployeeId,d.DeviceId,BumpGeneration(c,t,d.DeviceId));
        }));
    }
    private static long BumpGeneration(SqliteConnection c,SqliteTransaction t,string deviceId)
    {
        var next=checked((Get<GenerationRecord>(c,t,"generation",deviceId)?.Value??0)+1);
        Put(c,t,"generation",deviceId,new GenerationRecord(next));return next;
    }
    public Task<bool> IsLinkCurrentAsync(LocalLink link)=>Task.FromResult(Read(c=>{
        var e=Get<EmployeeRecord>(c,null,"employee",link.EmployeeId);var d=Get<DeviceRecord>(c,null,"device",link.DeviceId);
        return e is{Active:true}&&e.ActiveDeviceId==link.DeviceId&&d is{Revoked:false}&&d.EmployeeId==link.EmployeeId
            &&Get<GenerationRecord>(c,null,"generation",link.DeviceId)?.Value==link.Generation;
    }));
    public Task UnlinkAsync(string deviceId)
    {Tx((c,t)=>{BumpGeneration(c,t,deviceId);return true;});return Task.CompletedTask;}
    public Task<IReadOnlyList<DeviceRecord>> ListDevicesAsync()=>Task.FromResult<IReadOnlyList<DeviceRecord>>(Read(c=>All<DeviceRecord>(c,null,"device").Select(x=>x.Value).ToArray()));
}
