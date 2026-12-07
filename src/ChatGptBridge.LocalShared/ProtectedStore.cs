using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace ChatGptBridge.LocalShared;

public sealed class ProtectedStore<T>(string directory, string filename) where T : class
{
    public string DirectoryPath => Path.GetFullPath(directory);
    public string FilePath => Path.Combine(DirectoryPath, filename);
    public T? Load()
    {
        EnsurePrivateDirectory();
        if (!File.Exists(FilePath)) return null;
        RejectLink(FilePath);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(plain, LocalJson.Options) ?? throw new InvalidDataException("Invalid protected state."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Save(T value)
    {
        EnsurePrivateDirectory();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, LocalJson.Options);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(encrypted); stream.Flush(true); }
            if (File.Exists(FilePath)) RejectLink(FilePath);
            File.Move(temporary, FilePath, true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void EnsurePrivateDirectory()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows CurrentUser DPAPI is required.");
        Directory.CreateDirectory(DirectoryPath);
        for (var current = new DirectoryInfo(DirectoryPath); current is not null; current = current.Parent)
            RejectLink(current.FullName);
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Windows user unavailable.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(user);
        foreach (var sid in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(DirectoryPath).SetAccessControl(acl);
    }
    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Protected state cannot use reparse points.");
    }
}
