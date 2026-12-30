namespace MusicShare.Tests;

public sealed class ShareTextsTests
{
    private static ShareSnapshot Snapshot(ShareState state, bool folderAvailable, bool hasAddress = true) =>
        new(state, null,
            hasAddress ? new[] { new ShareAddress("WLAN", "https://192.168.1.20:48760/") } : Array.Empty<ShareAddress>(),
            folderAvailable, 0);

    private const string NoLan = "没有可用的局域网，请连接 Wi-Fi 或网线";

    [Fact]
    public void ForSnapshot_NoLanWhileOn_SaysWhatToDo() =>
        Assert.Equal(NoLan, ShareTexts.ForSnapshot(Snapshot(ShareState.On, true, hasAddress: false)));

    [Fact]
    public void ForSnapshot_BothProblems_AreBothListed()
    {
        var text = ShareTexts.ForSnapshot(Snapshot(ShareState.On, false, hasAddress: false))!;

        Assert.Contains(NoLan, text);
        Assert.Contains("音乐文件夹不可用", text);
    }

    [Fact]
    public void AddressNotes_MatchTheDesignWording()
    {
        Assert.Equal("首次打开会提示连接不安全，这是正常的，选继续访问即可。手机夸克重新打开后可能会再提示一次。" +
                     "电脑：点『高级』，再点『继续前往』。iPhone：点『显示详细信息』，再点『访问此网站』。",
            ShareTexts.CertificateNote);
        Assert.Equal("其他设备打不开时，请在 Windows 防火墙中允许本软件", ShareTexts.FirewallNote);
        Assert.Equal("WLAN：https://192.168.1.20:48760/",
            ShareTexts.AddressLine(new ShareAddress("WLAN", "https://192.168.1.20:48760/")));
    }

    [Fact]
    public void ForStartError_EveryError_HasItsOwnChineseTextWithoutErrorCodes()
    {
        var errors = Enum.GetValues<ShareStartError>().Where(e => e != ShareStartError.None).ToArray();
        var texts = errors.Select(ShareTexts.ForStartError).ToArray();

        Assert.Equal(texts.Length, texts.Distinct().Count());
        Assert.All(texts, t => Assert.Matches(@"[\u4e00-\u9fff]", t));
        Assert.All(errors.Zip(texts), pair => Assert.DoesNotContain(pair.First.ToString(), pair.Second));
    }

    [Fact]
    public void ForStartError_None_IsEmpty() => Assert.Equal("", ShareTexts.ForStartError(ShareStartError.None));

    [Fact]
    public void ForSnapshot_FolderUnavailableWhileOn_SaysWhatToDo() =>
        Assert.Equal("音乐文件夹不可用，请重新接好硬盘或另选文件夹",
            ShareTexts.ForSnapshot(Snapshot(ShareState.On, folderAvailable: false)));

    [Theory]
    [InlineData(ShareState.On, true)]
    [InlineData(ShareState.Off, false)]
    [InlineData(ShareState.Starting, false)]
    [InlineData(ShareState.Stopping, false)]
    public void ForSnapshot_NothingWrong_IsNull(ShareState state, bool folderAvailable) =>
        Assert.Null(ShareTexts.ForSnapshot(Snapshot(state, folderAvailable)));

    [Fact]
    public void Prompts_MatchTheDesignWording()
    {
        Assert.Equal("请先选择音乐文件夹", ShareTexts.ChooseFolderFirst);
        Assert.Equal("选择文件夹", ShareTexts.ChooseFolderButton);
        Assert.Equal("取消", ShareTexts.CancelButton);
        Assert.Equal("正在传输 3 个文件，切换会中断", ShareTexts.SwitchFolderConfirm(3));
    }

    [Fact]
    public void StateTexts_TellOnFromOff()
    {
        Assert.Equal("网页传歌 · 开", ShareTexts.ButtonLabel(ShareState.On));
        Assert.Equal("网页传歌 · 关", ShareTexts.ButtonLabel(ShareState.Off));
        Assert.Equal("开启", ShareTexts.ToggleText(ShareState.Off));
        Assert.Equal("关闭", ShareTexts.ToggleText(ShareState.On));
        Assert.Equal(4, Enum.GetValues<ShareState>().Select(ShareTexts.StatusText).Distinct().Count());
    }

    [Fact]
    public void AccessCodeLine_ShowsTheCode() => Assert.Equal("访问码：042317", ShareTexts.AccessCodeLine("042317"));
}
