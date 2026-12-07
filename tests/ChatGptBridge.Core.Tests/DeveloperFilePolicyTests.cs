using System.Reflection;
using System.Text;
using ChatGptBridge.Core;
using Xunit;

namespace ChatGptBridge.Core.Tests;

public sealed class DeveloperFilePolicyTests
{
    private static readonly Type Policy = typeof(BridgeFileService).Assembly.GetType("ChatGptBridge.Core.PathPolicy")!;
    private static readonly Type Text = typeof(BridgeFileService).Assembly.GetType("ChatGptBridge.Core.TextBytes")!;

    [Theory]
    [InlineData("src/zoom.test.cjs")]
    [InlineData("src/main.js")]
    [InlineData("src/main.mjs")]
    [InlineData("src/main.jsx")]
    [InlineData("src/main.ts")]
    [InlineData("src/main.tsx")]
    [InlineData("src/main.mts")]
    [InlineData("src/main.cts")]
    [InlineData("index.html")]
    [InlineData("index.htm")]
    [InlineData("style.css")]
    [InlineData("style.scss")]
    [InlineData("style.less")]
    [InlineData("view.vue")]
    [InlineData("view.svelte")]
    [InlineData("view.astro")]
    [InlineData("settings.jsonc")]
    [InlineData("settings.json5")]
    [InlineData("settings.toml")]
    [InlineData("settings.ini")]
    [InlineData("settings.cfg")]
    [InlineData("query.sql")]
    [InlineData("query.graphql")]
    [InlineData("api.proto")]
    [InlineData("schema.prisma")]
    [InlineData("main.tf")]
    [InlineData("main.hcl")]
    [InlineData("main.py")]
    [InlineData("main.go")]
    [InlineData("main.rs")]
    [InlineData("main.java")]
    [InlineData("main.kt")]
    [InlineData("main.cpp")]
    [InlineData("main.c")]
    [InlineData("main.h")]
    [InlineData("main.hpp")]
    [InlineData("main.sh")]
    [InlineData("main.ps1")]
    [InlineData("main.cs")]
    [InlineData("app.csproj")]
    [InlineData("app.sln")]
    [InlineData("settings.json")]
    [InlineData("readme.md")]
    [InlineData("Dockerfile")]
    [InlineData("Makefile")]
    [InlineData("README")]
    [InlineData("LICENSE")]
    [InlineData("CMakeLists.txt")]
    [InlineData(".gitignore")]
    [InlineData(".gitattributes")]
    [InlineData(".editorconfig")]
    [InlineData(".prettierignore")]
    [InlineData(".prettierrc.json")]
    [InlineData(".github/workflows/test.yml")]
    [InlineData(".vscode/settings.json")]
    [InlineData("src/tokenizer.ts")]
    [InlineData("src/private-view.tsx")]
    [InlineData("src/secret-sharing.ts")]
    [InlineData("src/credentials-provider.cs")]
    public void DeveloperPathsAreAllowed(string path) => Assert.Equal(path.Replace('/', Path.DirectorySeparatorChar), Relative(path));

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".env.production.json")]
    [InlineData("config/.env.example")]
    [InlineData(".npmrc")]
    [InlineData(".git/config")]
    [InlineData("node_modules/a.js")]
    [InlineData("bin/a.cs")]
    [InlineData("obj/a.cs")]
    [InlineData(".vs/a.json")]
    [InlineData(".aws/credentials")]
    [InlineData(".ssh/config")]
    [InlineData("credentials.json")]
    [InlineData("credentials.local.json")]
    [InlineData("secrets.json")]
    [InlineData("tokens.json")]
    [InlineData("id_rsa")]
    [InlineData("id_rsa.json")]
    [InlineData("id_ed25519.txt")]
    [InlineData("private-key.json")]
    [InlineData("private_key.txt")]
    [InlineData("server.key")]
    [InlineData("server.pem")]
    [InlineData("server.pfx")]
    [InlineData("server.p12")]
    [InlineData("keys.jks")]
    [InlineData("wallet.keystore")]
    [InlineData("appsettings.Production.json")]
    [InlineData("../main.cs")]
    [InlineData("CON.txt")]
    [InlineData("file.txt:stream")]
    public void CredentialsBinaryAndExcludedTreesRemainDenied(string path) => Assert.Equal("PATH_DENIED", Failure(() => Relative(path)));

    [Theory]
    [InlineData("app.exe")]
    [InlineData("picture.png")]
    [InlineData("unknown.xyz")]
    public void UnsupportedFileTypesHaveADistinctError(string path) => Assert.Equal("UNSUPPORTED_FILE_TYPE", Failure(() => Relative(path)));

    [Fact]
    public void DeepDeveloperPathsAreAllowedUpTo128Segments()
    {
        var allowed = string.Join('/', Enumerable.Repeat("src", 127)) + "/main.cs";
        Assert.Equal(allowed.Replace('/', Path.DirectorySeparatorChar), Relative(allowed));
        Assert.Equal("LIMIT_EXCEEDED", Failure(() => Relative("src/" + allowed)));
    }

    [Theory]
    [InlineData("utf-8", new byte[] { 0xe2, 0x82 })]
    [InlineData("utf-8", new byte[] { 0xef, 0xbb, 0xbf, 0xe2 })]
    [InlineData("utf-16le", new byte[] { 0xff, 0xfe, 0x3d })]
    [InlineData("utf-16be", new byte[] { 0xfe, 0xff, 0xd8 })]
    public void DetectionDoesNotDecodeAnIncompletePrefix(string expectedEncoding, byte[] prefix)
    {
        var detect = Text.GetMethod("Detect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(detect);
        var detected = detect.Invoke(null, [prefix])!;
        Assert.Equal("", Text.GetProperty("Text")!.GetValue(detected));
        Assert.Equal(expectedEncoding, Text.GetProperty("Name")!.GetValue(detected));
    }

    [Theory]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { 0x7f })]
    [InlineData(new byte[] { 0xc2, 0x85 })]
    [InlineData(new byte[] { 0xff, 0xfe, 0, 0, 0x41, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0xfe, 0xff, 0, 0, 0, 0x41 })]
    [InlineData(new byte[] { 0xe2, 0x82 })]
    [InlineData(new byte[] { 0xff, 0xfe, 0x61 })]
    public void BinaryControlsAndInvalidEncodingsAreRejected(byte[] bytes) => Assert.Equal("UNSUPPORTED_ENCODING", Failure(() => Decode(bytes)));

    [Theory]
    [InlineData("\0")]
    [InlineData("\u0001")]
    [InlineData("\u007f")]
    [InlineData("\u0085")]
    public void InvalidReplacementTextIsRejected(string text) => Assert.Equal("UNSUPPORTED_ENCODING", Failure(() => Encode(Decode([]), text)));

    [Fact]
    public void UnpairedSurrogateCannotBeEncoded() => Assert.Equal("UNSUPPORTED_ENCODING", Failure(() => Encode(Decode([]), new string((char)0xd800, 1))));

    [Theory]
    [InlineData(new byte[] { 0xef, 0xbb, 0xbf }, "utf-8")]
    [InlineData(new byte[] { 0xff, 0xfe }, "utf-16le")]
    [InlineData(new byte[] { 0xfe, 0xff }, "utf-16be")]
    [InlineData(new byte[] { }, "utf-8")]
    public void UnicodeBomAndAllowedWhitespaceRoundTrip(byte[] bom, string name)
    {
        var codec = name == "utf-16le" ? Encoding.Unicode : name == "utf-16be" ? Encoding.BigEndianUnicode : Encoding.UTF8;
        var content = "한국어 😀\r\n\t\fsource\n";
        var bytes = bom.Concat(codec.GetBytes(content)).ToArray();
        var decoded = Decode(bytes);
        Assert.Equal(name, Text.GetProperty("Name")!.GetValue(decoded));
        Assert.Equal(content, Text.GetProperty("Text")!.GetValue(decoded));
        Assert.Equal(bytes, Encode(decoded, content));
    }

    [Fact]
    public void EncodingAllows32MiBAndCountsThePreservedBom()
    {
        var plain = Decode([]);
        Assert.Equal(32 * 1024 * 1024, Encode(plain, new string('a', 32 * 1024 * 1024)).Length);
        Assert.Equal("FILE_TOO_LARGE", Failure(() => Encode(plain, new string('a', 32 * 1024 * 1024 + 1))));
        Assert.Equal("FILE_TOO_LARGE", Failure(() => Encode(Decode([0xef, 0xbb, 0xbf]), new string('a', 32 * 1024 * 1024 - 2))));
    }

    private static string Relative(string path) => (string)Policy.GetMethod("Relative")!.Invoke(null, [path, false])!;
    private static object Decode(byte[] bytes) => Text.GetMethod("Decode")!.Invoke(null, [bytes])!;
    private static byte[] Encode(object descriptor, string content) => (byte[])Text.GetMethod("Encode")!.Invoke(descriptor, [content])!;
    private static string Failure(Action action)
    {
        var failure = Assert.Throws<TargetInvocationException>(action).InnerException!;
        return (string)failure.GetType().GetProperty("Code")!.GetValue(failure)!;
    }
}
