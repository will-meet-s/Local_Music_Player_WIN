using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>测试用例里有、其他测试没有做到的步骤。</summary>
public sealed class CaseStepTests : ServerFixture
{
    private string InMusic(string name) => Path.Combine(_music.Path, name);

    /// <summary>音乐文件夹里的全部文件，含临时文件。</summary>
    private string[] Files() => FilesIn(_music.Path);

    private static string[] FilesIn(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(folder, f)).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<Browser> Login(ShareService service)
    {
        var browser = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(service.Snapshot.AccessCode!)).Status);
        return browser;
    }

    private async Task<(ShareService Service, Browser Browser)> Ready()
    {
        var service = await Started();
        return (service, await Login(service));
    }

    private static async Task<JsonElement[]> Songs(Browser browser)
    {
        var (status, body) = await browser.Json(HttpMethod.Get, "api/songs");
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone().GetProperty("songs").EnumerateArray().ToArray();
    }

    /// <summary>登记下载，返回下载地址。</summary>
    private static async Task<string> Register(Browser browser, string name)
    {
        var song = (await Songs(browser)).Single(s => s.GetProperty("name").GetString() == name);
        var (status, body) = await browser.Json(HttpMethod.Post, "api/downloads",
            new { song = song.GetProperty("id").GetString(), transfer = Browser.NewId() });
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("url").GetString()!;
    }

    /// <summary>读到响应头就断开，等电脑端发现。</summary>
    private static async Task Probe(ShareService service, Browser browser, string url)
    {
        var probe = await Downloader.Send(service, url, browser.Cookie);
        Assert.Equal(200, probe.Status);
        probe.Disconnect();
        await WaitUntil(() => service.Downloads!.OpenConnections == 0);
    }

    private static async Task<byte[]> Download(ShareService service, Browser browser, string name)
    {
        var url = await Register(browser, name);
        await Probe(service, browser, url);
        await using var request = await Downloader.Send(service, url, browser.Cookie);
        Assert.Equal(200, request.Status);
        return await request.ReadAll();
    }

    /// <summary>TC-750-006：看整个进程监听的端口，所以用单独的宿主进程。</summary>
    [Fact]
    public async Task Process_ListensOnlyOnTheShownPort_AndOnlyWhileOn()
    {
        using var host = await HostProcess.Start(_data.Path, _music.Path);
        Assert.Equal(new[] { host.Url.Port }, ListeningPorts(host.Id));

        await host.Command("stop");
        Assert.Empty(ListeningPorts(host.Id));

        var on = await host.Command("start");
        var shown = new Uri(on.GetProperty("addresses")[0].GetProperty("url").GetString()!).Port;
        Assert.Equal(new[] { shown }, ListeningPorts(host.Id));

        await host.Command("stop");
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Empty(ListeningPorts(host.Id));
    }

    private static int[] ListeningPorts(int process)
    {
        var windows = OperatingSystem.IsWindows();
        using var tool = Process.Start(new ProcessStartInfo(windows ? "netstat" : "ss", windows ? "-ano" : "-Hltnp")
            { RedirectStandardOutput = true })!;
        var lines = tool.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        tool.WaitForExit();
        Assert.Equal(0, tool.ExitCode);
        var addresses = lines.Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(p => windows
                // 协议、本地地址、外部地址、状态、进程号。监听的外部端口是 0，状态的文字随系统语言变
                ? p.Length == 5 && p[0] == "TCP" && p[2].EndsWith(":0") && p[4] == process.ToString()
                // 状态、两个队列、本地地址、外部地址、进程
                : p.Length >= 6 && p[5].Contains($"pid={process},"))
            .Select(p => p[windows ? 1 : 3]);
        return addresses.Select(a => int.Parse(a[(a.LastIndexOf(':') + 1)..])).Distinct().ToArray();
    }

    /// <summary>TC-750-028：本机的每个 IPv6 地址（回环、链路本地、全局）都连不上。</summary>
    [Fact]
    public async Task EveryIpv6AddressOfThisComputer_IsRefused()
    {
        var service = await Started();
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6)
            .Append(IPAddress.IPv6Loopback).Distinct();

        foreach (var address in addresses)
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var error = await Record.ExceptionAsync(async () =>
                await socket.ConnectAsync(address, Url(service).Port, timeout.Token));
            Assert.True(error is SocketException or OperationCanceledException, $"{address}：{error?.ToString() ?? "连上了"}");
        }
    }

    /// <summary>TC-750-043、044：别人被限制时，已登录的能取列表、能下载。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task WhileOthersAreLocked_ALoggedInDeviceListsAndDownloads(int devices)
    {
        File.WriteAllBytes(InMusic("测试歌A.mp3"), Bytes(100_000, 43));
        var (service, browser) = await Ready();
        var wrong = service.Snapshot.AccessCode == "000000" ? "000001" : "000000";
        for (var device = 2; device < 2 + devices; device++)
        {
            using var guesser = new Browser(Url(service), $"127.0.0.{device}");
            for (var i = 0; i < 5; i++) await guesser.Login(wrong);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await guesser.Login(service.Snapshot.AccessCode!)).Status);
        }

        Assert.Equal(Bytes(100_000, 43), await Download(service, browser, "测试歌A.mp3"));
    }

    /// <summary>TC-750-058：只有大小写不同时，原来的文件不变。</summary>
    [Fact]
    public async Task NameDifferingOnlyInCase_LeavesTheOriginalAlone()
    {
        File.WriteAllBytes(InMusic("Song.mp3"), Bytes(100, 7));
        var time = File.GetLastWriteTimeUtc(InMusic("Song.mp3"));
        var (_, browser) = await Ready();

        await browser.Upload("SONG.MP3", Bytes(101, 8));

        Assert.Equal(new[] { "SONG (1).MP3", "Song.mp3" }, Files());
        Assert.Equal(Bytes(100, 7), File.ReadAllBytes(InMusic("Song.mp3")));
        Assert.Equal(time, File.GetLastWriteTimeUtc(InMusic("Song.mp3")));
        Assert.Equal(Bytes(101, 8), File.ReadAllBytes(InMusic("SONG (1).MP3")));
    }

    /// <summary>TC-750-069：保存的内容一致，扩展名不变。</summary>
    [Theory]
    [InlineData("🎵歌.mp3")]
    [InlineData("한국어.mp3")]
    [InlineData("a b  c.mp3")]
    [InlineData("100%#&+.mp3")]
    public async Task UnusualNames_KeepContentAndExtension(string name)
    {
        var (_, browser) = await Ready();

        Assert.Equal(HttpStatusCode.OK, (await browser.Upload(name, Bytes(1000, 69))).Status);

        Assert.Equal(new[] { name }, Files());
        Assert.Equal(Bytes(1000, 69), File.ReadAllBytes(InMusic(name)));
    }

    /// <summary>TC-750-069：250 个汉字。Linux 的文件名最长 255 字节，存不下，只能在 Windows 上测。</summary>
    [WindowsFact]
    public async Task TwoHundredAndFiftyChineseCharacters_AreCut_KeepingContentAndExtension()
    {
        var (_, browser) = await Ready();

        Assert.Equal(HttpStatusCode.OK, (await browser.Upload(new string('歌', 250) + ".mp3", Bytes(1000, 69))).Status);

        var saved = Assert.Single(Files());
        Assert.Matches("^歌{20,}\\.mp3$", saved);
        Assert.Equal(Bytes(1000, 69), File.ReadAllBytes(InMusic(saved)));
    }

    /// <summary>TC-750-068：音乐文件夹外面没有多出文件，也没有改动。</summary>
    [Fact]
    public async Task HostileNames_ChangeNothingOutsideTheFolder()
    {
        var inner = Path.Combine(_music.Path, "上", "中", "DM");
        Directory.CreateDirectory(inner);
        File.WriteAllBytes(InMusic("x.mp3"), Bytes(50, 1));
        var service = Create();
        Assert.Equal(ShareStartError.None, await service.StartAsync(inner));
        using var browser = await Login(service);
        var root = Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } drive ? drive : "/";
        var before = Directory.GetFileSystemEntries(root).Order().ToArray();
        string[] names =
        {
            "../../x.mp3", @"..\..\x.mp3", @"C:\Windows\x.mp3", @"\\server\share\x.mp3", "%2e%2e%2fx.mp3", "CON.mp3",
            "LPT1.mp3", "a<b>c?.mp3", "尾点.mp3.", "x\0.mp3"
        };

        for (var i = 0; i < names.Length; i++) await browser.Upload(names[i], Bytes(100 + i, i));

        Assert.Equal(names.Length, FilesIn(inner).Length);
        Assert.Equal(new[] { "x.mp3" }, Files().Where(f => !f.StartsWith("上")));
        Assert.Equal(Bytes(50, 1), File.ReadAllBytes(InMusic("x.mp3")));
        Assert.All(Files().Where(f => f.StartsWith("上")),
            f => Assert.StartsWith(Path.Combine("上", "中", "DM") + Path.DirectorySeparatorChar, f));
        Assert.Equal(before, Directory.GetFileSystemEntries(root).Order());
        Assert.False(File.Exists(@"C:\Windows\x.mp3"));
        Assert.Equal(ShareState.On, service.Snapshot.State);
    }

    /// <summary>TC-750-129：内容不是音频也照常接收。</summary>
    [Fact]
    public async Task FilesThatAreNotAudio_AreStoredAsTheyAre()
    {
        var text = "这是一段文字"u8.ToArray();
        byte[] image = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
        var (_, browser) = await Ready();

        await browser.Upload("假.mp3", text);
        await browser.Upload("假.flac", image);

        Assert.Equal(text, File.ReadAllBytes(InMusic("假.mp3")));
        Assert.Equal(image, File.ReadAllBytes(InMusic("假.flac")));
        Assert.Equal(2, (await Songs(browser)).Length);
    }

    /// <summary>TC-750-143：证书文件损坏后仍能开启、能打开网页，换的证书重启后不变。</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("random")]
    [InlineData("truncated")]
    public async Task DamagedCertificate_DoesNotStopTheFeature(string damage)
    {
        var file = Path.Combine(_data.Path, "cert.bin");
        await (await Started()).StopAsync();
        var original = File.ReadAllBytes(file);
        File.WriteAllBytes(file, damage switch
        {
            "empty" => Array.Empty<byte>(),
            "random" => RandomNumberGenerator.GetBytes(original.Length),
            _ => original[..(original.Length / 2)]
        });

        var service = await Started();
        using (var browser = new Browser(Url(service)))
            Assert.Equal(HttpStatusCode.OK, (await browser.Send(HttpMethod.Get, "")).Status);
        var replaced = File.ReadAllBytes(file);
        Assert.NotEqual(original, replaced);
        await service.StopAsync();

        // 新的服务实例相当于重启软件
        await Started();
        Assert.Equal(replaced, File.ReadAllBytes(file));
    }

    /// <summary>TC-750-164 第 5 步：每种格式都让浏览器当作文件下载。</summary>
    [Fact]
    public async Task EveryFormat_IsSentAsAPlainFile()
    {
        string[] formats = { "mp3", "m4a", "aac", "flac", "wav", "wma", "aiff", "aif", "alac" };
        foreach (var format in formats) File.WriteAllBytes(InMusic($"歌.{format}"), Bytes(100, format.Sum(c => c)));
        var (service, browser) = await Ready();

        foreach (var format in formats)
        {
            var url = await Register(browser, $"歌.{format}");
            await using var request = await Downloader.Send(service, url, browser.Cookie);
            Assert.Equal((format, "application/octet-stream"), (format, request.Headers["Content-Type"]));
            Assert.Equal($"attachment; filename*=UTF-8''{Uri.EscapeDataString($"歌.{format}")}",
                request.Headers["Content-Disposition"]);
            // 名额只有 8 个
            await browser.Json(HttpMethod.Post, $"api/transfers/{url.Split('/')[3]}/cancel");
        }
    }

    /// <summary>TC-750-164 第 7 步：第 17 个连接被拒绝后，前 16 个都能取完。</summary>
    [Fact]
    public async Task AfterTheSeventeenthConnection_AllSixteenFinish()
    {
        const int size = 8 * 1024 * 1024;
        var data = Bytes(size, 164);
        File.WriteAllBytes(InMusic("大.flac"), data);
        var (service, browser) = await Ready();
        var url = await Register(browser, "大.flac");
        await Probe(service, browser, url);
        var open = new List<Downloader>();
        for (var i = 0; i < 16; i++) open.Add(await Downloader.Send(service, url, browser.Cookie));
        await WaitUntil(() => service.Downloads!.OpenConnections == 16);

        await using (var extra = await Downloader.Send(service, url, browser.Cookie)) Assert.Equal(503, extra.Status);

        foreach (var received in await Task.WhenAll(open.Select(r => r.ReadAll()))) Assert.True(data.AsSpan().SequenceEqual(received));
        foreach (var request in open) await request.DisposeAsync();
    }

    /// <summary>TC-750-165 第 5 步：关闭再开启后，重新登录就能再下载。</summary>
    [Fact]
    public async Task AfterRestarting_LoggingInAgain_DownloadsNormally()
    {
        File.WriteAllBytes(InMusic("测试歌A.mp3"), Bytes(200_000, 165));
        var (service, first) = await Ready();
        await Register(first, "测试歌A.mp3");
        await service.StopAsync();
        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));

        using var again = await Login(service);

        Assert.Equal(Bytes(200_000, 165), await Download(service, again, "测试歌A.mp3"));
    }

    /// <summary>TC-750-139：外面的文件内容和修改时间都不变。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilesBehindALinkedTemporaryFolder_AreUntouched(bool beforeStart)
    {
        using var outside = new TempFolder();
        string[] files = { "0123456789abcdef0123456789abcdef.part", "外部.mp3" };
        var old = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        for (var i = 0; i < files.Length; i++)
        {
            File.WriteAllBytes(Path.Combine(outside.Path, files[i]), Bytes(10, i));
            File.SetLastWriteTimeUtc(Path.Combine(outside.Path, files[i]), old);
        }
        var link = InMusic(".wmpshare-tmp");
        if (beforeStart) Link(link, outside.Path);
        var (service, browser) = await Ready();
        if (!beforeStart)
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Link(link, outside.Path);
        }

        var reply = await browser.Upload("新歌B.mp3", Bytes(20, 3));
        await service.StopAsync();

        Assert.Equal((HttpStatusCode.Forbidden, "{\"error\":\"folder_readonly\"}"), reply);
        Assert.Equal(files, FilesIn(outside.Path));
        for (var i = 0; i < files.Length; i++)
        {
            Assert.Equal(Bytes(10, i), File.ReadAllBytes(Path.Combine(outside.Path, files[i])));
            Assert.Equal(old, File.GetLastWriteTimeUtc(Path.Combine(outside.Path, files[i])));
        }
        Directory.Delete(link);
    }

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
}
