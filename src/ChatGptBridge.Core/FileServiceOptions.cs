namespace ChatGptBridge.Core;

public sealed class FileServiceOptions
{
    public required string Root { get; init; }
    public required string StateDirectory { get; init; }
    public required string WorkspaceId { get; init; }
    public required string DeviceId { get; init; }
    public bool WritesEnabled { get; init; }
    /// <summary>Local administrators may lower these ceilings; transport output stays independently bounded.</summary>
    public int MaxReadFileBytes { get; init; } = ChatGptBridge.Contracts.BridgeProtocol.MaxReadFileBytes;
    public int MaxWriteFileBytes { get; init; } = ChatGptBridge.Contracts.BridgeProtocol.MaxWriteFileBytes;
    public long MaxBackupBytes { get; init; } = 4L * 1024 * 1024 * 1024;
    /// <summary>Only for automated portable fixtures. Never enable on deployed agents.</summary>
    public bool AllowUnsupportedPlatformForTests { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
