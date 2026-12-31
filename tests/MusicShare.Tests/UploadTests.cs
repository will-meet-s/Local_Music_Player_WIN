using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MusicCore.Library;
using MusicShare.Files;

namespace MusicShare.Tests;

public sealed class UploadTests : ServerFixture
{
    private const string Temp = ".wmpshare-tmp";

    private long _free = long.MaxValue / 2;
    private int? _writeError;
    private bool _readOnly;
    private bool _brokenFreeSpace;
    private SlowCloseStream? _slowClose;

    /// <summary>开启并登录。</summary>
    private async Task<(ShareService Service, Browser Browser)> Ready()
    {
        var service = Create(e =>
        {
            e.FreeSpace = _ => _brokenFreeSpace ? throw new InvalidOperationException() : _free;
            e.CreatePart = path =>
                _readOnly ? throw new UnauthorizedAccessException()
                : _writeError is { } code ? new FailingStream(UploadStore.OpenNewFile(path), code)
                : _slowClose is { } slow ? slow.Wrap(UploadStore.OpenNewFile(path))
                : UploadStore.OpenNewFile(path);
        });
        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));
        return (service, await Login(service));
    }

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

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private string InMusic(params string[] parts) => Path.Combine(parts.Prepend(_music.Path).ToArray());

    private string Full(string name) => Path.GetFullPath(InMusic(name));

    private void Put(string name, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InMusic(name))!);
        File.WriteAllBytes(InMusic(name), data);
    }

    /// <summary>音乐文件夹里的全部文件（含临时目录里的）。</summary>
    private string[] Files() => Directory.GetFiles(_music.Path, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_music.Path, f)).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static object Ask(string name, long size, string? sha256 = null) => new { name, size, sha256 };

    private static Task<(HttpStatusCode Status, string Body)> Check(Browser browser, string name, long size,
        string? sha256 = null) => browser.Json(HttpMethod.Post, "api/uploads/check", Ask(name, size, sha256));

    private static Task<(HttpStatusCode Status, string Body)> Status(Browser browser, string id) =>
        browser.Json(HttpMethod.Get, "api/transfers/" + id);

    private static Task<(HttpStatusCode Status, string Body)> Cancel(Browser browser, string id) =>
        browser.Json(HttpMethod.Post, $"api/transfers/{id}/cancel");

    private static (HttpStatusCode, string) Ok(string body) => (HttpStatusCode.OK, body);

    private static (HttpStatusCode, string) Error(HttpStatusCode status, string error) =>
        (status, $"{{\"error\":\"{error}\"}}");

    /// <summary>发出请求头和前面一小段内容，停在传输中。</summary>
    private static async Task<(RawRequest Request, string Id)> HalfUpload(ShareService service, Browser browser,
        long declared = 1000, string name = "a.mp3")
    {
        var id = Browser.NewId();
        var request = await RawRequest.Send(service, $"PUT /api/uploads/{id}?name={name}", declared, new byte[16],
            browser.Cookie);
        await WaitUntil(async () => (await Status(browser, id)).Body.Contains("\"sent\":16"));
        return (request, id);
    }

    [Fact]
    public async Task Upload_SavesTheExactContent_AtTheTopLevel()
    {
        var (_, browser) = await Ready();
        var data = Bytes(700_000, 1);

        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "新歌.mp3", data.Length));
        var id = Browser.NewId();
        Assert.Equal(Ok("{\"result\":\"saved\",\"name\":\"新歌.mp3\"}"),
            Unescape(await browser.Upload("新歌.mp3", data, id)));

        Assert.Equal(data, File.ReadAllBytes(InMusic("新歌.mp3")));
        Assert.Equal(new[] { "新歌.mp3" }, Files());
        Assert.Equal(Ok($"{{\"state\":\"done\",\"sent\":{data.Length},\"total\":{data.Length},\"result\":\"saved\",\"name\":\"新歌.mp3\"}}"),
            Unescape(await Status(browser, id)));
    }

    /// <summary>JSON 里的中文按 \uXXXX 编码，比较前还原。</summary>
    private static (HttpStatusCode, string) Unescape((HttpStatusCode Status, string Body) reply) =>
        (reply.Status, System.Text.RegularExpressions.Regex.Replace(reply.Body, @"\\u([0-9A-Fa-f]{4})",
            m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()));

    // TC-750-053
    [Theory]
    [InlineData("a.mp3")]
    [InlineData("改名A.mp3")]
    [InlineData("周杰伦/子歌.mp3")]
    public async Task SameContent_IsNotStoredAgain_WhateverItsNameOrFolder(string existing)
    {
        var (_, browser) = await Ready();
        var data = Bytes(5000, 2);
        Put(existing, data);
        var before = Files();

        Assert.Equal(Ok("{\"result\":\"need_hash\"}"), await Check(browser, "a.mp3", data.Length));
        Assert.Equal(Ok("{\"result\":\"exists\"}"), await Check(browser, "a.mp3", data.Length, Sha(data).ToUpperInvariant()));
        var id = Browser.NewId();
        // 网页没有先问，直接传也一样
        Assert.Equal(Ok("{\"result\":\"exists\"}"), await browser.Upload("a.mp3", data, id));

        Assert.Equal(before, Files());
        Assert.Contains("\"result\":\"exists\"", (await Status(browser, id)).Body);
    }

    // TC-750-054
    [Fact]
    public async Task SameSizeDifferentContent_IsStored()
    {
        var (_, browser) = await Ready();
        var data = Bytes(5000, 3);
        Put("a.mp3", data);
        var other = data.ToArray();
        other[100] ^= 1;

        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "c.mp3", other.Length, Sha(other)));
        await browser.Upload("c.mp3", other);

        Assert.Equal(other, File.ReadAllBytes(InMusic("c.mp3")));
        Assert.Equal(data, File.ReadAllBytes(InMusic("a.mp3")));
    }

    /// <summary>TC-750-057、070。</summary>
    [Fact]
    public async Task SameName_GetsANumber_AndTheOriginalIsUntouched()
    {
        var (_, browser) = await Ready();
        var original = Bytes(100, 4);
        Put("歌.mp3", original);
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(InMusic("歌.mp3"), time);

        await browser.Upload("歌.mp3", Bytes(101, 5));
        await browser.Upload("歌.mp3", Bytes(102, 6));

        Assert.Equal(new[] { "歌 (1).mp3", "歌 (2).mp3", "歌.mp3" }, Files());
        Assert.Equal(original, File.ReadAllBytes(InMusic("歌.mp3")));
        Assert.Equal(time, File.GetLastWriteTimeUtc(InMusic("歌.mp3")));
        Assert.Equal(Bytes(101, 5), File.ReadAllBytes(InMusic("歌 (1).mp3")));
    }

    // TC-750-058
    [Fact]
    public async Task NamesDifferingOnlyInCase_AreTheSameName()
    {
        var (_, browser) = await Ready();
        Put("Song.mp3", Bytes(100, 7));

        await browser.Upload("SONG.MP3", Bytes(101, 8));

        Assert.Equal(new[] { "SONG (1).MP3", "Song.mp3" }, Files());
    }

    /// <summary>TC-750-048。</summary>
    [Theory]
    [InlineData("a.exe")]
    [InlineData("a.lrc")]
    [InlineData("a.mp3.exe")]
    [InlineData("a")]
    [InlineData("a.mp3:evil.exe")]
    public async Task UnsupportedFormat_IsRefused_EvenWithoutThePage(string name)
    {
        var (_, browser) = await Ready();
        var refused = Error(HttpStatusCode.UnsupportedMediaType, "unsupported_type");

        Assert.Equal(refused, await Check(browser, name, 10));
        var id = Browser.NewId();
        Assert.Equal(refused, await browser.Upload(name, Bytes(10, 9), id));

        Assert.Empty(Files());
        Assert.Equal(Ok("{\"state\":\"failed\",\"error\":\"unsupported_type\"}"), await Status(browser, id));
    }

    [Fact]
    public async Task EmptyFile_IsRefused()
    {
        var (_, browser) = await Ready();
        var refused = Error(HttpStatusCode.BadRequest, "empty_file");

        Assert.Equal(refused, await Check(browser, "空.mp3", 0));
        Assert.Equal(refused, await browser.Upload("空.mp3", Array.Empty<byte>()));
        Assert.Empty(Files());
    }

    /// <summary>TC-750-049：2 GB 整可以，多 1 字节不行。</summary>
    [Fact]
    public async Task TwoGigabytes_IsTheLimit()
    {
        const long limit = 2L * 1024 * 1024 * 1024;
        var (service, browser) = await Ready();

        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "a.wav", limit));
        Assert.Equal(Error(HttpStatusCode.RequestEntityTooLarge, "too_large"), await Check(browser, "a.wav", limit + 1));

        var id = Browser.NewId();
        await using (var tooBig = await RawRequest.Send(service, $"PUT /api/uploads/{id}?name=a.wav", limit + 1,
                         new byte[16], browser.Cookie))
        {
            var (head, body) = await tooBig.ReadToClose();
            Assert.StartsWith("HTTP/1.1 413", head);
            Assert.Equal("{\"error\":\"too_large\"}", body);
        }

        var (allowed, running) = await HalfUpload(service, browser, limit, "a.wav");
        await using (allowed)
        {
            Assert.Equal(Ok($"{{\"state\":\"active\",\"sent\":16,\"total\":{limit}}}"), await Status(browser, running));
            await Cancel(browser, running);
        }
        Assert.Empty(Files());
    }

    [Fact]
    public async Task WithoutAContentLength_IsRefused()
    {
        var (_, browser) = await Ready();
        var request = new HttpRequestMessage(HttpMethod.Put, $"api/uploads/{Browser.NewId()}?name=a.mp3")
        {
            Content = new ByteArrayContent(Bytes(10, 1))
        };
        request.Headers.TransferEncodingChunked = true;
        var reply = await browser.Send(request);

        Assert.Equal(Error(HttpStatusCode.LengthRequired, "length_required"), reply);
        Assert.Empty(Files());
    }

    [Theory]
    [InlineData("api/uploads/0123?name=a.mp3")]
    [InlineData("api/uploads/0123456789ABCDEF0123456789ABCDEF?name=a.mp3")]
    [InlineData("api/uploads/0123456789abcdef0123456789abcdef")]
    public async Task BadTransferIdOrMissingName_IsABadRequest(string path)
    {
        var (_, browser) = await Ready();

        var reply = await browser.Send(HttpMethod.Put, path, content: new ByteArrayContent(Bytes(10, 1)));

        Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
        Assert.Empty(Files());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"name\":\"a.mp3\"}")]
    [InlineData("{\"name\":1,\"size\":1}")]
    [InlineData("{\"name\":\"a.mp3\",\"size\":-1}")]
    [InlineData("{\"name\":\"a.mp3\",\"size\":1.5}")]
    [InlineData("{\"name\":\"a.mp3\",\"size\":1,\"sha256\":\"abc\"}")]
    public async Task BadCheckRequest_IsABadRequest(string body)
    {
        var (_, browser) = await Ready();

        var reply = await browser.Send(HttpMethod.Post, "api/uploads/check", body);

        Assert.Equal(Error(HttpStatusCode.BadRequest, "bad_request"), (reply.Status, reply.Body));
    }

    /// <summary>TC-750-068：要么用安全的名字存在文件夹里，要么拒绝。</summary>
    [Theory]
    [InlineData("../../x.mp3", "x.mp3")]
    [InlineData("..\\..\\x.mp3", "x.mp3")]
    [InlineData("C:\\Windows\\x.mp3", "x.mp3")]
    [InlineData("\\\\server\\share\\x.mp3", "x.mp3")]
    [InlineData("%2e%2e%2fx.mp3", "%2e%2e%2fx.mp3")]
    [InlineData("CON.mp3", "_CON.mp3")]
    [InlineData("LPT1.mp3", "_LPT1.mp3")]
    [InlineData("a<b>c?.mp3", "a_b_c_.mp3")]
    [InlineData("尾点.mp3.", "尾点.mp3")]
    [InlineData("x\0.mp3", "x.mp3")]
    // Unicode 非字符：归一化时会抛异常
    [InlineData("a\uFFFE.mp3", "a.mp3")]
    [InlineData("b\uFDD0c.mp3", "bc.mp3")]
    [InlineData("d\U0001FFFF.mp3", "d.mp3")]
    public async Task HostileNames_StayInsideTheFolder(string name, string saved)
    {
        var (_, browser) = await Ready();

        var (status, _) = await browser.Upload(name, Bytes(10, 1));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new[] { saved }, Files());
    }

    // TC-750-069
    [Theory]
    [InlineData("🎵歌.mp3")]
    [InlineData("한국어.mp3")]
    [InlineData("a b  c.mp3")]
    [InlineData("100%#&+.mp3")]
    public async Task UnusualNames_AreKept(string name)
    {
        var (_, browser) = await Ready();

        await browser.Upload(name, Bytes(10, 1));

        Assert.Equal(new[] { name }, Files());
    }

    // TC-750-069
    [Fact]
    public async Task VeryLongName_IsCut_KeepingTheExtension()
    {
        var (_, browser) = await Ready();

        await browser.Upload(new string('a', 250) + ".mp3", Bytes(10, 1));

        var name = Assert.Single(Files());
        Assert.EndsWith(".mp3", name);
        Assert.True(name.Length <= 200 && InMusic(name).Length <= 255, name);
    }

    /// <summary>TC-750-131。</summary>
    [Fact]
    public async Task FolderPathTooLongForAnyName_IsBadName()
    {
        var deep = InMusic(new string('d', 240 - _music.Path.Length - 1));
        Directory.CreateDirectory(deep);
        var (service, browser) = await Ready();
        await service.SwitchFolderAsync(deep);
        var refused = Error(HttpStatusCode.BadRequest, "bad_name");

        Assert.Equal(refused, await Check(browser, "新歌B.mp3", 10));
        Assert.Equal(refused, await browser.Upload("新歌B.mp3", Bytes(10, 1)));
        Assert.Empty(Files());
    }

    /// <summary>TC-750-065：保留 200 MB，等于时允许。</summary>
    [Fact]
    public async Task DiskSpace_KeepsTwoHundredMegabytes()
    {
        const long keep = 200L * 1024 * 1024;
        var (_, browser) = await Ready();
        var data = Bytes(1000, 1);
        var full = Error(HttpStatusCode.InsufficientStorage, "disk_full");

        _free = data.Length + keep - 1;
        Assert.Equal(full, await Check(browser, "a.mp3", data.Length));
        Assert.Equal(full, await browser.Upload("a.mp3", data));
        Assert.Empty(Files());

        _free = data.Length + keep;
        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "a.mp3", data.Length));
        Assert.Equal(HttpStatusCode.OK, (await browser.Upload("a.mp3", data)).Status);
    }

    // TC-750-065
    [Fact]
    public async Task DiskSpace_CountsWhatOtherUploadsStillNeed()
    {
        const long size = 100_000_000;
        var (service, browser) = await Ready();
        _free = 2 * size + 150_000_000;
        var (running, id) = await HalfUpload(service, browser, size);
        await using var _ = running;

        Assert.Equal(Error(HttpStatusCode.InsufficientStorage, "disk_full"), await Check(browser, "b.mp3", size));

        await Cancel(browser, id);
        // 取消后预留的空间要还回来
        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "b.mp3", size));
    }

    [Theory]
    [InlineData(112)]
    [InlineData(39)]
    public async Task DiskFullWhileWriting_LeavesNothing(int windowsError)
    {
        var (_, browser) = await Ready();
        _writeError = windowsError;

        var reply = await browser.Upload("a.mp3", Bytes(1000, 1));

        Assert.Equal(Error(HttpStatusCode.InsufficientStorage, "disk_full"), reply);
        Assert.Empty(Files());
    }

    /// <summary>评审意见：没被断开时的 IOException 照常记录。</summary>
    [Fact]
    public async Task UnknownWriteError_IsLogged_AndLeavesNothing()
    {
        var (_, browser) = await Ready();
        _writeError = 23;

        var id = Browser.NewId();
        var (status, _) = await browser.Upload("a.mp3", Bytes(1000, 1), id);

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Empty(Files());
        lock (_log) Assert.Contains("请求处理出错: IOException", _log);
        Assert.Equal(Ok("{\"state\":\"failed\"}"), await Status(browser, id));
    }

    [Fact]
    public async Task ReadOnlyFolder_IsReported()
    {
        var (_, browser) = await Ready();
        _readOnly = true;
        var refused = Error(HttpStatusCode.Forbidden, "folder_readonly");

        Assert.Equal(refused, await Check(browser, "a.mp3", 10));
        Assert.Equal(refused, await browser.Upload("a.mp3", Bytes(10, 1)));
    }

    [Fact]
    public async Task MissingFolder_IsReported_AndRecovers()
    {
        var (service, browser) = await Ready();
        _music.Delete();
        var gone = Error(HttpStatusCode.ServiceUnavailable, "folder_unavailable");

        Assert.Equal(gone, await Check(browser, "a.mp3", 10));
        Assert.Equal(gone, await browser.Upload("a.mp3", Bytes(10, 1)));

        _music.Recreate();
        Assert.Equal(HttpStatusCode.OK, (await browser.Upload("a.mp3", Bytes(10, 1))).Status);
        Assert.Equal(ShareState.On, service.Snapshot.State);
    }

    [Fact]
    public async Task CancelBeforeTheUploadArrives_RefusesIt()
    {
        var (_, browser) = await Ready();
        var id = Browser.NewId();

        Assert.Equal(Ok("{\"state\":\"cancelled\"}"), await Cancel(browser, id));
        Assert.Equal(Error(HttpStatusCode.Conflict, "cancelled"), await browser.Upload("a.mp3", Bytes(10, 1), id));
        Assert.Empty(Files());
    }

    [Fact]
    public async Task CancelWhileSending_DeletesTheTemporaryFile()
    {
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser);
        await using var _ = running;
        Assert.Single(Files());

        Assert.Equal(Ok("{\"state\":\"cancelled\"}"), await Cancel(browser, id));

        // 回应取消时临时文件已经删掉
        Assert.Empty(Files());
        var (head, body) = await running.ReadToClose();
        Assert.StartsWith("HTTP/1.1 409", head);
        Assert.Equal("{\"error\":\"cancelled\"}", body);
        Assert.Equal(Ok("{\"state\":\"cancelled\"}"), await Status(browser, id));
    }

    [Fact]
    public async Task CancelAfterItFinished_ReportsDone_AndKeepsTheFile()
    {
        var (_, browser) = await Ready();
        var id = Browser.NewId();
        await browser.Upload("a.mp3", Bytes(10, 1), id);

        var reply = await Cancel(browser, id);

        Assert.Equal(Ok("{\"state\":\"done\",\"sent\":10,\"total\":10,\"result\":\"saved\",\"name\":\"a.mp3\"}"), reply);
        Assert.Equal(new[] { "a.mp3" }, Files());
    }

    [Fact]
    public async Task CancelAfterItFailed_ReportsCancelled()
    {
        var (_, browser) = await Ready();
        var id = Browser.NewId();
        await browser.Upload("a.exe", Bytes(10, 1), id);

        Assert.Equal(Ok("{\"state\":\"cancelled\"}"), await Cancel(browser, id));
    }

    /// <summary>TC-750-151。</summary>
    [Fact]
    public async Task AnotherSession_CanNeitherSeeNorCancelATransfer()
    {
        var (service, browser) = await Ready();
        using var other = await Login(service);
        var finished = Browser.NewId();
        await browser.Upload("done.mp3", Bytes(10, 1), finished);
        var (running, id) = await HalfUpload(service, browser);
        await using var _ = running;
        var unknown = Error(HttpStatusCode.NotFound, "unknown_transfer");

        foreach (var transfer in new[] { id, finished })
        {
            Assert.Equal(unknown, await Status(other, transfer));
            Assert.Equal(unknown, await Cancel(other, transfer));
        }

        await running.Write(new byte[1000 - 16]);
        await WaitUntil(async () => (await Status(browser, id)).Body.Contains("done"));
        Assert.Equal(new[] { "a.mp3", "done.mp3" }, Files());
    }

    [Fact]
    public async Task UnknownTransfer_IsNotFound_AndAnIdCannotBeUsedTwice()
    {
        var (_, browser) = await Ready();
        var id = Browser.NewId();

        Assert.Equal(Error(HttpStatusCode.NotFound, "unknown_transfer"), await Status(browser, id));
        await browser.Upload("a.mp3", Bytes(10, 1), id);
        Assert.Equal(Error(HttpStatusCode.BadRequest, "bad_request"), await browser.Upload("b.mp3", Bytes(11, 2), id));
        Assert.Equal(new[] { "a.mp3" }, Files());
    }

    /// <summary>TC-750-147：电脑端最多 8 个传输。</summary>
    [Fact]
    public async Task NinthTransfer_IsBusy_UntilOneFinishes()
    {
        var (service, browser) = await Ready();
        var running = new List<(RawRequest Request, string Id)>();
        for (var i = 0; i < 8; i++) running.Add(await HalfUpload(service, browser, name: $"{i}.mp3"));
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 8);

        var refused = Browser.NewId();
        Assert.Equal(Error(HttpStatusCode.ServiceUnavailable, "busy"), await browser.Upload("x.mp3", Bytes(10, 1), refused));
        // 回应可能因为连接被重置而收不到，编号要能查到原因；不占名额
        Assert.Equal(Ok("{\"state\":\"failed\",\"error\":\"busy\"}"), await Status(browser, refused));
        Assert.Equal(8, service.Snapshot.ActiveTransfers);
        // 要传的在检查时就挡住，不用白传；电脑上已经有的照常回答
        Assert.Equal(Error(HttpStatusCode.ServiceUnavailable, "busy"), await Check(browser, "x.mp3", 10));
        Put("old.mp3", Bytes(77, 7));
        Assert.Equal(Ok("{\"result\":\"exists\"}"), await Check(browser, "y.mp3", 77, Sha(Bytes(77, 7))));
        File.Delete(InMusic("old.mp3"));

        await Cancel(browser, running[0].Id);
        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "x.mp3", 10));
        // 浏览器可能拿同一个编号自动重发
        Assert.Equal(Error(HttpStatusCode.BadRequest, "bad_request"), await browser.Upload("x.mp3", Bytes(10, 1), refused));
        Assert.Equal(HttpStatusCode.OK, (await browser.Upload("x.mp3", Bytes(10, 1))).Status);

        foreach (var (request, id) in running)
        {
            await Cancel(browser, id);
            await request.DisposeAsync();
        }
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        Assert.Equal(new[] { "x.mp3" }, Files());
    }

    [Fact]
    public async Task NoDataForAMinute_DisconnectsAndDeletesTheTemporaryFile()
    {
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser);
        await using var _ = running;
        await WaitUntil(() => _time.HasTimer(TimeSpan.FromSeconds(60)));

        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Contains("active", (await Status(browser, id)).Body);
        _time.Advance(TimeSpan.FromSeconds(1));
        var (head, _) = await running.ReadToClose();

        Assert.Equal("", head);
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        Assert.Equal(Ok("{\"state\":\"failed\"}"), await Status(browser, id));
        Assert.Empty(Files());
    }

    [Fact]
    public async Task ClientDisconnects_LeavesNothing_AndIsNotLogged()
    {
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser);
        int before;
        lock (_log) before = _log.Count;

        running.Reset();

        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        Assert.Empty(Files());
        Assert.Equal(Ok("{\"state\":\"failed\"}"), await Status(browser, id));
        lock (_log) Assert.Equal(before, _log.Count);
    }

    [Fact]
    public async Task SwitchingFolder_FailsTheUpload_AndLeavesNoPartialFile()
    {
        using var other = new TempFolder();
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser);
        await using var _ = running;

        await service.SwitchFolderAsync(other.Path);
        var (head, body) = await running.ReadToClose();

        Assert.StartsWith("HTTP/1.1 409", head);
        Assert.Equal("{\"error\":\"folder_switched\"}", body);
        Assert.Equal(Ok("{\"state\":\"failed\",\"error\":\"folder_switched\"}"), await Status(browser, id));
        Assert.Empty(Files());
        Assert.Empty(Directory.GetFiles(other.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ReselectingTheSameFolder_DoesNotInterrupt()
    {
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser);
        await using var _ = running;

        await service.SwitchFolderAsync(_music.Path);
        await running.Write(new byte[1000 - 16]);

        await WaitUntil(async () => (await Status(browser, id)).Body.Contains("saved"));
    }

    [Fact]
    public async Task TurningOff_StopsTheUpload_AndLeavesNoPartialFile()
    {
        var (service, browser) = await Ready();
        var (running, _) = await HalfUpload(service, browser);
        await using var __ = running;

        await service.StopAsync();

        Assert.Empty(Files());
        Assert.Equal(0, service.Snapshot.ActiveTransfers);
    }

    /// <summary>TC-750-066：传到一半的内容扫描不到。</summary>
    [Fact]
    public async Task PartialUpload_IsInvisibleToTheLibraryScan()
    {
        var (service, browser) = await Ready();
        var (running, id) = await HalfUpload(service, browser, name: "big.flac");
        await using var _ = running;

        Assert.Empty(LibraryScanner.Scan(_music.Path));
        Assert.Empty(ShareIndex.AudioFiles(_music.Path));
        await Cancel(browser, id);
    }

    [Fact]
    public async Task LeftoverTemporaryFiles_AreRemovedOnStart_ButNothingElse()
    {
        Put($"{Temp}/0123456789abcdef0123456789abcdef.part", Bytes(10, 1));
        Put($"{Temp}/keep.part", Bytes(10, 2));
        Put($"{Temp}/readme.txt", Bytes(10, 3));
        Put("0123456789abcdef0123456789abcdef.part", Bytes(10, 4));

        await Ready();

        Assert.Equal(new[]
        {
            $"{Temp}{Path.DirectorySeparatorChar}keep.part", $"{Temp}{Path.DirectorySeparatorChar}readme.txt",
            "0123456789abcdef0123456789abcdef.part"
        }.OrderBy(f => f, StringComparer.Ordinal), Files());
    }

    /// <summary>TC-750-139：临时目录是指向外面的联接时，不清理、不写入。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TemporaryFolderPointingOutside_IsNeitherCleanedNorWritten(bool beforeStart)
    {
        using var outside = new TempFolder();
        var part = Path.Combine(outside.Path, "0123456789abcdef0123456789abcdef.part");
        var song = Path.Combine(outside.Path, "外部.mp3");
        File.WriteAllBytes(part, Bytes(10, 1));
        File.WriteAllBytes(song, Bytes(10, 2));
        var link = InMusic(Temp);
        if (beforeStart) Link(link, outside.Path);
        var (service, browser) = await Ready();
        if (!beforeStart) Link(link, outside.Path);

        var refused = Error(HttpStatusCode.Forbidden, "folder_readonly");
        Assert.Equal(refused, await Check(browser, "b.mp3", 20));
        Assert.Equal(refused, await browser.Upload("b.mp3", Bytes(20, 3)));
        await service.StopAsync();

        Assert.Equal(new[] { part, song }.OrderBy(f => f, StringComparer.Ordinal),
            Directory.GetFiles(outside.Path).OrderBy(f => f, StringComparer.Ordinal));
        Assert.Equal(Bytes(10, 1), File.ReadAllBytes(part));
        Directory.Delete(link);
    }

    /// <summary>Windows 上用目录联接（不需要管理员权限），别的系统上用符号链接。</summary>
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>登记之后不论哪里出错，名额都要还回来。</summary>
    [Fact]
    public async Task FailureAfterRegistering_StillReleasesTheSlot()
    {
        var (service, browser) = await Ready();
        _brokenFreeSpace = true;
        for (var i = 0; i < 9; i++)
            Assert.Equal(HttpStatusCode.InternalServerError, (await browser.Upload("a.mp3", Bytes(10, 1))).Status);
        _brokenFreeSpace = false;

        Assert.Equal(HttpStatusCode.OK, (await browser.Upload("a.mp3", Bytes(10, 1))).Status);
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
    }

    /// <summary>SEC-02 兜底：同一种异常一分钟内发生多少次都只记一条。</summary>
    [Fact]
    public async Task RepeatedServerErrors_AreLoggedOncePerMinute()
    {
        var (_, browser) = await Ready();
        _brokenFreeSpace = true;
        int Errors()
        {
            lock (_log) return _log.Count(m => m == "请求处理出错: InvalidOperationException");
        }

        for (var i = 0; i < 100; i++)
            Assert.Equal(HttpStatusCode.InternalServerError, (await browser.Upload("a.mp3", Bytes(10, 1))).Status);
        Assert.Equal(1, Errors());

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.InternalServerError, (await browser.Upload("a.mp3", Bytes(10, 1))).Status);
        Assert.Equal(2, Errors());
    }

    /// <summary>内容已经全部收到、还在收尾时发生的事。</summary>
    private async Task<(ShareService Service, Browser Browser, RawRequest Request, string Id)> Received()
    {
        var (service, browser) = await Ready();
        _slowClose = new SlowCloseStream();
        var id = Browser.NewId();
        var request = await RawRequest.Send(service, $"PUT /api/uploads/{id}?name=a.mp3", 1000, Bytes(1000, 1),
            browser.Cookie);
        await _slowClose.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (service, browser, request, id);
    }

    [Fact]
    public async Task DisconnectAfterEverythingArrived_StillSavesTheFile()
    {
        var (service, browser, request, id) = await Received();

        request.Reset();
        await Task.Delay(500);   // 等服务端发现连接断了
        _slowClose!.Release.SetResult();

        await WaitUntil(async () => (await Status(browser, id)).Body.Contains("saved"));
        Assert.Equal(Bytes(1000, 1), File.ReadAllBytes(InMusic("a.mp3")));
        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        Assert.Equal(new[] { "a.mp3" }, Files());
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("switch")]
    [InlineData("off")]
    public async Task AfterEverythingArrived_CancelSwitchAndTurningOff_StillStopIt(string how)
    {
        using var other = new TempFolder();
        var (service, browser, request, id) = await Received();
        await using var _ = request;

        var stopping = how switch
        {
            "cancel" => Cancel(browser, id),
            "switch" => service.SwitchFolderAsync(other.Path),
            _ => service.StopAsync()
        };
        await Task.Delay(300);
        _slowClose!.Release.SetResult();
        await stopping;

        await WaitUntil(() => service.Snapshot.ActiveTransfers == 0);
        await WaitUntil(() => Files().Length == 0);
        Assert.Empty(Directory.GetFiles(other.Path, "*", SearchOption.AllDirectories));
    }

    /// <summary>链接指到的歌不在音乐文件夹里，查重时不能算进去。</summary>
    [Fact]
    public async Task LinkedFoldersAreNotSearched()
    {
        using var outside = new TempFolder();
        var data = Bytes(5000, 1);
        File.WriteAllBytes(Path.Combine(outside.Path, "外部.mp3"), data);
        var link = InMusic("link");
        Link(link, outside.Path);
        var (_, browser) = await Ready();

        Assert.Equal(Ok("{\"result\":\"send\"}"), await Check(browser, "a.mp3", data.Length));
        Directory.Delete(link);
    }

    /// <summary>TC-750-059、060。</summary>
    [Fact]
    public async Task SeveralDevicesAtOnce_KeepOneCopyOfTheSameContent_AndAllOfDifferentOnes()
    {
        var (service, first) = await Ready();
        using var second = await Login(service);
        using var third = await Login(service);
        var devices = new[] { first, second, third };

        for (var round = 0; round < 5; round++)
        {
            var same = Bytes(300_000, 100 + round);
            var replies = await Task.WhenAll(devices.Select(d => d.Upload($"same{round}.mp3", same)));
            Assert.All(replies, r => Assert.Equal(HttpStatusCode.OK, r.Status));
            Assert.Single(replies, r => r.Body.Contains("saved"));
        }
        Assert.Equal(5, Files().Length);

        await Task.WhenAll(devices.Select((d, i) => d.Upload("同名.mp3", Bytes(1000 + i, i))));

        var named = Files().Where(f => f.StartsWith("同名")).ToArray();
        Assert.Equal(new[] { "同名 (1).mp3", "同名 (2).mp3", "同名.mp3" }, named);
        Assert.Equal(new long[] { 1000, 1001, 1002 },
            named.Select(f => new FileInfo(InMusic(f)).Length).OrderBy(l => l));
    }

    /// <summary>TC-750-137：内容变了但大小没变，不能按旧的哈希当成已有。</summary>
    [Fact]
    public async Task ChangedFileOfTheSameSize_IsNotMistakenForTheOldContent()
    {
        var (_, browser) = await Ready();
        var data = Bytes(5000, 1);
        Put("a.mp3", data);
        Assert.Contains("exists", (await Check(browser, "a.mp3", data.Length, Sha(data))).Body);

        var changed = data.ToArray();
        changed[0] ^= 1;
        Put("a.mp3", changed);
        File.SetLastWriteTimeUtc(InMusic("a.mp3"), DateTime.UtcNow.AddMinutes(1));
        await browser.Upload("a.mp3", data);

        Assert.Equal(data, File.ReadAllBytes(InMusic("a (1).mp3")));
        Assert.Equal(changed, File.ReadAllBytes(InMusic("a.mp3")));
    }

    [Fact]
    public async Task NewFiles_AreAnnouncedTogether_TwoSecondsAfterTheFirst()
    {
        var (service, browser) = await Ready();
        var events = new List<(string Folder, string[] Paths)>();
        service.FilesUploaded += (folder, paths) =>
        {
            lock (events) events.Add((folder, paths.ToArray()));
        };

        await browser.Upload("a.mp3", Bytes(10, 1));
        _time.Advance(TimeSpan.FromSeconds(1));
        await browser.Upload("b.mp3", Bytes(11, 2));
        await browser.Upload("again.mp3", Bytes(11, 2));
        Assert.Empty(events);
        // 从第一个算起，后面的不重新计时
        _time.Advance(TimeSpan.FromSeconds(1));

        var (folder, paths) = Assert.Single(events);
        Assert.Equal(Path.GetFullPath(_music.Path), folder);
        Assert.Equal(new[] { Full("a.mp3"), Full("b.mp3") }, paths);
    }

    [Fact]
    public async Task TurningOff_AnnouncesWhatIsStillWaiting()
    {
        var (service, browser) = await Ready();
        var paths = new List<string>();
        service.FilesUploaded += (_, added) => paths.AddRange(added);
        await browser.Upload("a.mp3", Bytes(10, 1));

        await service.StopAsync();

        Assert.Equal(new[] { Full("a.mp3") }, paths);
    }

    /// <summary>TC-750-142。</summary>
    [Fact]
    public async Task Log_HasNoFileNames()
    {
        var (_, browser) = await Ready();
        await Check(browser, "秘密歌名.mp3", 10);
        await browser.Upload("秘密歌名.mp3", Bytes(10, 1));
        _writeError = 23;
        await browser.Upload("秘密歌名.mp3", Bytes(20, 2));

        lock (_log) Assert.DoesNotContain(_log, line => line.Contains("秘密歌名"));
    }

    /// <summary>关临时文件时停住，模拟收尾很久。</summary>
    private sealed class SlowCloseStream : MemoryStream
    {
        private Stream? _file;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Stream Wrap(Stream file)
        {
            _file = file;
            return this;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _file!.WriteAsync(buffer, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            Reached.TrySetResult();
            await Release.Task;
            await _file!.DisposeAsync();
        }
    }

    private sealed class FailingStream : MemoryStream
    {
        private readonly Stream _file;
        private readonly int _error;

        public FailingStream(Stream file, int windowsError)
        {
            _file = file;
            _error = windowsError;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("写失败", unchecked((int)0x80070000) | _error);

        protected override void Dispose(bool disposing) => _file.Dispose();
    }
}
