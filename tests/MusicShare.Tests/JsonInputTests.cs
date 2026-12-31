using System.Net;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>SEC-02：请求体里有不完整的 Unicode 字符时回 400，不记日志。</summary>
public sealed class JsonInputTests : ServerFixture
{
    // 单独的代理项：JSON 语法没问题，取值时 .NET 抛 InvalidOperationException
    private const string Bad = @"\ud800";
    private const string Id = "0123456789abcdef0123456789abcdef";

    private int LogCount
    {
        get { lock (_log) return _log.Count; }
    }

    [Theory]
    [InlineData("{\"code\":\"" + Bad + "\"}")]
    [InlineData("{\"" + Bad + "\":1}")]
    public async Task Login_AnswersBadFormat_AndDoesNotCountAsAWrongCode(string body)
    {
        var service = await Started();
        var browser = new Browser(Url(service));
        var before = LogCount;

        // 超过 5 次输错就会锁住：这些都不能算
        for (var i = 0; i < 10; i++)
        {
            var reply = await browser.Send(HttpMethod.Post, "api/login", body);
            Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
            Assert.Equal("{\"error\":\"bad_code_format\"}", reply.Body);
        }

        var wrong = service.Snapshot.AccessCode == "000000" ? "111111" : "000000";
        var (status, answer, _) = await browser.Login(wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal(4, JsonDocument.Parse(answer).RootElement.GetProperty("remaining").GetInt32());
        Assert.Equal(before, LogCount);
    }

    [Theory]
    // 登记下载：值里、属性名里
    [InlineData("api/downloads", "{\"song\":\"" + Bad + "\",\"transfer\":\"" + Id + "\"}")]
    [InlineData("api/downloads", "{\"song\":\"" + Id + "\",\"transfer\":\"" + Bad + "\"}")]
    [InlineData("api/downloads", "{\"" + Bad + "\":1}")]
    // 传输状态
    [InlineData("api/transfers/status", "{\"ids\":[\"" + Bad + "\"]}")]
    [InlineData("api/transfers/status", "{\"" + Bad + "\":1}")]
    // 歌曲哈希
    [InlineData("api/songs/hashes", "{\"ids\":[\"" + Bad + "\"]}")]
    [InlineData("api/songs/hashes", "{\"" + Bad + "\":1}")]
    // 上传前查重
    [InlineData("api/uploads/check", "{\"name\":\"" + Bad + ".mp3\",\"size\":1}")]
    [InlineData("api/uploads/check", "{\"name\":\"a.mp3\",\"size\":1,\"sha256\":\"" + Bad + "\"}")]
    [InlineData("api/uploads/check", "{\"" + Bad + "\":1}")]
    public async Task OtherEndpoints_AnswerBadRequest_WithoutLogging(string path, string body)
    {
        var service = await Started();
        var browser = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(service.Snapshot.AccessCode!)).Status);
        var before = LogCount;

        var reply = await browser.Send(HttpMethod.Post, path, body);

        Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
        Assert.Equal("{\"error\":\"bad_request\"}", reply.Body);
        Assert.Equal(before, LogCount);
    }
}
