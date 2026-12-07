namespace ChatGptBridge.Core;

internal sealed class FilePolicyException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class PathPolicy
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".slnf", ".props", ".targets", ".json", ".xml", ".yaml", ".yml", ".md", ".txt", ".resx", ".xaml", ".editorconfig",
        ".fs", ".fsx", ".fsi", ".fsproj", ".vb", ".vbproj", ".razor", ".cshtml", ".config", ".nuspec", ".ruleset", ".runsettings",
        ".js", ".cjs", ".mjs", ".jsx", ".ts", ".tsx", ".mts", ".cts", ".html", ".htm", ".css", ".scss", ".sass", ".less", ".vue", ".svelte", ".astro",
        ".jsonc", ".json5", ".toml", ".ini", ".cfg", ".sql", ".graphql", ".gql", ".proto", ".prisma", ".tf", ".hcl", ".properties", ".lock",
        ".py", ".go", ".rs", ".java", ".kt", ".kts", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".hxx", ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".psd1",
        ".rb", ".php", ".lua", ".swift", ".dart", ".cmake", ".gradle", ".rst", ".adoc", ".csv", ".tsv", ".svg", ".http", ".rest", ".mod", ".sum"
    };
    private static readonly HashSet<string> SafeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile", "Containerfile", "Makefile", "GNUmakefile", "README", "LICENSE", "LICENCE", "NOTICE", "AUTHORS", "CHANGELOG", "Gemfile", "Rakefile", "Procfile", "Jenkinsfile"
    };
    private static readonly HashSet<string> SafeDotFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".editorconfig", ".dockerignore", ".prettierignore", ".eslintignore", ".npmignore", ".browserslistrc", ".nvmrc", ".node-version", ".python-version",
        ".prettierrc", ".prettierrc.json", ".prettierrc.yaml", ".prettierrc.yml", ".prettierrc.js", ".prettierrc.cjs", ".prettierrc.mjs",
        ".eslintrc", ".eslintrc.json", ".eslintrc.yaml", ".eslintrc.yml", ".eslintrc.js", ".eslintrc.cjs"
    };
    private static readonly HashSet<string> SafeDotDirectories = new(StringComparer.OrdinalIgnoreCase) { ".github", ".vscode", ".devcontainer", ".changeset", ".husky" };
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase) { ".git", ".svn", ".hg", "bin", "obj", "node_modules", ".vs" };
    private static readonly HashSet<string> PrivateKeyExtensions = new(StringComparer.OrdinalIgnoreCase) { ".key", ".pem", ".pfx", ".p12", ".p8", ".jks", ".keystore", ".kdbx" };
    private static readonly string[] SensitiveNames =
    [
        "credentials", "credential", "secrets", "secret", "tokens", "token", "private-key", "private_key", "privatekey",
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa", "ssh_host_rsa_key", "ssh_host_ed25519_key", "ssh_host_ecdsa_key",
        "appsettings.production", "applicationhost"
    ];
    private static string RelativeCore(string value, bool directory, bool artifact)
    {
        if (directory && value.Length == 0) return "";
        if (value.Length == 0 || value.Length > 2000 || Path.IsPathRooted(value) || value.Contains(':') || value.Contains('\0') || value.Contains('\\')) Fail();
        var parts = value.Split('/');
        if (parts.Length > 128) throw new FilePolicyException("LIMIT_EXCEEDED", "Maximum path depth is 128 segments.");
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            var stem = part.Split('.')[0];
            var isDirectory = directory || index < parts.Length - 1;
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.Any(c => char.IsControl(c) || "<>\"|?*~".Contains(c)) || Excluded.Contains(part) || Excluded.Contains(stem) ||
                SensitiveNames.Any(name => part.Equals(name, StringComparison.OrdinalIgnoreCase) || part.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)) ||
                (part.StartsWith('.') && !(isDirectory ? SafeDotDirectories : SafeDotFiles).Contains(part))) Fail();
            if (stem.Equals("CON",StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN",StringComparison.OrdinalIgnoreCase) || stem.Equals("AUX",StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL",StringComparison.OrdinalIgnoreCase) || (stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[3]))) Fail();
        }
        if (!directory)
        {
            var extension = Path.GetExtension(value);
            if (PrivateKeyExtensions.Contains(extension)) Fail();
            if (!Extensions.Contains(extension) && !ReadOnlyText(value) && !(artifact && ArtifactExtensions.Contains(extension)) && !SafeNames.Contains(parts[^1]) && !SafeDotFiles.Contains(parts[^1]))
                throw new FilePolicyException("UNSUPPORTED_FILE_TYPE", "File type is not supported. Use an allowed developer text file format.");
        }
        return string.Join(Path.DirectorySeparatorChar, parts);
    }
    private static readonly HashSet<string> ArtifactExtensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".dll", ".exe", ".msi", ".zip", ".7z", ".nupkg", ".pdb", ".rvt", ".rfa", ".rte", ".rft", ".dwg", ".dxf", ".ifc", ".png", ".jpg", ".jpeg", ".webp", ".ico", ".pdf", ".xlsx", ".docx" };
    public static string Relative(string value, bool directory = false) => RelativeCore(value,directory,false);
    public static string RelativeArtifact(string value, bool directory = false) => RelativeCore(value,directory,true);
    internal static bool ReadOnlyText(string value) => value.EndsWith(".addin",StringComparison.OrdinalIgnoreCase) || value.EndsWith(".addin.disabled",StringComparison.OrdinalIgnoreCase) || value.EndsWith(".manifest",StringComparison.OrdinalIgnoreCase);
    internal static void RequireWritable(string value) { if(value.Split('/',Path.DirectorySeparatorChar).Any(p=>p.Equals("Addins",StringComparison.OrdinalIgnoreCase))||ReadOnlyText(value)||ArtifactExtensions.Contains(Path.GetExtension(value)))throw new FilePolicyException("READ_ONLY_FILE","Artifact and diagnostic files are read-only. Edit a source copy locally."); }
    private static void Fail() => throw new FilePolicyException("PATH_DENIED", "The path is outside the permitted file policy.");
}
