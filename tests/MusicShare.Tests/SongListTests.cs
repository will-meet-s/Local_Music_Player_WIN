using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace MusicShare.Tests;

public sealed class SongListTests : ServerFixture
{
    private sealed record Song(string Id, string Name, long Size, string Folder);

    private async Task<(ShareService Service, Browser Browser)> Ready()
    {
        var service = await Started();
        var browser = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(service.Snapshot.AccessCode!)).Status);
        return (service, browser);
    }

    private static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static byte[] Put(TempFolder folder, string relative, byte[] data)
    {
        var path = Path.Combine(folder.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return data;
    }

    private static async Task<(string Generation, Song[] Songs)> List(Browser browser)
    {
        var (status, body) = await browser.Json(HttpMethod.Get, "api/songs");
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        var songs = document.RootElement.GetProperty("songs").EnumerateArray()
            .Select(s => new Song(s.GetProperty("id").GetString()!, s.GetProperty("name").GetString()!,
                s.GetProperty("size").GetInt64(), s.GetProperty("folder").GetString()!))
            .ToArray();
        return (document.RootElement.GetProperty("generation").GetString()!, songs);
    }

    private static Task<(HttpStatusCode Status, string Body)> Hashes(Browser browser, params string[] ids) =>
        browser.Json(HttpMethod.Post, "api/songs/hashes", new { ids });

    /// <summary>每一项是哈希，或 <c>error:原因</c>。</summary>
    private static async Task<(string Id, string Value)[]> HashValues(Browser browser, params string[] ids)
    {
        var (status, body) = await Hashes(browser, ids);
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => (r.GetProperty("id").GetString()!,
                r.TryGetProperty("sha256", out var sha) ? sha.GetString()! : "error:" + r.GetProperty("error").GetString()))
            .ToArray();
    }

    [Fact]
    public async Task List_HasEveryAudioFile_WithNameSizeAndSubfolder()
    {
        string[] formats = { "mp3", "m4a", "aac", "flac", "wav", "wma", "aiff", "aif", "alac" };
        for (var i = 0; i < formats.Length; i++) Put(_music, "fmt." + formats[i], new byte[10 + i]);
        Put(_music, Path.Combine("周杰伦", "子歌.MP3"), new byte[30]);
        Put(_music, Path.Combine("周杰伦", "专辑", "深.mp3"), new byte[31]);
        Put(_music, "歌词.lrc", new byte[1]);
        Put(_music, "封面.jpg", new byte[1]);
        Put(_music, "说明.txt", new byte[1]);
        Put(_music, Path.Combine(".wmpshare-tmp", "0123456789abcdef0123456789abcdef.part"), new byte[1]);
        var (service, browser) = await Ready();

        var (generation, songs) = await List(browser);

        Assert.Equal((await browser.State()).GetProperty("generation").GetString(), generation);
        var expected = formats.Select((f, i) => ("fmt." + f, 10L + i, ""))
            .Append(("子歌.MP3", 30L, "周杰伦"))
            .Append(("深.mp3", 31L, "周杰伦/专辑"))
            .OrderBy(s => s.Item1, StringComparer.Ordinal);
        Assert.Equal(expected, songs.Select(s => (s.Name, s.Size, s.Folder)).OrderBy(s => s.Name, StringComparer.Ordinal));
        Assert.All(songs, s => Assert.Matches("^[0-9a-f]{32}$", s.Id));
        Assert.Equal(songs.Length, songs.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public async Task List_IsSortedByFolderThenName_InNaturalOrder()
    {
        foreach (var name in new[] { "10.mp3", "2.mp3", Path.Combine("b", "1.mp3"), Path.Combine("a", "1.mp3") })
            Put(_music, name, new byte[1]);
        var (_, browser) = await Ready();

        var (_, songs) = await List(browser);

        Assert.Equal(new[] { "/2.mp3", "/10.mp3", "a/1.mp3", "b/1.mp3" }, songs.Select(s => s.Folder + "/" + s.Name));
    }

    [Fact]
    public async Task EmptyFolder_GivesAnEmptyList()
    {
        var (_, browser) = await Ready();

        var (_, songs) = await List(browser);

        Assert.Empty(songs);
    }

    [Fact]
    public async Task Ids_StayTheSame_WhenTheListIsReadAgain()
    {
        Put(_music, "a.mp3", new byte[1]);
        var (_, browser) = await Ready();

        var (_, first) = await List(browser);
        Put(_music, "b.mp3", new byte[1]);
        var (_, second) = await List(browser);

        Assert.Equal(first[0].Id, Assert.Single(second, s => s.Name == "a.mp3").Id);
    }

    [Fact]
    public async Task List_AndHashes_NeedASession()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        var list = await browser.Json(HttpMethod.Get, "api/songs");
        var hashes = await Hashes(browser, new string('a', 32));

        Assert.Equal((HttpStatusCode.Unauthorized, "{\"error\":\"not_authenticated\"}"), list);
        Assert.Equal((HttpStatusCode.Unauthorized, "{\"error\":\"not_authenticated\"}"), hashes);
    }

    [Fact]
    public async Task Hashes_AreTheSha256OfEachFile()
    {
        var a = Put(_music, "a.mp3", Bytes(700_000, 1));
        var b = Put(_music, Path.Combine("子", "b.flac"), Bytes(10, 2));
        var (_, browser) = await Ready();
        var (_, songs) = await List(browser);
        var idA = songs.Single(s => s.Name == "a.mp3").Id;
        var idB = songs.Single(s => s.Name == "b.flac").Id;
        var unknown = new string('0', 32);

        var values = await HashValues(browser, idB, unknown, idA);

        Assert.Equal(new[] { (idB, Sha(b)), (unknown, "error:file_missing"), (idA, Sha(a)) }, values);
    }

    [Fact]
    public async Task Hashes_FollowTheFileContent()
    {
        Put(_music, "a.mp3", Bytes(100, 1));
        var (_, browser) = await Ready();
        var (_, songs) = await List(browser);
        await HashValues(browser, songs[0].Id);

        var changed = Put(_music, "a.mp3", Bytes(101, 2));

        Assert.Equal(Sha(changed), (await HashValues(browser, songs[0].Id))[0].Value);
    }

    [Fact]
    public async Task DeletedFile_IsMissing_AndTheOthersStillWork()
    {
        Put(_music, "a.mp3", new byte[1]);
        var b = Put(_music, "b.mp3", new byte[2]);
        var (_, browser) = await Ready();
        var (_, songs) = await List(browser);

        File.Delete(Path.Combine(_music.Path, "a.mp3"));
        var values = await HashValues(browser, songs[0].Id, songs[1].Id);

        Assert.Equal(new[] { "error:file_missing", Sha(b) }, values.Select(v => v.Value));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"ids\":[]}")]
    [InlineData("{\"ids\":\"a\"}")]
    [InlineData("{\"ids\":[1]}")]
    [InlineData("不是 JSON")]
    public async Task Hashes_RefusesAMalformedRequest(string body)
    {
        var (_, browser) = await Ready();

        var reply = await browser.Send(HttpMethod.Post, "api/songs/hashes", body);

        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"bad_request\"}"), (reply.Status, reply.Body));
    }

    [Fact]
    public async Task Hashes_TakesUpTo20Ids()
    {
        var (_, browser) = await Ready();
        var ids = Enumerable.Range(0, 21).Select(i => i.ToString("x32")).ToArray();

        var twenty = await Hashes(browser, ids[..20]);
        var tooMany = await Hashes(browser, ids);

        Assert.Equal(HttpStatusCode.OK, twenty.Status);
        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"bad_request\"}"), tooMany);
    }

    [Theory]
    [InlineData("../外部.mp3")]
    [InlineData("..%2f外部.mp3")]
    [InlineData("a.mp3")]
    [InlineData("file:///etc/passwd")]
    public async Task Hashes_TreatsAPathAsAnUnknownId(string id)
    {
        Put(_music, "a.mp3", new byte[1]);
        var (_, browser) = await Ready();
        await List(browser);

        Assert.Equal(new[] { (id, "error:file_missing") }, await HashValues(browser, id));
    }

    [Fact]
    public async Task Links_AreNotListed_AndAFileSwappedForALinkIsNotRead()
    {
        using var outside = new TempFolder();
        Put(outside, "外部.mp3", Bytes(50, 1));
        Put(outside, Path.Combine("外部目录", "里面.mp3"), Bytes(50, 2));
        Put(_music, "换.mp3", Bytes(50, 3));
        if (!TryLink(() =>
            {
                File.CreateSymbolicLink(Path.Combine(_music.Path, "外链.mp3"), Path.Combine(outside.Path, "外部.mp3"));
                Directory.CreateSymbolicLink(Path.Combine(_music.Path, "外链目录"), Path.Combine(outside.Path, "外部目录"));
            })) return;
        var (_, browser) = await Ready();

        var (_, songs) = await List(browser);
        Assert.Equal(new[] { "换.mp3" }, songs.Select(s => s.Name));

        File.Delete(Path.Combine(_music.Path, "换.mp3"));
        File.CreateSymbolicLink(Path.Combine(_music.Path, "换.mp3"), Path.Combine(outside.Path, "外部.mp3"));

        Assert.Equal("error:file_missing", (await HashValues(browser, songs[0].Id))[0].Value);
    }

    [Fact]
    public async Task FolderSwappedForALink_GivesNoHash()
    {
        using var outside = new TempFolder();
        var secret = Put(outside, "a.mp3", Bytes(50, 1));
        Put(_music, Path.Combine("子", "a.mp3"), Bytes(50, 2));
        var (_, browser) = await Ready();
        var (_, songs) = await List(browser);

        Directory.Delete(Path.Combine(_music.Path, "子"), recursive: true);
        if (!TryLink(() => Directory.CreateSymbolicLink(Path.Combine(_music.Path, "子"), outside.Path))) return;

        var value = (await HashValues(browser, songs[0].Id))[0].Value;
        Assert.NotEqual(Sha(secret), value);
        Assert.Equal("error:file_missing", value);
    }

    /// <summary>Windows 上没有开发者模式时建不了符号链接。</summary>
    private static bool TryLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // TC-750-126
    [Fact]
    public async Task SwitchingFolder_ListsTheNewOne_AndOldIdsStopWorking()
    {
        Put(_music, "a.mp3", new byte[1]);
        using var next = new TempFolder();
        Put(next, "新歌1.mp3", new byte[1]);
        var (service, browser) = await Ready();
        var (generation, old) = await List(browser);

        await service.SwitchFolderAsync(next.Path);

        // 列表之前就用旧编号，也拿不到
        Assert.Equal("error:file_missing", (await HashValues(browser, old[0].Id))[0].Value);
        var (newGeneration, songs) = await List(browser);
        Assert.NotEqual(generation, newGeneration);
        Assert.Equal(new[] { "新歌1.mp3" }, songs.Select(s => s.Name));
        Assert.Equal("error:file_missing", (await HashValues(browser, old[0].Id))[0].Value);
    }

    [Fact]
    public async Task SwitchingBack_GivesNewIds()
    {
        Put(_music, "a.mp3", new byte[1]);
        using var next = new TempFolder();
        var (service, browser) = await Ready();
        var (_, old) = await List(browser);

        await service.SwitchFolderAsync(next.Path);
        await service.SwitchFolderAsync(_music.Path);
        var (_, songs) = await List(browser);

        Assert.NotEqual(old[0].Id, songs[0].Id);
    }

    [Fact]
    public async Task UnavailableFolder_IsReported()
    {
        var (_, browser) = await Ready();
        Directory.Delete(_music.Path, recursive: true);

        var list = await browser.Json(HttpMethod.Get, "api/songs");
        var hashes = await Hashes(browser, new string('a', 32));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"error\":\"folder_unavailable\"}"), list);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"error\":\"folder_unavailable\"}"), hashes);
    }

    [Fact]
    public async Task ListingWhileTheFolderIsGone_KeepsTheIds()
    {
        var a = Put(_music, "a.mp3", Bytes(10, 1));
        var (_, browser) = await Ready();
        var (_, songs) = await List(browser);
        var away = _music.Path + "-away";

        Directory.Move(_music.Path, away);
        var unavailable = await browser.Json(HttpMethod.Get, "api/songs");
        Directory.Move(away, _music.Path);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.Status);
        Assert.Equal(Sha(a), (await HashValues(browser, songs[0].Id))[0].Value);
    }

    [Fact]
    public async Task List_IsGoneAfterTheFeatureIsClosed()
    {
        Put(_music, "a.mp3", new byte[1]);
        var (service, browser) = await Ready();
        await List(browser);

        await service.StopAsync();

        await Assert.ThrowsAsync<HttpRequestException>(() => browser.Json(HttpMethod.Get, "api/songs"));
    }
}
