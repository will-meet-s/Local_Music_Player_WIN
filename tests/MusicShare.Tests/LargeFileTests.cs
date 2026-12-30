using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using MusicCore.Library;

namespace MusicShare.Tests;

/// <summary>读写磁盘多，单独跑，免得别的测试等超时。</summary>
[CollectionDefinition(nameof(LargeFileTests), DisableParallelization = true)]
public sealed class LargeFileCollection;

[Collection(nameof(LargeFileTests))]
public sealed class LargeFileTests : ServerFixture
{
    private string[] Files() => Directory.GetFiles(_music.Path, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_music.Path, f)).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static async Task<Browser> Login(ShareService service)
    {
        var browser = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(service.Snapshot.AccessCode!)).Status);
        return browser;
    }

    private static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// 等一个上传有结果，返回电脑端记录的状态。大文件写到磁盘上要时间，不能用别的测试的 5 秒、10 秒时限。
    /// </summary>
    private static async Task<string> Finished(Browser browser, string id)
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromMinutes(2); await Task.Delay(50))
        {
            var (_, body) = await browser.Json(HttpMethod.Get, "api/transfers/" + id);
            if (!body.Contains("\"active\"")) return body;
        }
        throw new TimeoutException("2 分钟还没有结果");
    }

    private static async Task<string> Upload(ShareService service, Browser browser, string name, byte[] content)
    {
        var id = Browser.NewId();
        await using var request = await RawRequest.Send(service,
            $"PUT /api/uploads/{id}?name={Uri.EscapeDataString(name)}", content.Length, content, browser.Cookie);
        return await Finished(browser, id);
    }

    /// <summary>
    /// TC-750-066：传到 10%、50%、90% 时扫描不到，歌曲列表里也没有；90% 时断开，60 秒后仍没有。
    /// 用例写的是 1 GB。能不能扫描到和大小无关，这里用 100 MB；每次停在要查的位置，所以不用限速。
    /// </summary>
    [Fact]
    public async Task PartialUpload_IsNeverListed_EvenAfterTheConnectionDrops()
    {
        const int size = 100 * 1024 * 1024;
        var service = await Started();
        using var browser = await Login(service);
        var id = Browser.NewId();
        var content = Bytes(size, 66);
        var running = await RawRequest.Send(service, $"PUT /api/uploads/{id}?name=big.flac", size, Array.Empty<byte>(),
            browser.Cookie);
        var sent = 0;

        async Task NotListed()
        {
            Assert.Empty(LibraryScanner.Scan(_music.Path));
            var (status, body) = await browser.Json(HttpMethod.Get, "api/songs");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("\"songs\":[]", body);
        }

        foreach (var percent in new[] { 10, 50, 90 })
        {
            var until = size / 100 * percent;
            await running.Write(content[sent..until]);
            sent = until;
            await WaitUntil(async () =>
                (await browser.Json(HttpMethod.Get, "api/transfers/" + id)).Body.Contains($"\"sent\":{until},"));
            Assert.EndsWith(".part", Assert.Single(Files()));
            await NotListed();
        }

        running.Reset();
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        await NotListed();
        _time.Advance(TimeSpan.FromSeconds(60));
        await NotListed();
        Assert.Empty(Files());
    }

    /// <summary>TC-750-049：真的传完 2 GB 整和少 1 字节的文件，内容一致。</summary>
    [Theory]
    [InlineData(2147483647)]
    [InlineData(2147483648)]
    public async Task UpToTwoGigabytes_IsStoredCompletely(long size)
    {
        var service = await Started();
        using var browser = await Login(service);
        var block = Bytes(4 * 1024 * 1024, 49);
        var id = Browser.NewId();
        await using var running = await RawRequest.Send(service, $"PUT /api/uploads/{id}?name=a.wav", size,
            Array.Empty<byte>(), browser.Cookie);
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        for (long sent = 0; sent < size;)
        {
            // 每块开头写上位置，块的先后错了也能查出来
            BitConverter.TryWriteBytes(block, sent);
            var part = size - sent >= block.Length ? block : block[..(int)(size - sent)];
            await running.Write(part);
            expected.AppendData(part);
            sent += part.Length;
        }
        Assert.Contains("\"result\":\"saved\"", await Finished(browser, id));
        Assert.Equal(new[] { "a.wav" }, Files());

        await using var saved = File.OpenRead(Path.Combine(_music.Path, "a.wav"));
        Assert.Equal(size, saved.Length);
        Assert.Equal(expected.GetHashAndReset(), await SHA256.HashDataAsync(saved));
    }

    /// <summary>TC-750-059：3 台设备同时传同一个 50 MB 的文件，20 轮，每轮只留一份。</summary>
    [Fact]
    public async Task SameLargeFileFromThreeDevices_IsStoredOnce_TwentyTimes()
    {
        var service = await Started();
        using var first = await Login(service);
        using var second = await Login(service);
        using var third = await Login(service);
        var data = Bytes(50 * 1024 * 1024, 59);

        for (var round = 0; round < 20; round++)
        {
            data[round] ^= 0xFF;
            var name = $"歌{round}.flac";
            var replies = await Task.WhenAll(new[] { first, second, third }.Select(d => Upload(service, d, name, data)));

            Assert.Single(replies, r => r.Contains("\"result\":\"saved\""));
            Assert.Equal(2, replies.Count(r => r.Contains("\"result\":\"exists\"")));
            // 状态先变，临时文件随后才删
            await WaitUntil(() => Files().SequenceEqual(new[] { name }));
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(_music.Path, name))));
            File.Delete(Path.Combine(_music.Path, name));
        }
    }

    /// <summary>TC-750-060：3 台设备同时传同名、内容不同的文件，3 份内容都在。</summary>
    [Fact]
    public async Task SameNameFromThreeDevices_KeepsAllThreeContents()
    {
        var service = await Started();
        using var first = await Login(service);
        using var second = await Login(service);
        using var third = await Login(service);
        var contents = Enumerable.Range(0, 3).Select(i => Bytes(5 * 1024 * 1024, 60 + i)).ToArray();

        await Task.WhenAll(new[] { first, second, third }.Select((d, i) => Upload(service, d, "同名.mp3", contents[i])));

        Assert.Equal(new[] { "同名 (1).mp3", "同名 (2).mp3", "同名.mp3" }, Files());
        Assert.Equal(contents.Select(c => Convert.ToHexString(SHA256.HashData(c))).Order(),
            Files().Select(f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_music.Path, f))))).Order());
    }
}
