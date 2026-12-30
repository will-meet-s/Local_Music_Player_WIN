using System.Text;

// 固定用 UTF-8（不带 BOM）：Console.In 在 Windows 上按控制台代码页解码，中文路径会读错
var utf8 = new UTF8Encoding(false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8);
return await MusicShare.TestHost.HostSession.RunAsync(args, input, output);
