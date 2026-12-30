using System.Text.Json;

namespace MusicShare.TestHost;

/// <summary>
/// 命令行宿主的全部行为（MPC-750 设计 7.4）。从标准输入读命令，每条返回一行 JSON。
/// </summary>
public static class HostSession
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <returns>进程退出码：0 正常，2 参数错误。</returns>
    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output)
    {
        if (!TryParse(args, out var dataDir, out var folder, out var loopbackPrefix))
        {
            Write(output, new { error = "bad_arguments" });
            return 2;
        }

        Directory.CreateDirectory(dataDir);
        var log = Path.Combine(dataDir, "share.log");
        var logLock = new object();

        var environment = new ShareEnvironment { DataDirectory = dataDir };
        var loopback = loopbackPrefix is { } prefix ? new LoopbackAddresses(prefix) : null;
        if (loopback is not null) environment.Addresses = loopback;
        if (!OperatingSystem.IsWindows()) environment.Protector = new UnprotectedOnNonWindows();

        await using var service = new ShareService(environment);
        service.Diagnostic = (message, error) =>
        {
            var line = error is null ? message : $"{message}: {error.GetType().Name}";
            lock (logLock) File.AppendAllText(log, line + Environment.NewLine);
        };

        var started = await service.StartAsync(folder);
        var address = service.Snapshot.Addresses.Count > 0 ? service.Snapshot.Addresses[0].Url : null;
        Write(output, new
        {
            pid = Environment.ProcessId,
            url = address,
            code = service.Snapshot.AccessCode,
            error = started.ToString()
        });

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
                // 只有 --loopback 时能换地址；和真实的地址变化走同一套处理
                case "addresses" when parts.Length == 2:
                    if (loopback?.TrySet(parts[1]) != true)
                    {
                        Write(output, new { error = "bad_address" });
                        continue;
                    }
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

    private static bool TryParse(string[] args, out string dataDir, out string folder, out int? loopbackPrefix)
    {
        dataDir = "";
        folder = "";
        loopbackPrefix = null;
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--loopback")
            {
                // 掩码位数可以省略，默认 8
                loopbackPrefix = 8;
                if (i + 1 < args.Length && LoopbackAddresses.TryParsePrefix(args[i + 1], out var prefix))
                {
                    loopbackPrefix = prefix;
                    i++;
                }
                continue;
            }

            if (i + 1 >= args.Length) return false;
            if (name == "--data-dir") dataDir = args[++i];
            else if (name == "--folder") folder = args[++i];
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
