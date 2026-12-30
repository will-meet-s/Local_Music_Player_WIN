using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MusicShare.Net;

namespace MusicShare.Tests;

public sealed class ShareCertificateTests : IDisposable
{
    private readonly TempFolder _data = new();
    private readonly ManualTimeProvider _time = new();

    public void Dispose() => _data.Dispose();

    private string CertFile => Path.Combine(_data.Path, "cert.bin");

    private X509Certificate2 Load() => ShareCertificate.LoadOrCreate(_data.Path, new FlipProtector(), _time);

    private string Thumbprint()
    {
        using var certificate = Load();
        return certificate.Thumbprint;
    }

    [Fact]
    public void NewCertificate_IsEcdsaP256_WithOnlyTheFixedName_ForTenYears()
    {
        using var certificate = Load();

        Assert.Equal("CN=WinMusicPlayer", certificate.Subject);
        Assert.True(certificate.HasPrivateKey);
        using var key = certificate.GetECDsaPublicKey();
        Assert.Equal(256, key!.KeySize);
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Equal(new[] { "winmusicplayer.local" }, names.EnumerateDnsNames());
        Assert.Empty(names.EnumerateIPAddresses());
        var years = (certificate.NotAfter - certificate.NotBefore).TotalDays / 365.25;
        Assert.InRange(years, 9.9, 10.1);
    }

    [Fact]
    public void SecondLoad_ReturnsTheSameCertificate() => Assert.Equal(Thumbprint(), Thumbprint());

    [Fact]
    public void StoredFile_GoesThroughTheProtector()
    {
        Load().Dispose();

        var bytes = File.ReadAllBytes(CertFile);

        Assert.ThrowsAny<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(bytes, null));
        Assert.Equal(new[] { "cert.bin" }, Directory.GetFiles(_data.Path).Select(Path.GetFileName));
    }

    /// <summary>TC-750-143。</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("random")]
    [InlineData("truncated")]
    public void DamagedFile_IsReplaced_AndTheReplacementIsStable(string damage)
    {
        var original = Thumbprint();
        var bytes = File.ReadAllBytes(CertFile);
        File.WriteAllBytes(CertFile, damage switch
        {
            "empty" => Array.Empty<byte>(),
            "random" => RandomNumberGenerator.GetBytes(bytes.Length),
            _ => bytes[..(bytes.Length / 2)]
        });

        var replacement = Thumbprint();

        Assert.NotEqual(original, replacement);
        Assert.Equal(replacement, Thumbprint());
    }

    [Fact]
    public void CertificateWithMoreThan30DaysLeft_IsKept()
    {
        var original = Thumbprint();

        _time.Advance(TimeSpan.FromDays(3650 - 40));

        Assert.Equal(original, Thumbprint());
    }

    [Fact]
    public void CertificateWithLessThan30DaysLeft_IsReplaced()
    {
        var original = Thumbprint();

        _time.Advance(TimeSpan.FromDays(3650 - 20));

        Assert.NotEqual(original, Thumbprint());
    }

    [WindowsFact]
    public void Dpapi_StoresSomethingUnreadable_AndLoadsTheSameCertificateAgain()
    {
        using var first = ShareCertificate.LoadOrCreate(_data.Path, new DpapiProtector(), _time);
        using var second = ShareCertificate.LoadOrCreate(_data.Path, new DpapiProtector(), _time);

        Assert.Equal(first.Thumbprint, second.Thumbprint);
        Assert.ThrowsAny<CryptographicException>(
            () => X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(CertFile), null));
    }
}
