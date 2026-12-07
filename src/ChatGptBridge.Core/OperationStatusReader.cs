using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using Microsoft.Data.Sqlite;

namespace ChatGptBridge.Core;

/// <summary>Reads owned operation receipts without opening a project root or enabling file access.</summary>
public sealed class OperationStatusReader : IBridgeFileService
{
    private readonly string deviceId;
    private readonly string journalPath;
    public OperationStatusReader(string deviceId, string stateDirectory)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) throw new ArgumentException("Device ID is required.", nameof(deviceId));
        this.deviceId = deviceId;
        journalPath = Path.Combine(Path.GetFullPath(stateDirectory), "operations.sqlite");
    }

    public Task<ToolResult> ExecuteAsync(string tool, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tool != "get_operation_status") return Task.FromResult(ToolResult.Fail("UNKNOWN_TOOL", "Only operation status is available."));
        try
        {
            var workspace = arguments["workspace_id"]?.GetValue<string>();
            var operation = arguments["operation_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(operation))
                return Task.FromResult(ToolResult.Fail("INVALID_ARGUMENT", "Workspace and operation IDs are required."));
            if (!File.Exists(journalPath)) return Task.FromResult(NotFound());
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = journalPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            // A receipt belongs to the authenticated device AND a previously bound workspace.
            command.CommandText = "SELECT o.result FROM operations o JOIN workspace_roots r ON r.device=o.device AND r.workspace=o.workspace WHERE o.device=$d AND o.workspace=$w AND o.operation=$o";
            command.Parameters.AddWithValue("$d", deviceId); command.Parameters.AddWithValue("$w", workspace); command.Parameters.AddWithValue("$o", operation);
            using var reader = command.ExecuteReader();
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.Read()) return Task.FromResult(NotFound());
            var original = reader.IsDBNull(0)
                ? ToolResult.Fail("OUTCOME_UNKNOWN", "The operation was interrupted. Inspect the file and recovery backup before taking further action.")
                : JsonSerializer.Deserialize<ToolResult>(reader.GetString(0), BridgeJson.Options)!;
            return Task.FromResult(Receipt(workspace, operation, original));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        { return Task.FromResult(ToolResult.Fail("REQUEST_FAILED", "The operation journal could not be read safely.")); }
    }

    private static ToolResult NotFound() => ToolResult.Fail("OPERATION_NOT_FOUND", "No operation belongs to this device and workspace.");
    internal static ToolResult Receipt(string workspace, string operation, ToolResult original)
    {
        var data = new JsonObject { ["workspace_id"] = workspace, ["operation_id"] = operation, ["status"] = OperationJournal.Status(original) };
        if (original.Data?["sha256"] is JsonNode hash) data["sha256"] = hash.DeepClone();
        if (original.Data?["verified"] is JsonNode verified) data["verified"] = verified.DeepClone();
        if (original.ErrorCode != null) data["error_code"] = original.ErrorCode;
        return new(original.IsError, original.ErrorCode, original.Message, data);
    }
}
