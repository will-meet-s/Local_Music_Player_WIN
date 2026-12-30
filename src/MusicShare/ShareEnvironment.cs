using Microsoft.AspNetCore.Builder;
using MusicShare.Net;

namespace MusicShare;

/// <summary>
/// 可替换项（MPC-750 设计 7.4）。只对测试工程和测试宿主可见，产品只用默认值。
/// </summary>
internal sealed class ShareEnvironment
{
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>证书保存的位置。</summary>
    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMusicPlayer", "share");

    public ILanAddressProvider Addresses { get; set; } = new LanAddressProvider(new SystemNicSource());

    public ISecretProtector Protector { get; set; } = new DpapiProtector();

    public int FirstPort { get; set; } = 48760;

    /// <summary>绑定端口。测试用它模拟端口被占用。</summary>
    public Func<WebApplication, int, Task> Bind { get; set; } = (app, _) => app.StartAsync();
}
