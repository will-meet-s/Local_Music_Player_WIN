using System.Security.Cryptography;
using System.Text;

namespace MusicShare.Auth;

/// <summary>会话只在内存里，只存令牌的 SHA-256；随功能关闭一起丢掉（设计 5.1）。</summary>
internal sealed class SessionStore
{
    private const int MaxSessions = 100;

    private readonly object _sync = new();
    private readonly HashSet<string> _hashes = new();
    private readonly Queue<string> _oldestFirst = new();

    /// <returns>给浏览器的令牌。</returns>
    public string Create()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = Hash(token);
        lock (_sync)
        {
            if (_hashes.Count >= MaxSessions) _hashes.Remove(_oldestFirst.Dequeue());
            _hashes.Add(hash);
            _oldestFirst.Enqueue(hash);
        }
        return token;
    }

    public bool IsValid(string? token) => IdOf(token) is not null;

    /// <summary>会话的标识（令牌的哈希），用来区分传输是谁建的。</summary>
    /// <returns>令牌无效时为 null。</returns>
    public string? IdOf(string? token)
    {
        if (token is not { Length: 64 }) return null;
        var hash = Hash(token);
        lock (_sync) return _hashes.Contains(hash) ? hash : null;
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
