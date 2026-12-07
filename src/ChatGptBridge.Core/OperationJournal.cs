using System.Text.Json;
using ChatGptBridge.Contracts;
using Microsoft.Data.Sqlite;
namespace ChatGptBridge.Core;
internal sealed class OperationJournal : IDisposable
{
    private readonly SqliteConnection db;
    public OperationJournal(string state)
    {
        db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(state,"operations.sqlite"),Pooling=false}.ToString());db.Open();
        Run("""
            PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS operations(device TEXT NOT NULL,workspace TEXT NOT NULL,operation TEXT NOT NULL,digest TEXT NOT NULL,state TEXT NOT NULL,result TEXT,PRIMARY KEY(device,workspace,operation));
            CREATE TABLE IF NOT EXISTS workspace_roots(device TEXT NOT NULL,workspace TEXT NOT NULL,path TEXT NOT NULL,identity TEXT NOT NULL,PRIMARY KEY(device,workspace));
            CREATE TABLE IF NOT EXISTS audit(device TEXT NOT NULL,workspace TEXT NOT NULL,operation TEXT NOT NULL,tool TEXT NOT NULL,relative_path TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,status TEXT NOT NULL,backup_file TEXT,before_sha256 TEXT,after_sha256 TEXT,error_code TEXT,PRIMARY KEY(device,workspace,operation));
            """);
        // A persisted in-progress row is intentionally NOT replayed after restart.
    }
    public void BindRoot(string device,string workspace,string path,string identity)
    {
        using var tx=db.BeginTransaction();
        using(var create=db.CreateCommand()) {create.Transaction=tx;create.CommandText="INSERT OR IGNORE INTO workspace_roots(device,workspace,path,identity) VALUES($d,$w,$p,$i)";create.Parameters.AddWithValue("$d",device);create.Parameters.AddWithValue("$w",workspace);create.Parameters.AddWithValue("$p",path);create.Parameters.AddWithValue("$i",identity);create.ExecuteNonQuery();}
        using(var query=db.CreateCommand()) {query.Transaction=tx;query.CommandText="SELECT path,identity FROM workspace_roots WHERE device=$d AND workspace=$w";query.Parameters.AddWithValue("$d",device);query.Parameters.AddWithValue("$w",workspace);using var reader=query.ExecuteReader();if(!reader.Read()||!reader.GetString(0).Equals(path,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||reader.GetString(1)!=identity)throw new FilePolicyException("ROOT_CHANGED","The saved project identity changed. Explicitly select the project again to create a new workspace.");}
        tx.Commit();
    }
    private void Run(string sql) {using var cmd=db.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();}
    public (string Digest, ToolResult Result)? Find(string device,string workspace,string operation)
    {
        using var cmd=Command("SELECT digest,result FROM operations WHERE device=$d AND workspace=$w AND operation=$o",device,workspace,operation);using var reader=cmd.ExecuteReader();if(!reader.Read()) return null;
        return (reader.GetString(0),reader.IsDBNull(1)?ToolResult.Fail("OUTCOME_UNKNOWN","The operation was interrupted. Inspect the file and recovery backup before taking further action."):JsonSerializer.Deserialize<ToolResult>(reader.GetString(1),BridgeJson.Options)!);
    }
    public void Begin(string device,string workspace,string operation,string digest,string tool,string relativePath,DateTimeOffset now)
    {
        using var tx=db.BeginTransaction();
        using(var cmd=Command("INSERT INTO operations(device,workspace,operation,digest,state) VALUES($d,$w,$o,$h,'IN_PROGRESS')",device,workspace,operation)){cmd.Transaction=tx;cmd.Parameters.AddWithValue("$h",digest);cmd.ExecuteNonQuery();}
        using(var audit=Command("INSERT INTO audit(device,workspace,operation,tool,relative_path,created_at,updated_at,status) VALUES($d,$w,$o,$t,$p,$n,$n,'in_progress')",device,workspace,operation)){audit.Transaction=tx;audit.Parameters.AddWithValue("$t",tool);audit.Parameters.AddWithValue("$p",relativePath);audit.Parameters.AddWithValue("$n",now.ToString("O"));audit.ExecuteNonQuery();}
        tx.Commit();
    }
    public void BackupVerified(string device,string workspace,string operation,string backupFile,string beforeHash,string afterHash,DateTimeOffset now)
    {
        using var cmd=Command("UPDATE audit SET backup_file=$b,before_sha256=$before,after_sha256=$after,updated_at=$n WHERE device=$d AND workspace=$w AND operation=$o",device,workspace,operation);cmd.Parameters.AddWithValue("$b",backupFile);cmd.Parameters.AddWithValue("$before",beforeHash);cmd.Parameters.AddWithValue("$after",afterHash);cmd.Parameters.AddWithValue("$n",now.ToString("O"));cmd.ExecuteNonQuery();
    }
    public void Complete(string device,string workspace,string operation,ToolResult result,DateTimeOffset now)
    {
        using var tx=db.BeginTransaction();
        using(var cmd=Command("UPDATE operations SET state=$s,result=$r WHERE device=$d AND workspace=$w AND operation=$o",device,workspace,operation)){cmd.Transaction=tx;cmd.Parameters.AddWithValue("$s",result.IsError?result.ErrorCode!:"COMPLETED");cmd.Parameters.AddWithValue("$r",JsonSerializer.Serialize(result,BridgeJson.Options));cmd.ExecuteNonQuery();}
        using(var audit=Command("UPDATE audit SET status=$s,error_code=$e,after_sha256=COALESCE($h,after_sha256),updated_at=$n WHERE device=$d AND workspace=$w AND operation=$o",device,workspace,operation)){audit.Transaction=tx;audit.Parameters.AddWithValue("$s",Status(result));audit.Parameters.AddWithValue("$e",(object?)result.ErrorCode??DBNull.Value);audit.Parameters.AddWithValue("$h",(object?)result.Data?["sha256"]?.GetValue<string>()??DBNull.Value);audit.Parameters.AddWithValue("$n",now.ToString("O"));audit.ExecuteNonQuery();}
        tx.Commit();
    }
    internal static string Status(ToolResult result)=>result.ErrorCode=="OUTCOME_UNKNOWN"?"outcome_unknown":result.IsError?"failed":"completed";
    private SqliteCommand Command(string sql,string device,string workspace,string operation) {var cmd=db.CreateCommand();cmd.CommandText=sql;cmd.Parameters.AddWithValue("$d",device);cmd.Parameters.AddWithValue("$w",workspace);cmd.Parameters.AddWithValue("$o",operation);return cmd;}
    public void Dispose()=>db.Dispose();
}
