namespace MusicShare;

/// <summary>软件侧的全部提示文字（MPC-750 设计 2.2）。放在这里是为了能自动测试，界面只负责显示。</summary>
public static class ShareTexts
{
    public const string Title = "网页传歌";
    public const string ChooseFolderFirst = "请先选择音乐文件夹";
    public const string ChooseFolderButton = "选择文件夹";
    public const string CancelButton = "取消";
    public const string SwitchFolderButton = "切换";
    public const string CertificateNote =
        "首次打开会提示连接不安全，这是正常的，选继续访问即可。手机夸克重新打开后可能会再提示一次。" +
        "电脑：点『高级』，再点『继续前往』。iPhone：点『显示详细信息』，再点『访问此网站』。";
    public const string FirewallNote = "其他设备打不开时，请在 Windows 防火墙中允许本软件";
    public const string QrNote = "请每次用同一个浏览器打开，否则不会显示下载过哪些歌；微信、钉钉等 App 里打开时下载可能受限";
    public const string QrAddressLabel = "二维码对应的地址";

    public static string AccessCodeLine(string code) => $"访问码：{code}";

    public static string AddressLine(ShareAddress address) => $"{address.NetworkName}：{address.Url}";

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
    public static string? ForSnapshot(ShareSnapshot snapshot)
    {
        if (snapshot.State != ShareState.On) return null;

        var problems = new List<string>(2);
        if (!snapshot.FolderAvailable) problems.Add("音乐文件夹不可用，请重新接好硬盘或另选文件夹");
        if (snapshot.Addresses.Count == 0) problems.Add("没有可用的局域网，请连接 Wi-Fi 或网线");
        return problems.Count == 0 ? null : string.Join('\n', problems);
    }

    public static string SwitchFolderConfirm(int activeTransfers) => $"正在传输 {activeTransfers} 个文件，切换会中断";
}
