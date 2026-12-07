using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class LargeFileTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "cgb-large-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeFileService service;
    private string Root => Path.Combine(home, "project");
    private string State => Path.Combine(home, "state");
    public LargeFileTests()
    {
        Directory.CreateDirectory(Root);
        service = new(new() { Root = Root, StateDirectory = State, WorkspaceId = "w", DeviceId = "d", WritesEnabled = true, AllowUnsupportedPlatformForTests = true });
    }
    private Task<ToolResult> Call(string tool, params (string, object?)[] fields)
    {
        var args = new JsonObject { ["workspace_id"] = "w" };
        foreach (var (key, value) in fields) args[key] = JsonSerializer.SerializeToNode(value);
        return service.ExecuteAsync(tool, args);
    }
    private Task<ToolResult> Replace(JsonObject read, string oldText, string newText, string op = "edit") => Call("replace_text", ("path", "large.txt"), ("expected_sha256", read["sha256"]!.GetValue<string>()), ("read_receipt", read["read_receipt"]!.GetValue<string>()), ("old_text", oldText), ("new_text", newText), ("operation_id", op));

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    public async Task OverTenMiBSnapshotChunksConcatenateAndPartialReceiptEditsExactBytes(string encoding)
    {
        Encoding codec = encoding switch { "utf-16le" => new UnicodeEncoding(false, true, true), "utf-16be" => new UnicodeEncoding(true, true, true), _ => new UTF8Encoding(true, true) };
        var text = string.Concat(Enumerable.Repeat("한국😀 abc\r\n", 750000)) + "unique-target\r\n끝";
        var original = codec.GetPreamble().Concat(codec.GetBytes(text)).ToArray();
        Assert.True(original.Length > 10 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(Root, "large.txt"), original);
        var first = await Call("read_file", ("path", "large.txt"));
        Assert.False(first.IsError, first.ErrorCode);
        var data = first.Data!;
        Assert.True(data["has_more"]!.GetValue<bool>());
        Assert.Equal(original.LongLength, data["size_bytes"]!.GetValue<long>());
        var hash = Convert.ToHexStringLower(SHA256.HashData(original));
        Assert.Equal(hash, data["sha256"]!.GetValue<string>());
        var joined = new StringBuilder(data["content"]!.GetValue<string>());
        while (data["next_cursor"] is not null)
        {
            var next = await Call("read_file_range", ("path", "large.txt"), ("cursor", data["next_cursor"]!.GetValue<string>()), ("max_bytes", 131072));
            Assert.False(next.IsError, next.ErrorCode);
            data = next.Data!;
            Assert.Equal(hash, data["sha256"]!.GetValue<string>());
            Assert.True(Encoding.UTF8.GetByteCount(data["content"]!.GetValue<string>()) <= 131072);
            joined.Append(data["content"]!.GetValue<string>());
        }
        Assert.Equal(text, joined.ToString());
        var result = await Replace(data, "unique-target", "수정😀");
        Assert.False(result.IsError, result.ErrorCode);
        var expected = codec.GetPreamble().Concat(codec.GetBytes(text.Replace("unique-target", "수정😀", StringComparison.Ordinal))).ToArray();
        Assert.Equal(expected, File.ReadAllBytes(Path.Combine(Root, "large.txt")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(State, "backups"), "*.bak"))));
        var duplicate = await Replace(data, "unique-target", "수정😀");
        Assert.Equal(result.Data!.ToJsonString(), duplicate.Data!.ToJsonString());
    }

    [Fact] public async Task LineRangesAndMinifiedUnicodeAreBoundedAndComplete()
    {
        File.WriteAllText(Path.Combine(Root, "large.txt"), "first\r\n둘째😀\r\nthird\n" + string.Concat(Enumerable.Repeat("😀한", 100000)));
        var range = await Call("read_file_range", ("path", "large.txt"), ("start_line", 2), ("line_count", 1), ("max_bytes", 1024));
        Assert.False(range.IsError, range.ErrorCode);
        Assert.Equal("둘째😀\r\n", range.Data!["content"]!.GetValue<string>());
        var next = await Call("read_file_range", ("path", "large.txt"), ("cursor", range.Data["next_cursor"]!.GetValue<string>()), ("max_bytes", 1024));
        Assert.False(next.IsError, next.ErrorCode);
        Assert.StartsWith("third\n", next.Data!["content"]!.GetValue<string>());
        Assert.True(Encoding.UTF8.GetByteCount(next.Data["content"]!.GetValue<string>()) <= 1024);
    }

    [Fact] public async Task ChangedFileRejectsContinuationAndPartialReceiptEdit()
    {
        File.WriteAllText(Path.Combine(Root, "large.txt"), new string('a', 2 * 1024 * 1024));
        var read = (await Call("read_file", ("path", "large.txt"))).Data!;
        File.AppendAllText(Path.Combine(Root, "large.txt"), "changed");
        Assert.Equal("HASH_MISMATCH", (await Call("read_file_range", ("path", "large.txt"), ("cursor", read["next_cursor"]!.GetValue<string>()))).ErrorCode);
        Assert.Equal("HASH_MISMATCH", (await Replace(read, "unique", "new")).ErrorCode);
    }

    [Fact] public async Task InvalidSuffixAndOversizeNeverIssueReceipt()
    {
        var path = Path.Combine(Root, "large.txt");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(new string('a', 2 * 1024 * 1024)).Concat(new byte[] { 0xff }).ToArray());
        var invalid = await Call("read_file", ("path", "large.txt"));
        Assert.Equal("UNSUPPORTED_ENCODING", invalid.ErrorCode);
        Assert.Null(invalid.Data);
        using (var file = new FileStream(path, FileMode.Create)) file.SetLength(128L * 1024 * 1024 + 1);
        Assert.Equal("FILE_TOO_LARGE", (await Call("read_file", ("path", "large.txt"))).ErrorCode);
    }

    [Fact] public async Task OldBackupDoesNotBlockNextEdit()
    {
        File.WriteAllText(Path.Combine(Root, "large.txt"), "first");
        var read = (await Call("read_file", ("path", "large.txt"))).Data!;
        Assert.False((await Replace(read, "first", "second")).IsError);
        foreach (var file in Directory.GetFiles(Path.Combine(State, "backups"))) File.SetCreationTimeUtc(file, DateTime.UtcNow.AddDays(-40));
        read = (await Call("read_file", ("path", "large.txt"))).Data!;
        var result = await Replace(read, "second", "third", "second-edit");
        Assert.False(result.IsError, result.ErrorCode);
    }

    [Fact] public async Task CancelledReadDoesNotContinueAndWholePayloadIsBounded()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync("read_file", new() { ["workspace_id"] = "w", ["path"] = "large.txt" }, cancel.Token));
        var result = await Call("create_file", ("path", "large.txt"), ("content", new string('x', 131073)), ("operation_id", "big-body"));
        Assert.Equal("PAYLOAD_TOO_LARGE", result.ErrorCode);
        Assert.False(File.Exists(Path.Combine(Root, "large.txt")));
    }

    [Fact] public async Task ReadOnlyCeilingAndEditableCeilingAreIndependent()
    {
        var path = Path.Combine(Root, "large.txt");
        using (var output = new FileStream(path, FileMode.Create))
        {
            var block = Enumerable.Repeat((byte)'x', 65536).ToArray();
            for (var i = 0; i < 512; i++) output.Write(block);
            output.WriteByte((byte)'!');
        }
        var read = await Call("read_file", ("path", "large.txt"));
        Assert.False(read.IsError, read.ErrorCode);
        Assert.Equal("FILE_TOO_LARGE", (await Replace(read.Data!, "!", "end")).ErrorCode);
        Assert.Equal(32L * 1024 * 1024 + 1, new FileInfo(path).Length);
        Assert.False(Directory.Exists(Path.Combine(State, "backups")));
    }

    [Fact] public async Task Utf8BoundaryLineSeekAndChunkMetadataAreExact()
    {
        var content = new string('x', 32767) + "😀\r\n한국\nlast";
        File.WriteAllText(Path.Combine(Root, "large.txt"), content, new UTF8Encoding(true));
        var line = await Call("read_file_range", ("path", "large.txt"), ("start_line", 2), ("line_count", 1));
        Assert.False(line.IsError, line.ErrorCode);
        Assert.Equal("한국\n", line.Data!["content"]!.GetValue<string>());
        Assert.Equal(3 + Encoding.UTF8.GetByteCount(content[..content.IndexOf("한국", StringComparison.Ordinal)]), line.Data["start_byte"]!.GetValue<long>());
        var small = await Call("read_file_range", ("path", "large.txt"), ("start_line", 1), ("max_bytes", 32768), ("line_count", 10));
        Assert.False(small.IsError, small.ErrorCode);
        Assert.Equal(new string('x', 32767), small.Data!["content"]!.GetValue<string>());
        var next = await Call("read_file_range", ("path", "large.txt"), ("cursor", small.Data["next_cursor"]!.GetValue<string>()), ("max_bytes", 4));
        Assert.False(next.IsError, next.ErrorCode);
        Assert.Equal("😀", next.Data!["content"]!.GetValue<string>());
        Assert.Equal(small.Data["end_byte"]!.GetValue<long>(), next.Data["start_byte"]!.GetValue<long>());
        Assert.Equal("INVALID_ARGUMENT", (await Call("read_file_range", ("path", "large.txt"), ("max_bytes", 3))).ErrorCode);
    }

    [Fact] public async Task BackupCapacityFailureIsActionableAndPreservesOriginal()
    {
        File.WriteAllText(Path.Combine(Root, "large.txt"), "original");
        using var limited = new BridgeFileService(new() { Root = Root, StateDirectory = Path.Combine(home, "limited-state"), WorkspaceId = "limited", DeviceId = "d", WritesEnabled = true, MaxReadFileBytes = 1024, MaxWriteFileBytes = 1024, MaxBackupBytes = 4096, AllowUnsupportedPlatformForTests = true });
        var read = await limited.ExecuteAsync("read_file", new() { ["workspace_id"] = "limited", ["path"] = "large.txt" });
        Assert.False(read.IsError, read.ErrorCode);
        var result = await limited.ExecuteAsync("replace_text", new() { ["workspace_id"] = "limited", ["path"] = "large.txt", ["old_text"] = "original", ["new_text"] = "changed", ["expected_sha256"] = read.Data!["sha256"]!.DeepClone(), ["read_receipt"] = read.Data["read_receipt"]!.DeepClone(), ["operation_id"] = "full" });
        Assert.Equal("BACKUP_LIMIT", result.ErrorCode);
        Assert.Contains("administrator", result.Message);
        Assert.Equal("original", File.ReadAllText(Path.Combine(Root, "large.txt")));
    }

    [Fact] public async Task StagedContentChangedWhileBackingUpCannotBecomeTheIntendedHash()
    {
        var clock = new HookClock();
        var protectedState = Path.Combine(home, "tamper-state");
        using var checkedService = new BridgeFileService(new() { Root = Root, StateDirectory = protectedState, WorkspaceId = "tamper", DeviceId = "d", WritesEnabled = true, TimeProvider = clock, AllowUnsupportedPlatformForTests = true });
        File.WriteAllText(Path.Combine(Root, "large.txt"), "original");
        var read = await checkedService.ExecuteAsync("read_file", new() { ["workspace_id"] = "tamper", ["path"] = "large.txt" });
        Assert.False(read.IsError, read.ErrorCode);
        var attacked = false;
        clock.Hook = () =>
        {
            if (attacked || !Directory.Exists(Path.Combine(protectedState, "backups")) || !Directory.EnumerateFiles(Path.Combine(protectedState, "backups"), "*.bak").Any()) return;
            var temp = Directory.EnumerateFiles(Root, "cgb-*.tmp").SingleOrDefault();
            if (temp is null) return;
            File.WriteAllText(temp, "tampered");
            attacked = true;
        };
        var result = await checkedService.ExecuteAsync("replace_text", new() { ["workspace_id"] = "tamper", ["path"] = "large.txt", ["old_text"] = "original", ["new_text"] = "intended", ["expected_sha256"] = read.Data!["sha256"]!.DeepClone(), ["read_receipt"] = read.Data["read_receipt"]!.DeepClone(), ["operation_id"] = "staging" });
        Assert.True(attacked);
        Assert.Equal("STAGING_FAILED", result.ErrorCode);
        Assert.Equal("original", File.ReadAllText(Path.Combine(Root, "large.txt")));
    }

    private sealed class HookClock : TimeProvider
    {
        internal Action? Hook;
        public override DateTimeOffset GetUtcNow() { Hook?.Invoke(); return DateTimeOffset.UtcNow; }
    }

    public void Dispose() { service.Dispose(); Directory.Delete(home, true); }
}
