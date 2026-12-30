using System.Text.Json;

namespace MusicShare.TestHost;

/// <summary>
/// 命令行宿主的全部行为（MPC-750 设计 7.4）。从标准输入读命令，每条返回一行 JSON。
/// <c>--loopback</c> 和 <c>addresses</c> 随 T-003 的地址功能加入。
/// </summary>
public static class HostSession
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <returns>进程退出码：0 正常，2 参数错误。</returns>
    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output)
    {
        if (!TryParse(args, out var dataDir, out var folder))
        {
            Write(output, new { error = "bad_arguments" });
            return 2;
        }

        Directory.CreateDirectory(dataDir);
        var log = Path.Combine(dataDir, "share.log");
        var logLock = new object();

        await using var service = new ShareService();
        service.Diagnostic = (message, error) =>
        {
            var line = error is null ? message : $"{message}: {error.GetType().Name}";
            lock (logLock) File.AppendAllText(log, line + Environment.NewLine);
        };

        await service.StartAsync(folder);
        var address = service.Snapshot.Addresses.Count > 0 ? service.Snapshot.Addresses[0].Url : null;
        Write(output, new { pid = Environment.ProcessId, url = address, code = service.Snapshot.AccessCode });

        while (await input.ReadLineAsync() is { } command)
        {
            var parts = command.Trim().Split(' ', 2);
            var error = ShareStartError.None;
            switch (parts[0])
            {
                case "start":
                    error = await service.StartAsync(folder);
                    break;
                case "stop":
                    await service.StopAsync();
                    break;
                case "switch" when parts.Length == 2:
                    folder = parts[1];
                    await service.SwitchFolderAsync(folder);
                    break;
                case "snapshot":
                    break;
                case "exit":
                    await service.StopAsync();
                    Write(output, Describe(service.Snapshot, error));
                    return 0;
                default:
                    Write(output, new { error = "unknown_command" });
                    continue;
            }
            Write(output, Describe(service.Snapshot, error));
        }

        return 0;
    }

    private static object Describe(ShareSnapshot s, ShareStartError error) => new
    {
        state = s.State.ToString(),
        error = error.ToString(),
        folderAvailable = s.FolderAvailable,
        activeTransfers = s.ActiveTransfers,
        code = s.AccessCode,
        addresses = s.Addresses
    };

    private static bool TryParse(string[] args, out string dataDir, out string folder)
    {
        dataDir = "";
        folder = "";
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length) return false;
            if (args[i] == "--data-dir") dataDir = args[i + 1];
            else if (args[i] == "--folder") folder = args[i + 1];
            else return false;
        }
        return dataDir.Length > 0;
    }

    private static void Write(TextWriter output, object value)
    {
        output.WriteLine(JsonSerializer.Serialize(value, Json));
        output.Flush();
    }
}
