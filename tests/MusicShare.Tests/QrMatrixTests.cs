using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace MusicShare.Tests;

/// <summary>面板上的二维码（T-011）。</summary>
public sealed class QrMatrixTests
{
    /// <summary>按面板的画法渲染（黑块白底、四周留 4 格），再交给扫码库读。</summary>
    private static string? Decode(bool[,] matrix)
    {
        const int module = 4, quiet = 4;
        var size = (matrix.GetLength(0) + quiet * 2) * module;
        var pixels = new byte[size * size];
        Array.Fill(pixels, (byte)255);
        for (var y = 0; y < matrix.GetLength(0) * module; y++)
        for (var x = 0; x < matrix.GetLength(1) * module; x++)
            if (matrix[y / module, x / module])
                pixels[(y + quiet * module) * size + x + quiet * module] = 0;

        var source = new RGBLuminanceSource(pixels, size, size, RGBLuminanceSource.BitmapFormat.Gray8);
        return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)))?.Text;
    }

    // TC-750-034
    [Theory]
    [InlineData("https://192.168.1.20:48760/")]
    [InlineData("https://10.0.5.8:48769/")]
    [InlineData("https://172.31.255.254:65535/")]
    public void TheCodeReadsBackAsTheAddress(string url) => Assert.Equal(url, Decode(QrMatrix.Create(url)));

    [Fact]
    public void TheMatrixHasNoBorderOfItsOwn()
    {
        var matrix = QrMatrix.Create("https://192.168.1.20:48760/");

        Assert.Equal(matrix.GetLength(0), matrix.GetLength(1));
        // 版本 1 是 21 格，每升一版多 4 格
        Assert.Equal(1, matrix.GetLength(0) % 4);
        // 左上角就是定位图形，不是留白
        Assert.True(matrix[0, 0]);
        Assert.False(matrix[1, 1]);
    }

    private static ShareSnapshot Snapshot(ShareState state, params string[] urls) =>
        new(state, "123456", urls.Select(u => new ShareAddress("WLAN", u)).ToArray(), true, 0);

    [Fact]
    public void NoCode_WhenThereIsNothingToOpen()
    {
        Assert.Null(QrMatrix.Pick(Snapshot(ShareState.Off, "https://192.168.1.20:48760/"), null));
        Assert.Null(QrMatrix.Pick(Snapshot(ShareState.On), "https://192.168.1.20:48760/"));
    }

    [Fact]
    public void TheCodeFollowsTheChosenAddress()
    {
        var both = Snapshot(ShareState.On, "https://192.168.1.20:48760/", "https://10.0.5.8:48760/");

        Assert.Equal("https://192.168.1.20:48760/", QrMatrix.Pick(both, null));
        Assert.Equal("https://10.0.5.8:48760/", QrMatrix.Pick(both, "https://10.0.5.8:48760/"));
        // 选过的地址没了就换第一个
        Assert.Equal("https://192.168.1.20:48760/", QrMatrix.Pick(both, "https://172.16.0.2:48760/"));
    }

    [Fact]
    public void TheNoteNextToTheCode() => Assert.Equal(
        "请每次用同一个浏览器打开，否则不会显示下载过哪些歌；微信、钉钉等 App 里打开时下载可能受限", ShareTexts.QrNote);
}
