using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace ChatGptBridge.Core;

internal static class PackageInspector
{
    private const int MaxEntries = 4096;
    private const long MaxExpandedBytes = 256L * 1024 * 1024;
    private const long MaxEntryBytes = 64L * 1024 * 1024;
    private const int MaxOutputBytes = 60 * 1024;

    // The caller holds the confined file and its parent locks throughout inspection, including MSI's native read-only reopen.
    internal static JsonObject Inspect(FileStream stream, string extension, CancellationToken ct) => InspectConfined(stream,extension,ct,stream.Name);
    internal static JsonObject InspectConfined(FileStream stream, string extension, CancellationToken ct,string confinedPath)
    {
        var timer = Stopwatch.StartNew();
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw Limit();
        }
        Check();
        if (stream.Length > 128L * 1024 * 1024) throw Limit();
        stream.Position = 0;
        try
        {
            return extension.ToLowerInvariant() switch
            {
                ".zip" or ".nupkg" or ".docx" or ".xlsx" => InspectZip(stream, Check),
                ".msi" => InspectMsi(confinedPath, Check),
                ".pdb" => InspectPdb(stream, Check),
                ".7z" => Unsupported("7z", "No bounded built-in 7z parser is available."),
                _ => Unsupported(extension.TrimStart('.'), "Use get_file_info for basic file metadata.")
            };
        }
        catch (InvalidDataException) { throw Invalid(); }
        catch (EndOfStreamException) { throw Invalid(); }
        catch (BadImageFormatException) { throw Invalid(); }
    }

    private static JsonObject InspectZip(FileStream stream, Action check)
    {
        PreflightZip(stream, check);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > MaxEntries) throw Limit();
        var entries = new JsonArray();
        var outputBytes = 0;
        var truncated = false;
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            check();
            var name = entry.FullName;
            var normalized = name.Replace('\\', '/');
            if (name.Length == 0 || name.Length > 1024 || normalized.StartsWith('/') || normalized.Contains(':') ||
                normalized.Split('/').Any(part => part is ".." or ".") || name.Any(char.IsControl) ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (entry.ExternalAttributes & 0x400) != 0)
                throw new FilePolicyException("UNSAFE_PACKAGE", "Archive contains an unsafe path or link.");
            if (entry.Length < 0 || entry.CompressedLength < 0 || entry.CompressedLength > stream.Length || entry.Length > MaxEntryBytes ||
                entry.Length > Math.Max(1, entry.CompressedLength) * 200 || expanded > MaxExpandedBytes - entry.Length)
                throw Limit();
            expanded += entry.Length;
            var item = new JsonObject
            {
                ["name"] = name, ["length"] = entry.Length, ["compressed_length"] = entry.CompressedLength,
                ["is_directory"] = normalized.EndsWith('/')
            };
            var itemBytes = Encoding.UTF8.GetByteCount(item.ToJsonString()) + 1;
            if (outputBytes + itemBytes <= MaxOutputBytes)
            {
                entries.Add(item);
                outputBytes += itemBytes;
            }
            else truncated = true;
        }
        return new JsonObject
        {
            ["format"] = "zip", ["status"] = "inspected", ["entries"] = entries,
            ["entry_count"] = archive.Entries.Count, ["expanded_bytes"] = expanded, ["contents_read"] = false,
            ["truncated"] = truncated
        };
    }

    private static void PreflightZip(FileStream stream, Action check)
    {
        // Bound central-directory allocation before ZipArchive constructs entry objects. ZIP64 is unnecessary at this file budget.
        var tail = new byte[(int)Math.Min(stream.Length, 65557)];
        stream.Position = stream.Length - tail.Length;
        stream.ReadExactly(tail);
        Span<byte> header = stackalloc byte[46];
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            check();
            var record = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(record[20..]) != tail.Length - i - 22) continue;
            var count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            if (count > MaxEntries || directorySize > 8 * 1024 * 1024) throw Limit();
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(record[6..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) != count ||
                (long)directoryOffset + directorySize > stream.Length - tail.Length + i) throw Invalid();
            stream.Position = directoryOffset;
            var end = (long)directoryOffset + directorySize;
            var actualCount = 0;
            while (stream.Position < end)
            {
                check();
                if (++actualCount > MaxEntries) throw Limit();
                if (end - stream.Position < header.Length) throw Invalid();
                stream.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x02014b50) throw Invalid();
                var extra = (long)BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) +
                    BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
                if (extra > end - stream.Position) throw Invalid();
                stream.Position += extra;
            }
            if (actualCount != count) throw Invalid();
            stream.Position = 0;
            return;
        }
        throw Invalid();
    }

    private static JsonObject InspectPdb(FileStream stream, Action check)
    {
        Span<byte> magic = stackalloc byte[4];
        if (stream.Read(magic) != magic.Length) throw Invalid();
        stream.Position = 0;
        if (!magic.SequenceEqual("BSJB"u8))
            return Unsupported("pdb", "Only Portable PDB metadata is supported; native Windows PDB parsing is unavailable.");
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream, MetadataStreamOptions.LeaveOpen);
        var reader = provider.GetMetadataReader();
        check();
        var header = reader.DebugMetadataHeader ?? throw Invalid();
        return new JsonObject
        {
            ["format"] = "portable_pdb", ["status"] = "inspected",
            ["id"] = Convert.ToHexString(header.Id.AsSpan()).ToLowerInvariant(),
            ["document_count"] = reader.Documents.Count, ["method_debug_information_count"] = reader.MethodDebugInformation.Count
        };
    }

    private static JsonObject InspectMsi(string confinedPath, Action check)
    {
        if (!OperatingSystem.IsWindows()) return Unsupported("msi", "Read-only Windows Installer metadata requires Windows.");
        check();
        var code = MsiOpenDatabase(confinedPath, IntPtr.Zero, out var database);
        if (code != 0) throw Invalid();
        try
        {
            var properties = new JsonObject();
            var outputBytes = 0;
            var truncated = false;
            foreach (var name in new[] { "ProductCode", "UpgradeCode", "ProductVersion", "ProductName" })
            {
                var rows = QueryMsi(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{name}'", ["value"], check, ref outputBytes, ref truncated);
                if (rows.Count > 0) properties[name] = rows[0]!["value"]!.DeepClone();
            }
            var files = QueryMsi(database, "SELECT `File`, `Component_`, `FileName`, `FileSize`, `Version`, `Language`, `Attributes`, `Sequence` FROM `File`",
                ["file", "component", "file_name", "file_size", "version", "language", "attributes", "sequence"], check, ref outputBytes, ref truncated);
            var components = QueryMsi(database, "SELECT `Component`, `ComponentId`, `Directory_`, `Attributes`, `KeyPath` FROM `Component`",
                ["component", "component_id", "directory", "attributes", "key_path"], check, ref outputBytes, ref truncated);
            var directories = QueryMsi(database, "SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`",
                ["directory", "parent", "default_directory"], check, ref outputBytes, ref truncated);
            return new JsonObject
            {
                ["format"] = "msi", ["status"] = "inspected", ["properties"] = properties,
                ["files"] = files, ["components"] = components, ["directories"] = directories,
                ["row_limit_per_table"] = 256, ["read_only"] = true, ["truncated"] = truncated
            };
        }
        finally { MsiCloseHandle(database); }
    }

    private static JsonArray QueryMsi(uint database, string sql, string[] columns, Action check, ref int outputBytes, ref bool truncated)
    {
        check();
        var rows = new JsonArray();
        var rowCount = 0;
        // Missing optional tables are normal for some MSI databases.
        if (MsiDatabaseOpenView(database, sql, out var view) != 0) return rows;
        try
        {
            if (MsiViewExecute(view, 0) != 0) throw Invalid();
            while (true)
            {
                check();
                var code = MsiViewFetch(view, out var record);
                if (code == 259) return rows;
                if (code != 0) throw Invalid();
                try
                {
                    if (++rowCount > 256) throw Limit();
                    var row = new JsonObject();
                    for (var index = 0; index < columns.Length; index++)
                    {
                        check();
                        var buffer = new StringBuilder(2049);
                        uint length = 2049;
                        if (MsiRecordGetString(record, (uint)index + 1, buffer, ref length) != 0) throw Limit();
                        row[columns[index]] = buffer.ToString();
                    }
                    var rowBytes = Encoding.UTF8.GetByteCount(row.ToJsonString()) + 1;
                    if (outputBytes + rowBytes <= MaxOutputBytes)
                    {
                        rows.Add(row);
                        outputBytes += rowBytes;
                    }
                    else truncated = true;
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
    }

    private static JsonObject Unsupported(string format, string reason) => new() { ["format"] = format, ["status"] = "unsupported", ["reason"] = reason };
    private static FilePolicyException Invalid() => new("INVALID_PACKAGE", "Package metadata is invalid or unreadable.");
    private static FilePolicyException Limit() => new("PACKAGE_LIMIT_EXCEEDED", "Package exceeds bounded inspection limits.");

    [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", EntryPoint = "MsiRecordGetStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
