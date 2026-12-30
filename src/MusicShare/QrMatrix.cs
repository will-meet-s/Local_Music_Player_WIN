using Net.Codecrete.QrCodeGenerator;

namespace MusicShare;

/// <summary>面板上的二维码（MPC-750 T-011）。这里只出点阵，面板负责画。</summary>
public static class QrMatrix
{
    /// <returns><c>[行, 列]</c>，true 为黑。不含四周留白，留白由面板画。</returns>
    public static bool[,] Create(string url)
    {
        var code = QrCode.EncodeText(url, QrCode.Ecc.Medium);
        var matrix = new bool[code.Size, code.Size];
        for (var y = 0; y < code.Size; y++)
        for (var x = 0; x < code.Size; x++)
            matrix[y, x] = code.GetModule(x, y);
        return matrix;
    }

    /// <summary>二维码该显示哪个地址：选过的还在就用它，否则第一个。</summary>
    /// <returns>没开启或没有可用地址时为 null，不显示二维码。</returns>
    public static string? Pick(ShareSnapshot snapshot, string? chosen)
    {
        if (snapshot.State != ShareState.On || snapshot.Addresses.Count == 0) return null;

        return snapshot.Addresses.Any(a => a.Url == chosen) ? chosen : snapshot.Addresses[0].Url;
    }
}
