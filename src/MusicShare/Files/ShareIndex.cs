using MusicCore.Library;

namespace MusicShare.Files;

/// <summary>音乐文件夹里的歌。</summary>
internal static class ShareIndex
{
    /// <summary>
    /// 和曲库扫描看到的一样（扩展名、跳过隐藏和系统目录），另外不跟链接走（设计 5.4）。
    /// 按 <c>LinkTarget</c> 判断而不是 ReparsePoint 属性，否则 OneDrive 里的歌会被误排除。
    /// 只有带这个属性的才读 <c>LinkTarget</c>：Windows 上读它要打开文件，歌多或网络盘上很慢。
    /// </summary>
    public static IEnumerable<FileInfo> AudioFiles(string folder)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out var directory))
        {
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(directory).GetFileSystemInfos();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                // 单个子目录不可读时继续
                continue;
            }

            foreach (var entry in entries)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null) continue;
                if (entry is FileInfo file)
                {
                    if (LibraryScanner.SupportedExtensions.Contains(file.Extension)) yield return file;
                }
                else if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                {
                    pending.Push(entry.FullName);
                }
            }
        }
    }
}
