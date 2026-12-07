using System.Text.Json;
using System.Text.Json.Serialization;
using ChatGptBridge.Contracts;

namespace ChatGptBridge.Client;

public sealed record BridgeDeployment
{
    public string GatewayBaseUrl { get; init; } = "";
    public string Authority { get; init; } = "";
    public string NativeClientId { get; init; } = "";
    public string Audience { get; init; } = "";
    public string Scope { get; init; } = "openid profile offline_access bridge:enroll files:read files:write";
    public int NativeLoopbackPort { get; init; } = 43821;
    [JsonIgnore] public Uri GatewayUri => new(GatewayBaseUrl.TrimEnd('/') + "/");
    [JsonIgnore] public string Issuer => Authority.TrimEnd('/') + "/";
    public Uri Endpoint(string path) => new(GatewayUri, path.TrimStart('/'));
    public void Validate()
    {
        var gateway = RequireHttps(GatewayBaseUrl);
        var authority = RequireHttps(Authority);
        if (NativeLoopbackPort is < 1024 or > 65535 || gateway.AbsolutePath != "/" || authority.AbsolutePath != "/" || string.IsNullOrWhiteSpace(NativeClientId)
            || Audience != GatewayBaseUrl.TrimEnd('/') + "/mcp")
            throw new InvalidOperationException("회사 연결 설정을 확인해야 합니다.");
        var scopes = Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains("openid") || !scopes.Contains(BridgeProtocol.EnrollScope))
            throw new InvalidOperationException("회사 로그인 권한 설정을 확인해야 합니다.");
    }
    public static Uri RequireHttps(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query))
            throw new InvalidOperationException("회사 연결 주소는 안전한 HTTPS 주소여야 합니다.");
        return uri;
    }
}

public sealed record ClientSettings
{
    public BridgeDeployment Deployment { get; init; } = new();
    public string ProjectRoot { get; init; } = "";
    public string WorkspaceId { get; init; } = Guid.NewGuid().ToString("N");
    public bool WritesEnabled { get; init; }
    public bool Paused { get; init; }
    public bool StartAtLogin { get; init; }
    public bool EnrollmentRequired { get; init; } = true;
    // Null is the 0.1 singleton schema; an empty catalog is an intentional removal.
    public IReadOnlyList<RegisteredProject>? Projects { get; init; }
    public string? SelectedWorkspaceId { get; init; }

    public IReadOnlyList<RegisteredProject> GetProjects()
    {
        if (Projects is not null) return Array.AsReadOnly(Projects.ToArray());
        if (string.IsNullOrWhiteSpace(ProjectRoot)) return Array.Empty<RegisteredProject>();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(ProjectRoot));
        if (string.IsNullOrWhiteSpace(name)) name = "Project";
        if (name.Length > 80) name = name[..80];
        return Array.AsReadOnly(new[] { new RegisteredProject(WorkspaceId, name, ProjectRoot, WritesEnabled: WritesEnabled) });
    }

    public ClientSettings WithAddedProject(string root, string name, string icon = "folder")
    {
        root = NormalizeRoot(root);
        name = ValidateName(name);
        ValidateIcon(icon);
        var projects = GetProjects().ToList();
        if (projects.Count >= 32) throw new InvalidOperationException("프로젝트는 최대 32개까지 등록할 수 있습니다.");
        ValidateDuplicates(projects, root, name);
        var added = new RegisteredProject(Guid.NewGuid().ToString("N"), name, root, icon);
        projects.Add(added);
        return WithCatalog(projects, added.WorkspaceId);
    }

    public ClientSettings WithSelectedProject(string workspaceId)
    {
        var projects = GetProjects();
        RequireProject(projects, workspaceId);
        return WithCatalog(projects, workspaceId);
    }

    public ClientSettings WithRenamedProject(string workspaceId, string name, string icon)
    {
        name = ValidateName(name);
        ValidateIcon(icon);
        var projects = GetProjects();
        var target = RequireProject(projects, workspaceId);
        ValidateDuplicates(projects.Where(project => project.WorkspaceId != workspaceId), target.ProjectRoot, name);
        return WithCatalog(projects.Select(project => project.WorkspaceId == workspaceId ? project with { Name = name, Icon = icon } : project), SelectionId());
    }

    public ClientSettings WithProjectWrites(string workspaceId, bool enabled)
    {
        var projects = GetProjects();
        RequireProject(projects, workspaceId);
        return WithCatalog(projects.Select(project => project.WorkspaceId == workspaceId ? project with { WritesEnabled = enabled } : project), SelectionId());
    }

    public ClientSettings WithoutProject(string workspaceId)
    {
        var projects = GetProjects();
        RequireProject(projects, workspaceId);
        return WithCatalog(projects.Where(project => project.WorkspaceId != workspaceId), SelectionId());
    }

    public ClientSettings ForNewEnrollment() => ResetProjectGenerations(false) with { Paused = false };

    public ClientSettings ResetProjectGenerations(bool enrollmentRequired)
    {
        var selected = SelectionId();
        string? nextSelection = null;
        var projects = GetProjects().Select(project =>
        {
            var nextId = Guid.NewGuid().ToString("N");
            if (project.WorkspaceId == selected) nextSelection = nextId;
            return project with { WorkspaceId = nextId, WritesEnabled = false };
        }).ToArray();
        return WithCatalog(projects, nextSelection) with { EnrollmentRequired = enrollmentRequired };
    }

    // Retained for 0.1 callers: replacing the selected folder retires only its ID.
    public ClientSettings WithProject(string root)
    {
        root = NormalizeRoot(root);
        var settings = SynchronizeCatalog();
        var projects = settings.GetProjects();
        if (projects.Count == 0)
        {
            var name = Path.GetFileName(root);
            return settings.WithAddedProject(root, string.IsNullOrWhiteSpace(name) ? "Project" : name);
        }
        var selected = RequireProject(projects, settings.WorkspaceId);
        if (string.Equals(selected.ProjectRoot, root, StringComparison.OrdinalIgnoreCase)) return settings;
        ValidateDuplicates(projects.Where(project => project.WorkspaceId != selected.WorkspaceId), root, selected.Name);
        var replacement = selected with { ProjectRoot = root, WorkspaceId = Guid.NewGuid().ToString("N"), WritesEnabled = false };
        return settings.WithCatalog(projects.Select(project => project.WorkspaceId == selected.WorkspaceId ? replacement : project), replacement.WorkspaceId);
    }

    internal ClientSettings SynchronizeCatalog() => WithCatalog(GetProjects(), SelectionId());
    private string? SelectionId() => SelectedWorkspaceId ?? WorkspaceId;
    private ClientSettings WithCatalog(IEnumerable<RegisteredProject> source, string? selectedId)
    {
        var projects = source.ToArray();
        var selected = projects.FirstOrDefault(project => project.WorkspaceId == selectedId) ?? projects.FirstOrDefault();
        return this with
        {
            Projects = Array.AsReadOnly(projects), SelectedWorkspaceId = selected?.WorkspaceId,
            WorkspaceId = selected?.WorkspaceId ?? "", ProjectRoot = selected?.ProjectRoot ?? "",
            WritesEnabled = selected?.WritesEnabled ?? false
        };
    }
    private static RegisteredProject RequireProject(IEnumerable<RegisteredProject> projects, string workspaceId) =>
        projects.FirstOrDefault(project => project.WorkspaceId == workspaceId)
        ?? throw new ArgumentException("등록된 프로젝트를 선택하세요.", nameof(workspaceId));
    private static void ValidateDuplicates(IEnumerable<RegisteredProject> projects, string root, string name)
    {
        foreach (var project in projects)
            if (string.Equals(project.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectRoot)), root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("같은 폴더나 제목의 프로젝트가 이미 등록되어 있습니다.");
    }
    private static string ValidateName(string name)
    {
        name = name?.Trim() ?? "";
        if (name.Length is < 1 or > 80) throw new ArgumentException("프로젝트 제목은 1–80자여야 합니다.", nameof(name));
        if (name.Any(char.IsControl)) throw new ArgumentException("프로젝트 제목에는 제어 문자를 사용할 수 없습니다.", nameof(name));
        return name;
    }
    private static void ValidateIcon(string icon)
    {
        if (icon is not ("folder" or "code" or "model" or "document" or "data" or "tool"))
            throw new ArgumentException("내장 프로젝트 아이콘을 선택하세요.", nameof(icon));
    }
    private static string NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || root.StartsWith("//", StringComparison.Ordinal) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("프로젝트는 로컬 절대 경로여야 합니다.", nameof(root));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }
}

public sealed class SettingsStore(string directory)
{
    public string DirectoryPath { get; } = directory;
    public string SettingsPath => Path.Combine(DirectoryPath, "settings.json");
    public bool DeploymentChanged { get; private set; }
    public ClientSettings Load(string deploymentPath)
    {
        DeploymentChanged = false;
        var deployment = File.Exists(deploymentPath)
            ? JsonSerializer.Deserialize<BridgeDeployment>(File.ReadAllText(deploymentPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new()
            : null;
        if (File.Exists(SettingsPath))
        {
            var previous = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(SettingsPath), BridgeJson.Options) ?? new();
            var migrated = previous.SynchronizeCatalog();
            if (deployment is null || previous.Deployment == deployment)
            {
                if (previous.Projects is null || previous.SelectedWorkspaceId != migrated.SelectedWorkspaceId
                    || previous.ProjectRoot != migrated.ProjectRoot || previous.WorkspaceId != migrated.WorkspaceId
                    || previous.WritesEnabled != migrated.WritesEnabled) Save(migrated);
                return migrated;
            }
            DeploymentChanged = true;
            var updated = migrated.ResetProjectGenerations(true) with { Deployment = deployment };
            Save(updated); return updated;
        }
        var settings = new ClientSettings { Deployment = deployment ?? new() };
        Save(settings);
        return settings;
    }
    public void Save(ClientSettings settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var saved = settings.SynchronizeCatalog();
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved, BridgeJson.Options));
            File.Move(temporary, SettingsPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
