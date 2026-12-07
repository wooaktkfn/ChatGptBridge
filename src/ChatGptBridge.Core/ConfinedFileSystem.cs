using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace ChatGptBridge.Core;

/// <summary>Production confinement uses retained native directory handles, never prefix checks alone.</summary>
internal sealed class ConfinedFileSystem : IDisposable
{
    private readonly string root;
    private readonly List<SafeFileHandle> rootLocks=[];
    private readonly string identity;
    public ConfinedFileSystem(string root)
    {
        this.root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        try { if(OperatingSystem.IsWindows()) { var drive=new DriveInfo(Path.GetPathRoot(root)!);if(drive.DriveType!=DriveType.Fixed || !drive.DriveFormat.Equals("NTFS",StringComparison.OrdinalIgnoreCase)) Deny("Only local fixed NTFS roots are supported.");rootLocks.AddRange(LockDirectoryChain(this.root)); }
            else CheckPortableChain(this.root);
            identity=DirectoryIdentity();
        } catch {Dispose();throw;}
    }
    public string Identity => identity;
    public void ValidateRoot() {if(DirectoryIdentity()!=identity) throw new FilePolicyException("ROOT_CHANGED","The selected root identity changed. Select the project again.");}
    private string DirectoryIdentity() {if(OperatingSystem.IsWindows()) {using var h=OpenWindows(root,true);return Validate(h,root,true);}CheckPortableChain(root);return PortableIdentity(root, false);}
    public IDisposable LockParent(string full)
    {
        ValidateRoot();var parent=Path.GetDirectoryName(full)!;
        if(OperatingSystem.IsWindows()) return new Handles(LockDirectoryChain(parent));
        CheckPortableChain(parent);return new Handles([]);
    }
    public IDisposable LockDirectory(string full)
    {
        ValidateRoot();if(OperatingSystem.IsWindows()) return new Handles(LockDirectoryChain(full));CheckPortableChain(full);return new Handles([]);
    }
    public FileStream OpenRead(string full,out string fileIdentity)
    {
        if(OperatingSystem.IsWindows()) { var handle=OpenWindows(full,false);try {fileIdentity=Validate(handle,full,false);return new FileStream(handle,FileAccess.Read);}catch{handle.Dispose();throw;} }
        CheckPortableChain(full);fileIdentity=PortableIdentity(full, true);return new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
    }
    private static List<SafeFileHandle> LockDirectoryChain(string path)
    {
        var handles=new List<SafeFileHandle>();try {var current=Path.GetPathRoot(path)!;Add(current);foreach(var segment in path[current.Length..].Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries)) {current=Path.Combine(current,segment);Add(current);}return handles;
            void Add(string directory) {var h=OpenWindows(directory,true);try{Validate(h,directory,true,directory.Equals(path,StringComparison.OrdinalIgnoreCase));handles.Add(h);}catch{h.Dispose();throw;}}
        }catch{foreach(var h in handles)h.Dispose();throw;}
    }
    private static void CheckPortableChain(string path)
    {
        var current=Path.GetPathRoot(path)!;foreach(var segment in path[current.Length..].Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries)) {current=Path.Combine(current,segment);var attrs=File.GetAttributes(current);if((attrs&FileAttributes.ReparsePoint)!=0 || (current==path && (attrs&(FileAttributes.System|FileAttributes.Hidden))!=0)) Deny("Linked or hidden paths are not allowed.");}
    }
    private static SafeFileHandle OpenWindows(string path,bool directory)
    {
        // No FILE_SHARE_DELETE or FILE_SHARE_WRITE: retain ancestor identity and reject
        // incompatible directory writers (including reparse metadata mutation).
        var handle=CreateFileW(path,directory?0x80u:0x80000000u,1u,IntPtr.Zero,3,0x00200000u|(directory?0x02000000u:0),IntPtr.Zero);
        if(handle.IsInvalid) {handle.Dispose();throw new IOException("Unable to acquire a protected filesystem handle.");}return handle;
    }
    private static string Validate(SafeFileHandle h,string expected,bool directory,bool checkHidden=true)
    {
        if(!GetFileInformationByHandle(h,out var info)) Deny("File identity could not be verified.");
        // REPARSE_POINT, OFFLINE, RECALL_ON_OPEN, RECALL_ON_DATA_ACCESS, SYSTEM, HIDDEN.
        if((info.Attributes & (0x400u|0x1000u|0x40000u|0x400000u|(checkHidden?6u:0u)))!=0) Deny("Reparse, cloud, hidden and system paths are not allowed.");
        if(directory != ((info.Attributes&0x10)!=0) || (!directory && info.Links!=1)) Deny("Unsupported file type or hard link.");
        var final=new StringBuilder(32768);if(GetFinalPathNameByHandleW(h,final,(uint)final.Capacity,0)==0) Deny("Final path could not be verified.");
        var actual=final.ToString();if(actual.StartsWith("\\\\?\\",StringComparison.Ordinal))actual=actual[4..];
        if(!Path.TrimEndingDirectorySeparator(actual).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)),StringComparison.OrdinalIgnoreCase)) Deny("Final file path does not match its validated path.");
        if(directory && (!GetFileInformationByHandleEx(h,23,out uint flags,4) || flags!=0)) Deny("Directory case behavior could not be verified or is case-sensitive.");
        return $"{info.Volume:x8}:{info.IndexHigh:x8}{info.IndexLow:x8}";
    }
    // This portable inode check exists solely for Linux x64 automated fixtures.
    // It does not provide the retained-handle Windows production confinement contract.
    private static string PortableIdentity(string path,bool file)
    {
        if(!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture!=Architecture.X64) throw new FilePolicyException("UNSUPPORTED_PLATFORM","Portable fixtures require Linux x64.");
        var buffer=Marshal.AllocHGlobal(512);
        try {if(Stat(path,buffer)!=0)throw new IOException("Fixture identity unavailable.");if(file&&Marshal.ReadInt64(buffer,16)!=1)Deny("Hard links are not permitted.");return $"{Marshal.ReadInt64(buffer,0):x}:{Marshal.ReadInt64(buffer,8):x}";}finally{Marshal.FreeHGlobal(buffer);}
    }
    [DllImport("libc",EntryPoint="stat",SetLastError=true)] private static extern int Stat(string path,IntPtr buffer);
    private static void Deny(string message)=>throw new FilePolicyException("PATH_DENIED",message);
    public void Dispose(){foreach(var h in rootLocks)h.Dispose();rootLocks.Clear();}
    private sealed class Handles(List<SafeFileHandle> handles):IDisposable {public void Dispose(){foreach(var h in handles)h.Dispose();}}
    [StructLayout(LayoutKind.Sequential)] private struct Info {public uint Attributes;public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out Info info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,StringBuilder path,uint size,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int kind,out uint info,uint size);
}
