namespace MusicShare;

/// <summary>软件侧的全部提示文字（MPC-750 设计 2.2）。放在这里是为了能自动测试，界面只负责显示。</summary>
public static class ShareTexts
{
    public const string Title = "网页传歌";
    public const string ChooseFolderFirst = "请先选择音乐文件夹";
    public const string ChooseFolderButton = "选择文件夹";
    public const string CancelButton = "取消";
    public const string SwitchFolderButton = "切换";

    public static string ButtonLabel(ShareState state) => $"{Title} · {(state == ShareState.On ? "开" : "关")}";

    public static string StatusText(ShareState state) => state switch
    {
        ShareState.Off => "已关闭，其他设备打不开网页",
        ShareState.Starting => "正在开启…",
        ShareState.On => "已开启",
        _ => "正在关闭…"
    };

    public static string ToggleText(ShareState state) => state is ShareState.On or ShareState.Stopping ? "关闭" : "开启";

    /// <summary>原因和下一步。</summary>
    public static string ForStartError(ShareStartError error) => error switch
    {
        ShareStartError.None => "",
        ShareStartError.FolderMissing => "音乐文件夹不存在或已移走，请先选择音乐文件夹",
        ShareStartError.PortUnavailable => "没有可用的网络端口，请关闭占用端口的程序后再开启",
        ShareStartError.CertificateFailed => "无法生成或读取加密证书，请重启软件后再开启",
        _ => "开启失败，请重启软件后再试"
    };

    /// <summary>开启期间需要用户处理的问题；正常时为 null。</summary>
    public static string? ForSnapshot(ShareSnapshot snapshot) =>
        snapshot is { State: ShareState.On, FolderAvailable: false }
            ? "音乐文件夹不可用，请重新接好硬盘或另选文件夹"
            : null;

    public static string SwitchFolderConfirm(int activeTransfers) => $"正在传输 {activeTransfers} 个文件，切换会中断";
}
