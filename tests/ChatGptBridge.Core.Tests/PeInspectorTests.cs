using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class PeInspectorTests
{
    [Fact] public void ReadsMetadataAndComparesOnlyAllowlistedLicenseFields()
    {
        var bytes = Fixture("{\"profile\":\"Production\",\"environment\":\"ProductionTest\",\"baseUrl\":\"https://license.example/\",\"productCode\":\"NEXURA_G\",\"buildId\":\"resource-build\",\"token\":\"SECRET-TOKEN\",\"password\":\"SECRET-PASSWORD\"}");
        var result = Inspect(bytes);
        Assert.Equal("Fixture", result["assembly"]!["name"]!.GetValue<string>());
        Assert.Equal("1.2.3.4", result["assembly"]!["version"]!.GetValue<string>());
        Assert.Equal("resource-build", result["license"]!["embeddedProfile"]!["buildId"]!.GetValue<string>());
        Assert.Equal("metadata-build", result["license"]!["assemblyMetadata"]!["buildId"]!.GetValue<string>());
        Assert.Equal("constant-build", result["license"]!["constants"]!["buildId"]!.GetValue<string>());
        Assert.True(result["license"]!["mismatches"]!.AsArray().Count > 0);
        Assert.DoesNotContain("SECRET", result.ToJsonString());
    }

    [Fact] public void StripsCredentialsAndQueryFromLicenseUrl()
    {
        var result = Inspect(Fixture("{\"baseUrl\":\"https://alice:SECRET@example.org/path?token=SECRET#SECRET\"}"));
        Assert.Equal("https://example.org/path", result["license"]!["embeddedProfile"]!["baseUrl"]!.GetValue<string>());
        Assert.DoesNotContain("SECRET", result.ToJsonString());
    }

    [Fact] public void RejectsMalformedPe() => Assert.Throws<BadImageFormatException>(() => Inspect([1, 2, 3]));

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"nested\":{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":{}}}}}}}}}")]
    public void InvalidProfilesAreReportedWithoutRawContent(string profile)
    {
        var result = Inspect(Fixture(profile));
        Assert.Equal("Invalid", result["license"]!["embeddedProfileStatus"]!.GetValue<string>());
        Assert.Null(result["license"]!["embeddedProfile"]);
    }

    [Fact] public void OversizedProfileIsNotRead()
    {
        var result = Inspect(Fixture("{\"token\":\"" + new string('x', 17000) + "\"}"));
        Assert.Equal("Invalid", result["license"]!["embeddedProfileStatus"]!.GetValue<string>());
    }

    [Fact] public void InvalidAndNonHttpUrlsAreOmitted()
    {
        var result = Inspect(Fixture("{\"baseUrl\":\"file:///C:/secret\"}"));
        Assert.Null(result["license"]!["embeddedProfile"]!["baseUrl"]);
    }

    [Fact] public void DuplicateAndExternalProfilesAreNotRead()
    {
        var duplicate = Inspect(Fixture("{}", duplicateProfile: true));
        Assert.Equal("Duplicate", duplicate["license"]!["embeddedProfileStatus"]!.GetValue<string>());
        Assert.Null(duplicate["license"]!["embeddedProfile"]);
        var external = Inspect(Fixture("{}", externalProfile: true));
        Assert.Equal("ExternalResourceNotRead", external["license"]!["embeddedProfileStatus"]!.GetValue<string>());
        Assert.Null(external["license"]!["embeddedProfile"]);
    }

    [Fact] public void EnforcesFileSizeBeforeParsing()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        stream.SetLength(128L * 1024 * 1024 + 1);
        var error = Assert.Throws<TargetInvocationException>(() => Method().Invoke(null, [stream, CancellationToken.None]));
        Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.True(stream.CanRead);
    }

    [Fact] public void CancellationLeavesCallerStreamOpen()
    {
        using var file = Open(Fixture("{}"));
        var ex = Assert.Throws<TargetInvocationException>(() => Method().Invoke(null, [file, new CancellationToken(true)]));
        Assert.IsType<OperationCanceledException>(ex.InnerException);
        Assert.True(file.CanRead);
    }

    private static MethodInfo Method()
    {
        var type = typeof(BridgeFileService).Assembly.GetType("ChatGptBridge.Core.PeInspector");
        Assert.NotNull(type);
        return type.GetMethod("Inspect", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
    }

    private static JsonObject Inspect(byte[] bytes)
    {
        using var file = Open(bytes);
        try { return (JsonObject)Method().Invoke(null, [file, CancellationToken.None])!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }

    private static FileStream Open(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllBytes(path, bytes);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.DeleteOnClose);
    }

    private static byte[] Fixture(string profile, bool duplicateProfile = false, bool externalProfile = false)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Fixture.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var assembly = metadata.AddAssembly(metadata.GetOrAddString("Fixture"), new Version(1,2,3,4), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("NexuraG.Revit.Common.License.Online"), metadata.GetOrAddString("OnlineLicenseBuildSettings"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var fieldSignature = new BlobBuilder(); new BlobEncoder(fieldSignature).FieldSignature().String();
        var buildId = metadata.AddFieldDefinition(FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault, metadata.GetOrAddString("BuildId"), metadata.GetOrAddBlob(fieldSignature));
        metadata.AddConstant(buildId, "constant-build");
        var token = metadata.AddFieldDefinition(FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault, metadata.GetOrAddString("Token"), metadata.GetOrAddBlob(fieldSignature));
        metadata.AddConstant(token, "SECRET-CONSTANT");
        var reference = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10,0), default, default, 0, default);
        var attributeType = metadata.AddTypeReference(reference, metadata.GetOrAddString("System.Reflection"), metadata.GetOrAddString("AssemblyMetadataAttribute"));
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: true).Parameters(2, x => x.Void(), x => { x.AddParameter().Type().String(); x.AddParameter().Type().String(); });
        var ctor = metadata.AddMemberReference(attributeType, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(signature));
        foreach (var (key, value) in new[] { ("Nexura.BuildId", "metadata-build"), ("Nexura.Token", "SECRET-METADATA") })
        {
            var blob = new BlobBuilder(); blob.WriteUInt16(1); blob.WriteSerializedString(key); blob.WriteSerializedString(value); blob.WriteUInt16(0);
            metadata.AddCustomAttribute(assembly, ctor, metadata.GetOrAddBlob(blob));
        }
        var resources = new BlobBuilder(); var json = Encoding.UTF8.GetBytes(profile); resources.WriteInt32(json.Length); resources.WriteBytes(json);
        metadata.AddManifestResource(ManifestResourceAttributes.Private, metadata.GetOrAddString("NeXuraG.LicenseBuildProfile.json"), externalProfile ? reference : default, 0);
        if (duplicateProfile) metadata.AddManifestResource(ManifestResourceAttributes.Private, metadata.GetOrAddString("NeXuraG.LicenseBuildProfile.json"), default, 0);
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll), new MetadataRootBuilder(metadata), new BlobBuilder(), managedResources: resources);
        var output = new BlobBuilder(); pe.Serialize(output); return output.ToArray();
    }
}
