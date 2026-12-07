using System.Text.Json.Nodes;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class ExplorationLifetimeTests
{
    [WindowsFact] public async Task AbandonedSearchReleasesProtectedFileWhenCursorExpiresWithoutAnotherRequest()
    {
        var home = Path.Combine(Path.GetTempPath(), "cgb-cursor-lifetime-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(home, "project");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "large.txt");
        File.WriteAllText(path, new string('x', 5 * 1024 * 1024));
        var clock = new ManualClock();
        try
        {
            using var service = new BridgeFileService(new() { Root = root, StateDirectory = Path.Combine(home, "state"), WorkspaceId = "w", DeviceId = "d", TimeProvider = clock });
            var result = await service.ExecuteAsync("search_text", new() { ["workspace_id"] = "w", ["query"] = "not-present", ["pattern"] = "large.txt" });
            Assert.False(result.IsError, result.ErrorCode);
            Assert.NotNull(result.Data!["cursor"]);
            Assert.Throws<IOException>(() => { using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read); });
            Assert.NotNull(clock.Timer);
            clock.Now += TimeSpan.FromMinutes(16);
            clock.Timer!.Fire();
            using var unlocked = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        }
        finally { Directory.Delete(home, true); }
    }

    private sealed class ManualClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        internal ManualTimer? Timer;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => Timer = new(callback, state);
    }
    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool disposed;
        internal void Fire() { if (!disposed) callback(state); }
        public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
        public void Dispose() => disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
