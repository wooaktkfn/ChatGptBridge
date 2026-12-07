using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class PackageInspectionTests
{
    [Theory]
    [InlineData(".zip")]
    [InlineData(".nupkg")]
    [InlineData(".docx")]
    [InlineData(".xlsx")]
    public void ListsMetadataWithoutReturningEntryContents(string extension)
    {
        WithArchive(archive =>
        {
            var entry = archive.CreateEntry("lib/example.dll");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("password=DO_NOT_DISCLOSE");
        }, stream =>
        {
            var result = Inspect(stream, extension);
            Assert.Equal("zip", result["format"]!.GetValue<string>());
            Assert.Equal("inspected", result["status"]!.GetValue<string>());
            Assert.Equal("lib/example.dll", result["entries"]![0]!["name"]!.GetValue<string>());
            Assert.Equal(24, result["entries"]![0]!["length"]!.GetValue<long>());
            Assert.DoesNotContain("DO_NOT_DISCLOSE", result.ToJsonString());
            Assert.True(stream.CanRead);
        });
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("folder/../escape.dll")]
    [InlineData("/root.dll")]
    [InlineData("C:\\root.dll")]
    [InlineData("\\\\server\\share.dll")]
    [InlineData("folder\\..\\escape.dll")]
    [InlineData("file.dll:alternate")]
    public void RejectsUnsafeArchiveNames(string name) => WithArchive(
        archive => archive.CreateEntry(name), stream => AssertFailure(stream, ".zip", "UNSAFE_PACKAGE"));

    [Fact]
    public void RejectsSymbolicLinks() => WithArchive(archive =>
    {
        var entry = archive.CreateEntry("link");
        entry.ExternalAttributes = unchecked((int)0xa1ff0000);
    }, stream => AssertFailure(stream, ".zip", "UNSAFE_PACKAGE"));

    [Fact]
    public void RejectsTooManyEntries() => WithArchive(archive =>
    {
        for (var i = 0; i < 4097; i++) archive.CreateEntry($"entry{i}");
    }, stream => AssertFailure(stream, ".zip", "PACKAGE_LIMIT_EXCEEDED"));

    [Fact]
    public void RejectsCompressionBombs() => WithArchive(archive =>
    {
        using var output = archive.CreateEntry("bomb.bin", CompressionLevel.SmallestSize).Open();
        output.Write(new byte[2 * 1024 * 1024]);
    }, stream => AssertFailure(stream, ".zip", "PACKAGE_LIMIT_EXCEEDED"));

    [Fact]
    public void CorruptZipFailsSafely() => WithFile(Encoding.ASCII.GetBytes("not a zip"),
        stream => AssertFailure(stream, ".zip", "INVALID_PACKAGE"));

    [Fact]
    public void LargeDirectoryReturnsBoundedMetadataAndTotalCount() => WithArchive(archive =>
    {
        for (var i = 0; i < 300; i++) archive.CreateEntry($"{i}-" + new string('a', 900));
    }, stream =>
    {
        var result = Inspect(stream, ".zip");
        Assert.True(result["truncated"]!.GetValue<bool>());
        Assert.Equal(300, result["entry_count"]!.GetValue<int>());
        Assert.True(result["entries"]!.AsArray().Count < 300);
        Assert.True(Encoding.UTF8.GetByteCount(result.ToJsonString()) < 64 * 1024);
    });

    [Fact]
    public void UnsafeNamesAreValidatedAfterOutputIsFull() => WithArchive(archive =>
    {
        for (var i = 0; i < 300; i++) archive.CreateEntry($"{i}-" + new string('a', 900));
        archive.CreateEntry("../escape.dll");
    }, stream => AssertFailure(stream, ".zip", "UNSAFE_PACKAGE"));

    [Fact]
    public void SevenZipIsExplicitlyUnsupported() => WithFile([0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c], stream =>
    {
        var result = Inspect(stream, ".7z");
        Assert.Equal("unsupported", result["status"]!.GetValue<string>());
    });

    [Fact]
    public void PortablePdbReturnsIdentifierWithoutDocumentPaths()
    {
        using var stream = File.OpenRead(Path.ChangeExtension(typeof(PackageInspectionTests).Assembly.Location, ".pdb"));
        var result = Inspect(stream, ".pdb");
        Assert.Equal("portable_pdb", result["format"]!.GetValue<string>());
        Assert.Equal(40, result["id"]!.GetValue<string>().Length);
        Assert.True(result["document_count"]!.GetValue<int>() > 0);
        Assert.DoesNotContain("PackageInspectionTests.cs", result.ToJsonString());
    }

    [Fact]
    public async Task MsiReadsAllowlistedPropertiesWithoutInstalling()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"package-inspection-{Guid.NewGuid():N}.msi");
        try
        {
            Assert.Equal(0u, MsiOpenDatabase(path, new IntPtr(3), out var database));
            try
            {
                Execute("CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) LOCALIZABLE PRIMARY KEY `Property`)");
                Execute("INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductName', 'Test product')");
                Execute("INSERT INTO `Property` (`Property`, `Value`) VALUES ('PASSWORD', 'DO_NOT_DISCLOSE')");
                Assert.Equal(0u, MsiDatabaseCommit(database));
                void Execute(string query)
                {
                    Assert.Equal(0u, MsiDatabaseOpenView(database, query, out var view));
                    try { Assert.Equal(0u, MsiViewExecute(view, 0)); }
                    finally { MsiCloseHandle(view); }
                }
            }
            finally { MsiCloseHandle(database); }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var result = Inspect(stream, ".msi");
            Assert.Equal("Test product", result["properties"]!["ProductName"]!.GetValue<string>());
            Assert.DoesNotContain("DO_NOT_DISCLOSE", result.ToJsonString());
            Assert.True(result["read_only"]!.GetValue<bool>());
            var home=Path.Combine(Path.GetTempPath(),"bridge-msi-service-"+Guid.NewGuid().ToString("N"));
            var root=Path.Combine(home,"project");Directory.CreateDirectory(root);
            try
            {
                File.Copy(path,Path.Combine(root,"package.msi"));
                using var service=new BridgeFileService(new(){Root=root,StateDirectory=Path.Combine(home,"state"),WorkspaceId="w",DeviceId="d"});
                var inspected=await service.ExecuteAsync("inspect_package",new(){["workspace_id"]="w",["path"]="package.msi"});
                Assert.False(inspected.IsError,inspected.ErrorCode);
                Assert.Equal("Test product",inspected.Data!["properties"]!["ProductName"]!.GetValue<string>());
            }
            finally{Directory.Delete(home,true);}
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CancellationIsObservedBeforeParsing() => WithFile([], stream =>
    {
        var failure = Assert.Throws<TargetInvocationException>(() => Inspect(stream, ".zip", new CancellationToken(true)));
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
    });

    private static JsonObject Inspect(FileStream stream, string extension, CancellationToken ct = default)
    {
        var type = typeof(BridgeFileService).Assembly.GetType("ChatGptBridge.Core.PackageInspector");
        Assert.NotNull(type);
        return (JsonObject)type.GetMethod("Inspect", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [stream, extension, ct])!;
    }

    private static void AssertFailure(FileStream stream, string extension, string expected)
    {
        var failure = Assert.Throws<TargetInvocationException>(() => Inspect(stream, extension)).InnerException!;
        Assert.Equal(expected, failure.GetType().GetProperty("Code")!.GetValue(failure));
    }

    private static void WithArchive(Action<ZipArchive> write, Action<FileStream> inspect)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true)) write(archive);
        WithFile(memory.ToArray(), inspect);
    }

    private static void WithFile(byte[] bytes, Action<FileStream> inspect)
    {
        var path = Path.Combine(Path.GetTempPath(), $"package-inspection-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(path, bytes);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            inspect(stream);
        }
        finally { File.Delete(path); }
    }

    [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiDatabaseCommit(uint database);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
