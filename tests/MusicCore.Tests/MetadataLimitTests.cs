using MusicCore.Library;
using MusicCore.Models;
using Xunit;

namespace MusicCore.Tests;

/// <summary>SEC-03：超过上限的内容当作没有（设计 v1.3.16 第 3 节）。</summary>
public sealed class MetadataLimitTests : IDisposable
{
    private const int MaxArtwork = 20 * 1024 * 1024;

    private readonly string _dir = Directory.CreateTempSubdirectory("wmp-metadata-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Track Load(string name, byte[] content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        return MetadataLoader.Load(path);
    }

    private Track LoadMp3(params byte[][] frames) => Load("歌.mp3", AudioBytes.WithTag("mp3", AudioBytes.Id3(frames)));

    [Theory]
    [InlineData(MaxArtwork, true)]
    [InlineData(MaxArtwork + 1, false)]
    public void Artwork_IsKeptUpTo20Megabytes(int size, bool kept)
    {
        var track = LoadMp3(AudioBytes.Text("TIT2", "歌名"), AudioBytes.Picture(size));

        Assert.Equal(kept ? size : null, track.Artwork?.Length);
        Assert.Equal("歌名", track.Title);
    }

    /// <summary>读标签和封面总共要读超过 64 MB 的文件，和坏文件一样只显示文件名。</summary>
    [Fact]
    public void MoreThan64MegabytesToRead_OnlyShowsTheFileName()
    {
        var track = LoadMp3(AudioBytes.Text("TIT2", "歌名"), AudioBytes.Text("TPE1", "歌手"),
            AudioBytes.Picture(64 * 1024 * 1024));

        Assert.Equal(("歌", null, null), (track.Title, track.Artist, track.Artwork));
        Assert.True(track.MetadataLoaded);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void TitleArtistAndAlbum_AreKeptUpTo1000Characters(int length, bool kept)
    {
        var text = new string('长', length);

        var track = LoadMp3(AudioBytes.Text("TIT2", text), AudioBytes.Text("TPE1", text),
            AudioBytes.Text("TALB", text));

        Assert.Equal((kept ? text : "歌", kept ? text : null, kept ? text : null),
            (track.Title, track.Artist, track.Album));
    }

    [Theory]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    public void EmbeddedLyrics_AreKeptUpToOneMillionCharacters(int length, bool kept)
    {
        var text = new string('a', length);

        var track = LoadMp3(AudioBytes.Lyrics(text));

        Assert.Equal(kept ? text : null, track.EmbeddedLyrics);
    }

    /// <summary>flac 的自定义歌词字段走另一条读取路径，上限一样。</summary>
    [Theory]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    public void VorbisLyrics_HaveTheSameLimit(int length, bool kept)
    {
        var text = new string('a', length);

        var track = Load("歌.flac", AudioBytes.FlacWithComment("UNSYNCEDLYRICS", text));

        Assert.Equal(kept ? text : null, track.EmbeddedLyrics);
    }

    /// <summary>读的时候别人不能改这个文件，读完就关掉。</summary>
    [Fact]
    public void TheFileIsClosedAfterLoading()
    {
        LoadMp3(AudioBytes.Text("TIT2", "歌名"));

        using var stream = new FileStream(Path.Combine(_dir, "歌.mp3"), FileMode.Open, FileAccess.ReadWrite,
            FileShare.None);
    }
}
