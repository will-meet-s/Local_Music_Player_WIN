using MusicCore.Library;
using MusicCore.Models;
using MusicCore.Songlists;
using MusicCore.ViewModels;
using NAudio.Wave;
using Xunit;

namespace MusicCore.Tests;

/// <summary>覆盖 T-003 方案 v6 §4.4「文件存在」这一支——需要一个真实的音频文件才能让
/// <see cref="MetadataLoader.Load"/> 走到正常读取路径，所以单独放一个文件，依赖 NAudio
/// （沿用 <see cref="PlayerEngineGaplessTests"/> 生成测试 wav 的写法）。
/// 「文件不存在」那一支不需要真实音频文件，在 <see cref="SonglistDetailViewModelTests"/> 里。</summary>
public sealed class SonglistDetailViewModelMetadataTests : IDisposable
{
    private readonly string _dir;

    public SonglistDetailViewModelMetadataTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SonglistDetailViewModelMetadataTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* 清理失败不影响测试结论 */ }
    }

    [Fact]
    public async Task LoadMetadataAsync_FileExists_ReadsRealMetadataAndWritesOnce()
    {
        var wavPath = Path.Combine(_dir, "real.wav");
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        using (var writer = new WaveFileWriter(wavPath, format))
        {
            var samples = new float[(int)(0.05 * format.SampleRate) * format.Channels];
            writer.WriteSamples(samples, 0, samples.Length);
        }

        var service = new SonglistService(_dir);
        await service.LoadAllAsync();
        var created = await service.CreateAsync("测试歌单");
        var id = created.Value!.Id;

        var stale = new Track(wavPath) { Title = "Old Title", Artist = "Old Artist", Album = "Old Album", Duration = 0 };
        await service.AddTracksAsync(id, new[] { stale });

        var path = Path.Combine(_dir, $"{id:N}.json");
        var writeTimeBeforeLoad = File.GetLastWriteTimeUtc(path);

        var vm = new SonglistDetailViewModel(service, new TrackCatalog(), id);
        await vm.LoadMetadataAsync();

        Assert.True(File.GetLastWriteTimeUtc(path) > writeTimeBeforeLoad, "缓存字段变了应该触发一次写盘");

        var entry = service.GetEntries(id).Single();
        Assert.Equal("real", entry.Title); // wav 一般没有内嵌标签，标题降级为文件名
        Assert.True(entry.Duration > 0);
        Assert.True(vm.Displayed.Single().MetadataLoaded);
    }

    /// <summary>网页传来的文件可能根本不是音频：一首读出错，后面的照常读，出错那首的缓存不动（MPC-750 设计 v1.3.8）。</summary>
    [Fact]
    public async Task LoadMetadataAsync_UnexpectedError_ContinuesAndKeepsThatSongsCache()
    {
        var bad = Path.Combine(_dir, "bad.mp3");
        var good = Path.Combine(_dir, "good.mp3");
        File.WriteAllText(bad, "x");
        File.WriteAllText(good, "x");

        var service = new SonglistService(_dir);
        await service.LoadAllAsync();
        var id = (await service.CreateAsync("测试歌单")).Value!.Id;
        await service.AddTracksAsync(id, new[]
        {
            new Track(bad) { Title = "坏的旧标题" },
            new Track(good) { Title = "好的旧标题" },
        });

        using var vm = new SonglistDetailViewModel(service, new TrackCatalog(), id)
        {
            LoadMetadata = path => path == bad
                ? throw new InvalidOperationException("坏文件")
                : new Track(path) { Title = "读到的标题", MetadataLoaded = true },
        };
        await vm.LoadMetadataAsync();

        Assert.Equal(new[] { "坏的旧标题", "读到的标题" }, service.GetEntries(id).Select(e => e.Title));
        Assert.Equal(new[] { false, true }, vm.Displayed.Select(t => t.MetadataLoaded));
    }

    /// <summary>
    /// 读得太久的那首不再等，接着读下一首（设计 v1.3.17）。歌单里缓存的歌名保留着：超时不代表文件坏了，
    /// 清掉就找不回来了。
    /// </summary>
    [Fact]
    public async Task LoadMetadataAsync_SlowSong_IsLeftAfter30Seconds_AndKeepsItsCache()
    {
        var slow = Path.Combine(_dir, "slow.mp3");
        var good = Path.Combine(_dir, "good.mp3");
        File.WriteAllText(slow, "x");
        File.WriteAllText(good, "x");
        var service = new SonglistService(_dir);
        await service.LoadAllAsync();
        var id = (await service.CreateAsync("测试歌单")).Value!.Id;
        await service.AddTracksAsync(id, new[]
        {
            new Track(slow) { Title = "慢的旧标题" },
            new Track(good) { Title = "好的旧标题" },
        });

        var time = new ManualTimeProvider();
        var reader = new MetadataReader(time);
        using var stuck = new ManualResetEventSlim();
        var reads = 0;
        Func<string, Track> load = path =>
        {
            if (path == slow)
            {
                Interlocked.Increment(ref reads);
                stuck.Wait(TimeSpan.FromSeconds(30));
            }
            return new Track(path) { Title = "读到的标题", MetadataLoaded = true };
        };
        var catalog = new TrackCatalog();
        try
        {
            using var vm = new SonglistDetailViewModel(service, catalog, id) { Reader = reader, LoadMetadata = load };
            var loading = vm.LoadMetadataAsync();
            for (var i = 0; i < 500 && !(Volatile.Read(ref reads) == 1 && time.Waiting == 1); i++) await Task.Delay(10);

            time.Advance(TimeSpan.FromSeconds(30));
            await loading.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(new[] { "慢的旧标题", "读到的标题" }, service.GetEntries(id).Select(e => e.Title));
            Assert.All(vm.Displayed, t => Assert.True(t.MetadataLoaded));

            using var again = new SonglistDetailViewModel(service, catalog, id) { Reader = reader, LoadMetadata = load };
            await again.LoadMetadataAsync();
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally
        {
            stuck.Set();
        }
    }

    [Fact]
    public async Task LoadMetadataAsync_Cancellation_StillThrows()
    {
        var path = Path.Combine(_dir, "a.mp3");
        File.WriteAllText(path, "x");
        var service = new SonglistService(_dir);
        await service.LoadAllAsync();
        var id = (await service.CreateAsync("测试歌单")).Value!.Id;
        await service.AddTracksAsync(id, new[] { new Track(path) });

        using var vm = new SonglistDetailViewModel(service, new TrackCatalog(), id)
        {
            LoadMetadata = _ => throw new OperationCanceledException(),
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.LoadMetadataAsync());
    }
}
