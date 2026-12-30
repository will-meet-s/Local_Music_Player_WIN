using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MusicShare.Net;

namespace MusicShare.Tests;

/// <summary>TC-750-142 第 1 步：直接按 PFX 和 PEM 读 cert.bin，都读不出证书和私钥。第 2 步在 tests/browser/api.test.js。</summary>
public sealed class CertificateFileTests : IDisposable
{
    private readonly TempFolder _data = new();

    public void Dispose() => _data.Dispose();

    [WindowsFact]
    public void CertBin_CannotBeReadAsPfxOrPem()
    {
        using var certificate = ShareCertificate.LoadOrCreate(_data.Path, new DpapiProtector(), TimeProvider.System);
        var stored = File.ReadAllBytes(Path.Combine(_data.Path, "cert.bin"));

        Assert.Empty(Readable(stored));
        // 解密以后能读出来，说明上面的读法有效
        Assert.Equal(new[] { "PFX" }, Readable(new DpapiProtector().Unprotect(stored)));
    }

    [Fact]
    public void TheCheckItself_RecognisesPfxAndPem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        Assert.Equal(new[] { "PFX" }, Readable(certificate.Export(X509ContentType.Pfx)));
        Assert.Equal(new[] { "PEM 证书" }, Readable(Encoding.ASCII.GetBytes(certificate.ExportCertificatePem())));
        Assert.Equal(new[] { "PEM 私钥" }, Readable(Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem())));
    }

    private static List<string> Readable(byte[] content)
    {
        var text = Encoding.Latin1.GetString(content);
        var found = new List<string>();
        Try("PFX", () => X509CertificateLoader.LoadPkcs12(content, null).Dispose());
        Try("PEM 证书", () => X509Certificate2.CreateFromPem(text).Dispose());
        Try("PEM 私钥", () =>
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(text);
        });
        return found;

        void Try(string kind, Action read)
        {
            try
            {
                read();
                found.Add(kind);
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException)
            {
            }
        }
    }
}
