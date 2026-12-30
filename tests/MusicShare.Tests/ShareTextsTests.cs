namespace MusicShare.Tests;

public sealed class ShareTextsTests
{
    private static ShareSnapshot Snapshot(ShareState state, bool folderAvailable) =>
        new(state, null, Array.Empty<ShareAddress>(), folderAvailable, 0);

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
}
