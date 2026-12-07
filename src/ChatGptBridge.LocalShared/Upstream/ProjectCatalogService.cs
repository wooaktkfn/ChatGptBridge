using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using ChatGptBridge.Core;

namespace ChatGptBridge.Client;

/// <summary>Routes explicit workspace requests to independently confined project services.</summary>
public sealed class ProjectCatalogService : IBridgeFileService, IDisposable
{
    private readonly Dictionary<string, Entry> projects = new(StringComparer.Ordinal);
    private readonly OperationStatusReader history;
    private readonly string? selectedWorkspaceId;
    private volatile bool enabled, paused = true, disposed;

    public ProjectCatalogService(ClientSettings settings, string deviceId, string stateDirectory,
        Func<FileServiceOptions, BridgeFileService>? serviceFactory = null)
    {
        history = new(deviceId, stateDirectory);
        selectedWorkspaceId = settings.SelectedWorkspaceId ?? settings.WorkspaceId;
        var createService = serviceFactory ?? (options => new BridgeFileService(options));
        try
        {
            foreach (var project in settings.GetProjects())
            {
                BridgeFileService? service = null; ToolResult? unavailable = null;
                try
                {
                    service = createService(new() { Root = project.ProjectRoot, StateDirectory = stateDirectory, WorkspaceId = project.WorkspaceId, DeviceId = deviceId, WritesEnabled = false });
                    service.SetAccess(false, true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                { unavailable = ToolResult.Fail("STORAGE_UNAVAILABLE", "Protected project storage could not be opened."); }
                projects.Add(project.WorkspaceId, new(project, service, unavailable));
            }
        }
        catch { Dispose(); throw; }
    }

    public void SetAccess(bool enabled, bool paused)
    {
        this.enabled = enabled; this.paused = paused;
        foreach (var entry in projects.Values) entry.Service?.SetAccess(enabled && entry.Project.WritesEnabled, paused);
    }

    public async Task<ToolResult> ExecuteAsync(string tool, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (disposed) return ToolResult.Fail("UNAVAILABLE", "Project catalog has stopped.");
        if (tool == "get_operation_status") return await history.ExecuteAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
        if (tool == "list_projects")
        {
            var list = new JsonArray();
            foreach (var entry in projects.Values)
            {
                var status = await Info(entry, cancellationToken).ConfigureAwait(false);
                var item = new JsonObject { ["workspace_id"] = entry.Project.WorkspaceId, ["name"] = entry.Project.Name,
                    ["projectRoot"] = entry.Project.ProjectRoot, ["writesEnabled"] = enabled && entry.Project.WritesEnabled,
                    ["paused"] = paused, ["available"] = !status.IsError, ["selected"] = entry.Project.WorkspaceId == selectedWorkspaceId };
                if (status.ErrorCode != null) item["error_code"] = status.ErrorCode;
                list.Add(item);
            }
            return ToolResult.Ok(new() { ["projects"] = list, ["paused"] = paused });
        }
        string? workspace;
        try { workspace = arguments["workspace_id"]?.GetValue<string>(); }
        catch (InvalidOperationException) { return ToolResult.Fail("INVALID_ARGUMENT", "Workspace ID must be a string."); }
        if (tool == "project_info" && string.IsNullOrWhiteSpace(workspace))
        {
            if (projects.Count == 0) return ToolResult.Fail("NO_PROJECTS", "No local projects are registered.");
            if (projects.Count > 1) return ToolResult.Fail("PROJECT_SELECTION_REQUIRED", "Choose a workspace from list_projects and provide its workspace_id.");
            workspace = projects.Keys.Single();
        }
        if (string.IsNullOrWhiteSpace(workspace)) return ToolResult.Fail("INVALID_ARGUMENT", "Workspace ID is required.");
        if (!projects.TryGetValue(workspace, out var target)) return ToolResult.Fail("WORKSPACE_CHANGED", "Choose a registered workspace from list_projects.");
        if (tool == "project_info") return await Info(target, cancellationToken).ConfigureAwait(false);
        if (target.Unavailable != null) return target.Unavailable;
        return await target.Service!.ExecuteAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ToolResult> Info(Entry entry, CancellationToken cancellationToken)
    {
        if (entry.Unavailable != null) return entry.Unavailable;
        var result = await entry.Service!.ExecuteAsync("project_info", new(), cancellationToken).ConfigureAwait(false);
        if (!result.IsError) result.Data!["name"] = entry.Project.Name;
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var entry in projects.Values) { entry.Service?.SetAccess(false, true); entry.Service?.Dispose(); }
    }
    private sealed record Entry(RegisteredProject Project, BridgeFileService? Service, ToolResult? Unavailable);
}
