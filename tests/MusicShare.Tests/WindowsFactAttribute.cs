namespace MusicShare.Tests;

/// <summary>只能在 Windows 上验证的用例（DPAPI）。别的系统上显示为「已跳过」，由 GitHub 构建执行。</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "DPAPI 只在 Windows 上可用";
    }
}
