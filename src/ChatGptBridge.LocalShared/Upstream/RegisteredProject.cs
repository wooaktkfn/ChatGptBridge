namespace ChatGptBridge.Client;

public sealed record RegisteredProject(string WorkspaceId, string Name, string ProjectRoot,
    string Icon = "folder", bool WritesEnabled = false);
