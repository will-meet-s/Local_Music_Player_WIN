using System.Security.Cryptography;
using System.Text;

namespace MusicShare.Auth;

/// <summary>软件上显示的 6 位访问码，每次开启换新（FR-004、设计 5.1）。不写日志。</summary>
internal sealed class AccessCode
{
    private const int Length = 6;

    private AccessCode(string value) => Value = value;

    public string Value { get; }

    public static AccessCode Generate() => new(RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"));

    /// <summary>只认半角数字：全角数字等别的 Unicode 数字算格式不对，不算输错一次。</summary>
    public static bool IsWellFormed(string? text) => text is { Length: Length } && text.All(char.IsAsciiDigit);

    /// <summary>固定时间比较，不能从响应快慢猜出前几位。</summary>
    public bool Matches(string candidate) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(Value));
}
