using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatGptBridge.Core;

// Metadata only: the caller retains its confined, write-locked stream for the entire inspection.
internal static class PeInspector
{
    private const long MaxFileBytes = 128L * 1024 * 1024;
    private const int MaxMetadataBytes = 16 * 1024 * 1024;
    private static readonly Dictionary<string, string> MetadataKeys = new(StringComparer.Ordinal)
    {
        ["Nexura.LicenseProfile"] = "profile", ["Nexura.Environment"] = "environment",
        ["Nexura.BaseUrl"] = "baseUrl", ["Nexura.ProductCode"] = "productCode", ["Nexura.BuildId"] = "buildId",
        ["BuildId"] = "buildId"
    };
    private static readonly Dictionary<string, string> ConstantKeys = new(StringComparer.Ordinal)
    {
        ["Profile"] = "profile", ["Environment"] = "environment", ["BaseUrl"] = "baseUrl",
        ["ProductCode"] = "productCode", ["BuildId"] = "buildId"
    };

    internal static JsonObject Inspect(FileStream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stream.Length > MaxFileBytes) throw new InvalidDataException("PE file exceeds analysis size limit.");
        stream.Position = 0;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var result = new JsonObject
        {
            ["machine"] = headers.CoffHeader.Machine.ToString(),
            ["peKind"] = headers.PEHeader?.Magic.ToString(),
            ["isManaged"] = pe.HasMetadata,
            ["parserIsolation"] = "inProcess",
            ["signatureStatus"] = "NotChecked"
        };
        if (!pe.HasMetadata) return result;
        if (headers.CorHeader!.MetadataDirectory.Size > MaxMetadataBytes)
            throw new InvalidDataException("CLR metadata exceeds analysis size limit.");
        var md = pe.GetMetadataReader();
        result["clrRuntime"] = Text(md.MetadataVersion);
        result["corFlags"] = headers.CorHeader.Flags.ToString();
        var module = md.GetModuleDefinition();
        result["mvid"] = module.Mvid.IsNil ? null : md.GetGuid(module.Mvid).ToString();
        var assemblyMetadata = new JsonObject();
        if (md.IsAssembly)
        {
            var assembly = md.GetAssemblyDefinition();
            result["assembly"] = new JsonObject { ["name"] = Text(md.GetString(assembly.Name)), ["version"] = assembly.Version.ToString() };
            ReadAssemblyMetadata(md, assembly.GetCustomAttributes(), assemblyMetadata, ct);
        }
        var references = new JsonArray();
        foreach (var handle in md.AssemblyReferences.Take(256))
        {
            ct.ThrowIfCancellationRequested();
            var reference = md.GetAssemblyReference(handle);
            references.Add(new JsonObject { ["name"] = Text(md.GetString(reference.Name)), ["version"] = reference.Version.ToString() });
        }
        result["references"] = references;
        result["referencesTruncated"] = md.AssemblyReferences.Count > 256;
        var resourceNames = new JsonArray();
        JsonObject? profile = null;
        var profileFound = false;
        var profileStatus = "NotFound";
        foreach (var handle in md.ManifestResources.Take(128))
        {
            ct.ThrowIfCancellationRequested();
            var resource = md.GetManifestResource(handle);
            var name = md.GetString(resource.Name);
            resourceNames.Add(Text(name));
            if (name != "NeXuraG.LicenseBuildProfile.json") continue;
            if (profileFound) { profile = null; profileStatus = "Duplicate"; continue; }
            profileFound = true;
            if (!resource.Implementation.IsNil) { profileStatus = "ExternalResourceNotRead"; continue; }
            try { profile = ReadProfile(pe, resource); profileStatus = "Read"; }
            catch (Exception ex) when (ex is BadImageFormatException or JsonException or InvalidDataException or DecoderFallbackException or ArgumentOutOfRangeException)
            { profileStatus = "Invalid"; }
        }
        result["resources"] = resourceNames;
        result["resourcesTruncated"] = md.ManifestResources.Count > 128;
        var constants = ReadConstants(md, ct);
        var mismatches = new JsonArray();
        foreach (var key in ConstantKeys.Values)
        {
            var values = new[] { profile?[key]?.GetValue<string>(), assemblyMetadata[key]?.GetValue<string>(), constants[key]?.GetValue<string>() }
                .Where(x => x is not null).Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length > 1) mismatches.Add(key);
        }
        result["license"] = new JsonObject
        {
            ["embeddedProfileStatus"] = profileStatus, ["embeddedProfile"] = profile,
            ["assemblyMetadata"] = assemblyMetadata, ["constants"] = constants,
            ["mismatches"] = mismatches, ["comparisonScope"] = "Present allowlisted fields only; missing fields do not establish agreement"
        };
        return result;
    }

    private static void ReadAssemblyMetadata(MetadataReader md, CustomAttributeHandleCollection handles, JsonObject output, CancellationToken ct)
    {
        foreach (var handle in handles.Take(1024))
        {
            ct.ThrowIfCancellationRequested();
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var member = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = md.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (!md.StringComparer.Equals(type.Namespace, "System.Reflection") || !md.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
            if (md.GetBlobReader(attribute.Value).Length > 8192) continue;
            var reader = md.GetBlobReader(attribute.Value);
            if (reader.ReadUInt16() != 1) continue;
            var key = reader.ReadSerializedString();
            if (key is null || !MetadataKeys.TryGetValue(key, out var field)) continue;
            var value = reader.ReadSerializedString();
            if (reader.ReadUInt16() != 0 || reader.RemainingBytes != 0) continue;
            SetSafe(output, field, value);
        }
    }

    private static JsonObject ReadConstants(MetadataReader md, CancellationToken ct)
    {
        var output = new JsonObject();
        foreach (var handle in md.TypeDefinitions.Take(8192))
        {
            ct.ThrowIfCancellationRequested();
            var type = md.GetTypeDefinition(handle);
            if (!md.StringComparer.Equals(type.Name, "OnlineLicenseBuildSettings") ||
                !md.StringComparer.Equals(type.Namespace, "NexuraG.Revit.Common.License.Online")) continue;
            foreach (var fieldHandle in type.GetFields().Take(256))
            {
                ct.ThrowIfCancellationRequested();
                var field = md.GetFieldDefinition(fieldHandle);
                if (!ConstantKeys.TryGetValue(md.GetString(field.Name), out var key) || field.GetDefaultValue().IsNil) continue;
                var constant = md.GetConstant(field.GetDefaultValue());
                if (constant.TypeCode != ConstantTypeCode.String) continue;
                var reader = md.GetBlobReader(constant.Value);
                if (reader.Length > 4096) continue;
                SetSafe(output, key, reader.ReadUTF16(reader.Length));
            }
        }
        return output;
    }

    private static JsonObject ReadProfile(PEReader pe, ManifestResource resource)
    {
        var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
        if (resource.Offset > int.MaxValue || directory.Size < 4 || resource.Offset > directory.Size - 4)
            throw new InvalidDataException("Invalid resource bounds.");
        var offset = (int)resource.Offset;
        var section = pe.GetSectionData(directory.RelativeVirtualAddress);
        var reader = section.GetReader(offset, Math.Min(directory.Size, section.Length) - offset);
        var size = reader.ReadInt32();
        if (size < 1 || size > 16384 || size > reader.RemainingBytes) throw new InvalidDataException("Invalid license resource size.");
        var json = new UTF8Encoding(false, true).GetString(reader.ReadBytes(size)).TrimStart('\uFEFF');
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid license profile.");
        var output = new JsonObject();
        foreach (var key in ConstantKeys.Values)
            if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                SetSafe(output, key, value.GetString());
        return output;
    }

    private static void SetSafe(JsonObject output, string key, string? value)
    {
        if (value is null || value.Length > 2048 || value.Any(char.IsControl)) return;
        if (key == "baseUrl")
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return;
            var clean = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
            value = clean.Uri.AbsoluteUri;
        }
        output[key] = value;
    }

    private static string Text(string value) => new(value.Take(256).Where(c => !char.IsControl(c)).ToArray());
}
