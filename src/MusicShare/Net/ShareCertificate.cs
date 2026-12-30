using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MusicShare.Net;

internal interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>用 Windows 当前用户的密钥加密（DPAPI），换一个用户或换一台电脑都解不开。</summary>
internal sealed class DpapiProtector : ISecretProtector
{
    public byte[] Protect(byte[] data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    }
}

/// <summary>
/// 每台电脑自己生成一张自签名证书，固定使用（NFR-010、设计 5.3）。地址变化不重新生成，
/// 否则浏览器每次都要重新警告。不装进系统证书库，不提供导出。
/// </summary>
internal static class ShareCertificate
{
    private const string FileName = "cert.bin";
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    public static X509Certificate2 LoadOrCreate(string directory, ISecretProtector protector, TimeProvider time)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        var now = time.GetUtcNow();

        if (File.Exists(path))
        {
            // 读文件出错直接抛出：这时重新生成会无缘无故换掉证书
            var stored = File.ReadAllBytes(path);
            var existing = TryLoad(stored, protector);
            if (existing is not null)
            {
                if (existing.NotAfter.ToUniversalTime() - now.UtcDateTime >= RenewBefore) return existing;
                existing.Dispose();
            }
        }

        var pfx = Create(now);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, protector.Protect(pfx));
        File.Move(temporary, path, overwrite: true);
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    /// <returns>解不开或内容损坏时为 null。</returns>
    private static X509Certificate2? TryLoad(byte[] stored, ISecretProtector protector)
    {
        if (stored.Length == 0) return null;
        try
        {
            return X509CertificateLoader.LoadPkcs12(protector.Unprotect(stored), null);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[] Create(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=WinMusicPlayer", key, HashAlgorithmName.SHA256);

        // 不写 IP、电脑名和用户名：证书在握手时是明文给对方看的
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("winmusicplayer.local");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(-1).AddYears(10));
        return certificate.Export(X509ContentType.Pfx);
    }
}
