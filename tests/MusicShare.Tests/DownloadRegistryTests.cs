using MusicShare.Files;

namespace MusicShare.Tests;

/// <summary>SEC-04：记录超过 500 条时删记录最多的会话的，一个设备刷不掉别人的。</summary>
public sealed class DownloadRegistryTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly DownloadRegistry _registry;
    private int _ids;

    public DownloadRegistryTests() => _registry = new DownloadRegistry(_time);

    private Download Added(string session)
    {
        var download = new Download
        {
            Id = (_ids++).ToString("x32"),
            Session = session,
            Generation = "g",
            Path = "a.mp3",
            Size = 100,
            Modified = DateTime.UnixEpoch
        };
        Assert.True(_registry.Add(download));
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return download;
    }

    private bool Kept(Download download) => _registry.Find(download.Id, download.Session) is not null;

    [Fact]
    public void OneSessionFillingTheTable_DoesNotPushOutAnotherSessionsDownload()
    {
        var waiting = Added("甲");

        for (var i = 0; i < 505; i++) _registry.Cancel(Added("乙"));

        Assert.True(Kept(waiting));
        Assert.Equal(DownloadState.Waiting, _registry.Status(waiting).State);
    }

    /// <summary>记录最多的会话里，先删已经结束的，再删最旧的。</summary>
    [Fact]
    public void TheHeaviestSessionLosesEndedEntriesFirst_ThenTheOldest()
    {
        var first = Added("乙");
        var second = Added("乙");
        var ended = Added("乙");
        _registry.Cancel(ended);
        for (var i = 3; i < 500; i++) Added("乙");

        Added("乙");
        Assert.False(Kept(ended));
        Assert.True(Kept(first));

        Added("乙");
        Assert.False(Kept(first));
        Assert.True(Kept(second));
    }

    /// <summary>时钟分辨不出先后时，也不能把刚登记的这一条删掉。</summary>
    [Fact]
    public void TheNewDownloadIsNeverTheOneRemoved()
    {
        var all = new List<Download>();
        for (var i = 0; i < 600; i++)
        {
            var download = new Download
            {
                Id = i.ToString("x32"), Session = "甲", Generation = "g", Path = "a.mp3", Size = 100,
                Modified = DateTime.UnixEpoch
            };
            Assert.True(_registry.Add(download));
            all.Add(download);
            Assert.True(Kept(download));
        }
    }
}
