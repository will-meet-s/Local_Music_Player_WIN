using System.Collections.Concurrent;
using System.Collections.Specialized;
using MusicCore.Library;
using MusicCore.Models;
using MusicCore.Playback;
using MusicCore.Songlists;
using MusicCore.ViewModels;
using NAudio.Wave;
using Xunit;

namespace MusicCore.Tests;

/// <summary>
/// MPC-750 T-006：网页传来的歌进曲库（设计 4.5），对应 TC-750-074、127、128、129。
/// 视图模型在一个手工泵送的同步上下文上运行，相当于界面线程。
/// </summary>
public sealed class PlayerViewModelUploadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "upload-vm-" + Guid.NewGuid().ToString("N"));
    private readonly string _music;
    private readonly UiThread _ui = new();
    private readonly FakeWavePlayer _output = new();
    private readonly List<PlayerViewModel> _viewModels = new();

    public PlayerViewModelUploadTests()
    {
        _music = Path.Combine(_root, "music");
        Directory.CreateDirectory(_music);
    }

    public void Dispose()
    {
        foreach (var vm in _viewModels) vm.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* 清理失败不影响测试结论 */ }
    }

    // ── 播放列表和播放顺序不受影响（TC-750-127）──

    [Theory]
    [InlineData(PlayMode.Sequential, false)]
    [InlineData(PlayMode.Sequential, true)]
    [InlineData(PlayMode.Shuffle, false)]
    [InlineData(PlayMode.Shuffle, true)]
    public void Upload_WhilePlaying_KeepsPlaylistAndPlayOrder(PlayMode mode, bool independent) => OnUi(() =>
    {
        var vm = Loaded("b.wav", "d.wav", "f.wav", "h.wav", "j.wav");
        vm.PlayMode = mode;
        Play(vm, 1);
        if (independent) vm.MoveInNowPlaying(3, 4);
        Assert.Equal(independent ? NowPlayingState.Independent : NowPlayingState.FollowLibrary, vm.NowPlaying.State);

        var items = Names(vm.NowPlaying.Items);
        var order = vm.NowPlaying.Queue.CurrentOrder.ToArray();
        var current = vm.NowPlaying.CurrentIndex;
        var playing = vm.PlayingTrack;

        Upload(vm, Wav("a.wav"), Wav("c.wav"), Wav("z.wav"));

        Assert.Equal(new[] { "a", "b", "c", "d", "f", "h", "j", "z" }, Names(vm.Tracks));
        Assert.Equal(8, vm.LibraryCount);
        Assert.Equal(items, Names(vm.NowPlaying.Items));
        Assert.Equal(order, vm.NowPlaying.Queue.CurrentOrder);
        Assert.Equal(current, vm.NowPlaying.CurrentIndex);
        Assert.Equal(current, vm.NowPlayingIndex);
        Assert.Same(playing, vm.PlayingTrack);
        Assert.True(vm.IsPlaying);
        // 曲库里前面插进了歌，高亮仍然指着正在放的那首
        Assert.Same(playing, vm.Tracks[vm.CurrentIndex]);
        Assert.All(vm.Library, t => Assert.True(t.MetadataLoaded));
    });

    [Fact]
    public void Upload_BeforeGaplessSwitch_PlaysTheSameNextSong() => OnUi(() =>
    {
        var vm = Loaded("b.wav", "d.wav");
        Play(vm, 0);

        // 「c」在曲库里排在当前这首和下一首之间
        Upload(vm, Wav("c.wav"));
        _ui.PumpUntil(() =>
        {
            _output.Pump();
            return vm.PlayingTrack!.Title != "b";
        });

        Assert.Equal("d", vm.PlayingTrack!.Title);
    });

    [Fact]
    public void Upload_InsertsRows_WithoutRefillingTheList() => OnUi(() =>
    {
        var vm = Loaded("b.wav", "d.wav");
        var actions = new List<NotifyCollectionChangedAction>();
        vm.Tracks.CollectionChanged += (_, e) => actions.Add(e.Action);

        Upload(vm, Wav("a.wav"), Wav("c.wav"));

        // 清空重填会让界面跳回顶部、丢掉多选
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add }, actions);
        Assert.Equal(new[] { "a", "b", "c", "d" }, Names(vm.Tracks));
    });

    // ── 哪些要忽略 ──

    [Fact]
    public void Upload_ForAnotherFolder_IsIgnored() => OnUi(() =>
    {
        var vm = Loaded("b.wav");

        vm.AddUploadedFiles(Path.Combine(_root, "别的文件夹"), new[] { Wav("a.wav") });
        _ui.Drain();

        Assert.Equal(1, vm.LibraryCount);
    });

    [Fact]
    public void Upload_FolderWithTrailingSeparator_IsTheSameFolder() => OnUi(() =>
    {
        var vm = Loaded("b.wav");

        vm.AddUploadedFiles(_music + Path.DirectorySeparatorChar, new[] { Wav("a.wav") });

        Assert.Equal(2, vm.LibraryCount);
    });

    [Fact]
    public void Upload_AlreadyInLibrary_IsNotAddedAgain() => OnUi(() => // TC-750-074
    {
        var vm = Loaded("b.wav");
        Play(vm, 0);
        var existing = Path.Combine(_music, "b.wav");
        var added = Wav("a.wav");

        Upload(vm, existing, added, added);
        Upload(vm, added);

        Assert.Equal(new[] { "a", "b" }, Names(vm.Tracks));
        Assert.Equal(2, vm.LibraryCount);
        // 原来就有的歌不能因此从播放列表里消失
        vm.LoadMetadata = Titled(new() { ["b"] = "b" });
        vm.SortOrder = TrackSortOrder.FileOrder;
        Assert.Contains("b", Names(vm.NowPlaying.Items));
    });

    [Fact]
    public void Upload_SamePathAsAMissingSongInASonglist_ReusesTheObjectAndMarksItAvailable() => OnUi(() =>
    {
        var vm = Loaded("b.wav");
        var path = Path.Combine(_music, "a.wav");
        var fromSonglist = vm.Catalog.Resolve(path, "旧标题", null, null, 0);
        fromSonglist.IsAvailable = false;

        Upload(vm, Wav("a.wav"));

        Assert.Same(fromSonglist, vm.Library.Single(t => t.Path == path));
        Assert.True(fromSonglist.IsAvailable);
        Assert.Equal("a", fromSonglist.Title);
    });

    // ── 搜索、排序 ──

    [Fact]
    public void Upload_WhileSearching_ShowsOnlyMatches() => OnUi(() =>
    {
        var vm = Loaded("keep.wav", "other.wav");
        vm.SearchText = "keep";

        Upload(vm, Wav("keep2.wav"), Wav("new.wav"));

        Assert.Equal(new[] { "keep", "keep2" }, Names(vm.Tracks));
        Assert.Equal(4, vm.LibraryCount);
        Assert.Equal(new[] { "keep" }, Names(vm.NowPlaying.Items));
    });

    [Fact]
    public void Upload_SortedByTitle_IsPlacedByItsRealTitle() => OnUi(() =>
    {
        var titles = new Dictionary<string, string> { ["1"] = "乙", ["2"] = "丁", ["9"] = "甲" };
        var vm = Create();
        vm.LoadMetadata = Titled(titles);
        vm.SortOrder = TrackSortOrder.Title;
        Wav("1.wav");
        Wav("2.wav");
        Scan(vm);
        var before = Names(vm.NowPlaying.Items);

        Upload(vm, Wav("9.wav")); // 按文件名排最后，按标题要插到别处

        var expected = titles.Values.Order(NaturalStringComparer.Instance).ToArray();
        Assert.Equal(expected, Names(vm.Tracks));
        Assert.Equal(before, Names(vm.NowPlaying.Items));
    });

    // ── 扫描、读取元数据期间上传（TC-750-128）──

    [Theory]
    [InlineData(true)]  // 扫描看到了这个文件
    [InlineData(false)] // 扫描没看到
    public void Upload_DuringScanAndMetadataRead_IsAddedOnce_AndStaysOutOfThePlaylist(bool seenByScan) => OnUi(() =>
    {
        var titles = new Dictionary<string, string>
            { ["1"] = "丙", ["2"] = "甲", ["3"] = "戊", ["d"] = "乙", ["b"] = "丁" };
        using var gate = new ManualResetEventSlim();
        var vm = Create();
        vm.LoadMetadata = path =>
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            return Titled(titles)(path);
        };
        vm.SortOrder = TrackSortOrder.Title;
        Wav("1.wav");
        Wav("2.wav");
        Wav("3.wav");

        var first = Path.Combine(_music, "d.wav");
        if (seenByScan) Wav("d.wav");
        vm.Scan(_music);
        if (!seenByScan)
        {
            Thread.Sleep(300); // 列文件在线程池上做完了，结果还没交回来
            Wav("d.wav");
        }
        Assert.True(vm.IsScanning);
        vm.AddUploadedFiles(_music, new[] { first });

        _ui.PumpUntil(() => !vm.IsScanning);
        Assert.Equal(1, vm.Library.Count(t => t.Path == first));

        // 原有歌曲和第一首的元数据还没读完
        var second = Wav("b.wav");
        vm.AddUploadedFiles(_music, new[] { second });
        gate.Set();
        _ui.PumpUntil(() => vm.Library.All(t => t.MetadataLoaded));
        _ui.Drain();

        Assert.Equal(5, vm.LibraryCount);
        Assert.Equal(new[] { "甲", "乙", "丙", "丁", "戊" }.Order(NaturalStringComparer.Instance),
            Names(vm.Tracks));
        // 和没有上传时一样：原有三首，按标题排
        Assert.Equal(new[] { "甲", "丙", "戊" }.Order(NaturalStringComparer.Instance),
            Names(vm.NowPlaying.Items));
    });

    // ── 用户自己操作后恢复跟随（设计 4.5 第 6 步）──

    [Theory]
    [InlineData("sort")]
    [InlineData("direction")]
    [InlineData("search")]
    [InlineData("refresh")]
    [InlineData("play")]
    [InlineData("folder")]
    public void UserAction_BringsUploadedSongsIntoTheFollowingPlaylist(string action) => OnUi(() =>
    {
        var vm = Loaded("b.wav", "d.wav");
        Upload(vm, Wav("a.wav"));
        Assert.Equal(new[] { "b", "d" }, Names(vm.NowPlaying.Items));

        switch (action)
        {
            case "sort":
                vm.SortOrder = TrackSortOrder.Title;
                break;
            case "direction":
                vm.SortAscending = false;
                break;
            case "search":
                vm.SearchText = "a";
                break;
            case "refresh":
                vm.RefreshLibrary();
                break;
            case "play":
                Play(vm, 0);
                break;
            case "folder":
                var other = Path.Combine(_root, "other");
                Directory.CreateDirectory(other);
                vm.Scan(other);
                _ui.PumpUntil(() => !vm.IsScanning);
                vm.Scan(_music);
                break;
        }
        _ui.PumpUntil(() => !vm.IsScanning);
        _ui.Drain();

        Assert.Contains("a", Names(vm.NowPlaying.Items));
        Assert.Equal(Names(vm.Tracks), Names(vm.NowPlaying.Items));
    });

    // ── 原来是空文件夹 ──

    [Theory]
    [InlineData(PlayMode.Sequential)]
    [InlineData(PlayMode.Shuffle)]
    public void PlayButton_AfterUploadIntoAnEmptyFolder_StartsPlaying(PlayMode mode) => OnUi(() =>
    {
        var vm = Loaded();
        vm.PlayMode = mode;
        Upload(vm, Wav("a.wav"), Wav("b.wav"));
        Assert.Empty(vm.NowPlaying.Items);

        vm.TogglePlayPause();

        Assert.True(vm.IsPlaying);
        Assert.Equal(new[] { "a", "b" }, Names(vm.NowPlaying.Items));
        if (mode == PlayMode.Sequential) Assert.Equal("a", vm.PlayingTrack!.Title);
    });

    [Fact]
    public void PlayButton_WhenThePlaylistHasSongs_DoesNotAddTheUploadedOnes() => OnUi(() =>
    {
        var vm = Loaded("b.wav");
        Upload(vm, Wav("a.wav"));

        vm.TogglePlayPause();

        Assert.Equal("b", vm.PlayingTrack!.Title);
        Assert.Equal(new[] { "b" }, Names(vm.NowPlaying.Items));
    });

    [Fact]
    public void PlayButton_AfterTheUserClearedThePlaylist_DoesNotRefillIt() => OnUi(() =>
    {
        var vm = Loaded("b.wav");
        Upload(vm, Wav("a.wav"));
        vm.ClearNowPlaying(); // 清空后是独立状态

        vm.TogglePlayPause();

        Assert.False(vm.IsPlaying);
        Assert.Empty(vm.NowPlaying.Items);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 空文件夹还在扫描时传来，扫描没看到
    public void Upload_IntoAnEmptyFolder_ClearsTheNoAudioMessage(bool duringScan) => OnUi(() =>
    {
        var vm = Create();
        if (duringScan)
        {
            vm.Scan(_music);
            Thread.Sleep(300);
            var path = Wav("a.wav");
            vm.AddUploadedFiles(_music, new[] { path });
            _ui.PumpUntil(() => !vm.IsScanning && vm.LibraryCount == 1);
        }
        else
        {
            Scan(vm);
            Assert.Equal(PlayerViewModel.NoAudioInFolderMessage, vm.ErrorMessage);
            Upload(vm, Wav("a.wav"));
        }

        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public void Upload_DoesNotClearOtherErrors() => OnUi(() =>
    {
        var vm = Loaded();
        vm.ErrorMessage = "别的错误";

        Upload(vm, Wav("a.wav"));

        Assert.Equal("别的错误", vm.ErrorMessage);
    });

    // ── 内容不是音频、读取元数据出错（TC-750-129）──

    [Fact]
    public void Upload_FilesThatAreNotAudio_AreListed_AndOthersStillHaveMetadata() => OnUi(() =>
    {
        var vm = Loaded("b.wav");
        var text = Path.Combine(_music, "假.mp3");
        File.WriteAllText(text, "这是一段文字");
        var image = Path.Combine(_music, "假.flac");
        File.WriteAllBytes(image, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 });
        var good = Wav("c.wav");

        vm.AddUploadedFiles(_music, new[] { text, image, good });
        _ui.PumpUntil(() => vm.Library.All(t => t.MetadataLoaded));

        Assert.Equal(4, vm.LibraryCount);
        Assert.True(vm.Library.Single(t => t.Path == good).Duration > 0);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnexpectedMetadataError_DoesNotStopTheOtherSongs(bool uploaded) => OnUi(() =>
    {
        var vm = Create();
        vm.LoadMetadata = path => Path.GetFileName(path) == "a.wav"
            ? throw new InvalidOperationException("坏文件")
            : new Track(path) { Title = "读到了", MetadataLoaded = true };
        string[] names = { "a.wav", "b.wav", "c.wav" };

        if (uploaded)
        {
            Scan(vm);
            vm.AddUploadedFiles(_music, names.Select(Wav).ToArray());
        }
        else
        {
            foreach (var name in names) Wav(name);
            vm.Scan(_music);
        }
        _ui.PumpUntil(() => vm.LibraryCount == 3 && vm.Library.Count(t => t.Title == "读到了") == 2);

        Assert.False(vm.Library.Single(t => Path.GetFileName(t.Path) == "a.wav").MetadataLoaded);
    });

    // ── 读得太久的歌（设计 v1.3.17）──

    [Fact]
    public void SongThatTakesTooLong_IsLeftAfter30Seconds_AndNotReadAgain() => OnUi(() =>
    {
        var time = new ManualTimeProvider();
        using var stuck = new ManualResetEventSlim();
        var log = new ConcurrentQueue<string>();
        SonglistService.Diagnostic = (_, message) => log.Enqueue(message);
        var reads = 0;
        try
        {
            var vm = Create();
            vm.Reader = new MetadataReader(time);
            vm.LoadMetadata = path =>
            {
                if (Path.GetFileName(path) == "a.wav")
                {
                    Interlocked.Increment(ref reads);
                    stuck.Wait(TimeSpan.FromSeconds(30));
                }
                return new Track(path) { Title = "读到了", MetadataLoaded = true };
            };
            Wav("a.wav");
            Wav("b.wav");
            vm.Scan(_music);
            _ui.PumpUntil(() => Volatile.Read(ref reads) == 1 && time.Waiting == 1);
            Assert.DoesNotContain(vm.Library, t => t.MetadataLoaded);

            time.Advance(TimeSpan.FromSeconds(30));
            _ui.PumpUntil(() => vm.Library.All(t => t.MetadataLoaded));

            Assert.Equal(new[] { "a", "读到了" }, Names(vm.Library));
            Assert.Contains("[Metadata] TimeoutException", log);

            vm.Scan(_music);
            _ui.PumpUntil(() => !vm.IsScanning);
            _ui.Drain();
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally
        {
            stuck.Set();
            SonglistService.Diagnostic = null;
        }
    });

    // ── 辅助 ──

    /// <summary>
    /// 手工同步上下文只在测试体内装着：留到测试方法返回以后，xunit 自己的续体会排进没人泵送的队列。
    /// </summary>
    private void OnUi(Action test)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_ui);
        try
        {
            test();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private PlayerViewModel Create()
    {
        var state = Path.Combine(_root, "state" + _viewModels.Count);
        Directory.CreateDirectory(state);
        var vm = new PlayerViewModel(null, Path.Combine(state, "settings.json"), Path.Combine(state, "nowplaying.json"));
        vm.Engine.OutputFactory = (_, _) => _output;
        _viewModels.Add(vm);
        return vm;
    }

    private PlayerViewModel Loaded(params string[] names)
    {
        var vm = Create();
        foreach (var name in names) Wav(name);
        Scan(vm);
        return vm;
    }

    private void Scan(PlayerViewModel vm)
    {
        vm.Scan(_music);
        _ui.PumpUntil(() => !vm.IsScanning && vm.Library.All(t => t.MetadataLoaded));
        _ui.Drain();
    }

    private void Upload(PlayerViewModel vm, params string[] paths)
    {
        vm.AddUploadedFiles(_music, paths);
        _ui.PumpUntil(() => vm.Library.All(t => t.MetadataLoaded));
        _ui.Drain();
    }

    private void Play(PlayerViewModel vm, int index)
    {
        var task = vm.PlayAt(index);
        _ui.PumpUntil(() => task.IsCompleted);
        _ui.Drain();
        Assert.True(vm.IsPlaying);
    }

    private string Wav(string name)
    {
        var path = Path.Combine(_music, name);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        var samples = new float[4800 * 2];
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static Func<string, Track> Titled(Dictionary<string, string> titles) => path =>
        new Track(path) { Title = titles[Path.GetFileNameWithoutExtension(path)], MetadataLoaded = true };

    private static string[] Names(IEnumerable<Track> tracks) => tracks.Select(t => t.Title).ToArray();

    private sealed class UiThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Drain()
        {
            while (_queue.TryTake(out var item)) item.Callback(item.State);
        }

        public void PumpUntil(Func<bool> done)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!done())
            {
                Assert.True(DateTime.UtcNow < deadline, "等待超时");
                if (_queue.TryTake(out var item, 10)) item.Callback(item.State);
            }
        }
    }

    private sealed class FakeWavePlayer : IWavePlayer
    {
        private IWaveProvider? _provider;
        public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
        public float Volume { get; set; } = 1f;
        public WaveFormat OutputWaveFormat => _provider?.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }

        public void Init(IWaveProvider waveProvider) => _provider = waveProvider;
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => PlaybackState = PlaybackState.Stopped;

        /// <summary>相当于音频线程取一次数据。</summary>
        public void Pump() => _provider?.Read(new byte[4096], 0, 4096);

        public void Dispose() { }
    }
}
