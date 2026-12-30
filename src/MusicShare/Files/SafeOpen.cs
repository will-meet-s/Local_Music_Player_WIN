using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicShare.Files;

/// <summary>
/// 按真实路径判断有没有跑出音乐文件夹（MPC-750 设计 5.4）。目录联接和符号链接按指向的位置算。
/// </summary>
internal static class SafeOpen
{
    public static string RealDirectoryPath(string path) =>
        OperatingSystem.IsWindows() ? FromDirectory(path) : ResolveLinks(path);

    /// <summary>已经打开的文件实际在哪。检查完目录之后它再被换成链接，这里能发现。</summary>
    public static string RealFilePath(FileStream file) =>
        OperatingSystem.IsWindows() ? FromHandle(file.SafeFileHandle) : ResolveLinks(file.Name);

    /// <summary><paramref name="path"/> 是否在 <paramref name="root"/> 之下（不含它本身）。两个都要是真实路径。</summary>
    public static bool IsUnder(string root, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(prefix, comparison);
    }

    /// <summary>只在非 Windows 上用（自动测试）：逐段展开符号链接。</summary>
    private static string ResolveLinks(string path)
    {
        var full = Path.GetFullPath(path);
        var resolved = Path.GetPathRoot(full)!;
        foreach (var part in full[resolved.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            var target = new FileInfo(resolved).ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null) resolved = ResolveLinks(target.FullName);
        }
        return resolved;
    }

    private static string FromDirectory(string path)
    {
        // 打开目录要带 FILE_FLAG_BACKUP_SEMANTICS；不要读写权限
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw Failure();
        return FromHandle(handle);
    }

    private static string FromHandle(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[length + 1];
            length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length) throw Failure();
        return new string(buffer, 0, length);
    }

    private static IOException Failure()
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
    }

    private const int BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, int desiredAccess, FileShare shareMode,
        IntPtr securityAttributes, FileMode creationDisposition, int flags, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, int length,
        int flags);
}
