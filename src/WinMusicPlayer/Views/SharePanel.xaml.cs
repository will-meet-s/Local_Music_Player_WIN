using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MusicShare;
using Windows.Foundation;

namespace WinMusicPlayer.Views;

public sealed partial class SharePanel : UserControl
{
    // 二维码每格的边长（DIP）。6 时整个码约 4 厘米，在 100%、150%、200% 缩放下都是整像素
    private const double ModuleSize = 6;
    private const int QuietModules = 4;

    private string? _startError;
    private string? _qrUrl;
    private string? _drawnUrl;

    public SharePanel()
    {
        InitializeComponent();
        TitleText.Text = ShareTexts.Title;
        CertificateText.Text = ShareTexts.CertificateNote;
        FirewallText.Text = ShareTexts.FirewallNote;
        QrNoteText.Text = ShareTexts.QrNote;
        QrAddressBox.Header = ShareTexts.QrAddressLabel;
        QrBorder.Padding = new Thickness(QuietModules * ModuleSize);

        // 面板只创建一次、和主窗口同寿命，不需要退订。Changed 在任意线程触发
        App.Share.Changed += () => DispatcherQueue.TryEnqueue(Render);
        Render();
    }

    /// <summary>用户点了开启/关闭。弹窗和选文件夹由主窗口处理。</summary>
    public event Action? ToggleRequested;

    /// <summary>传 null 清除上一次的开启失败原因。</summary>
    public void ShowStartError(string? message)
    {
        _startError = message;
        Render();
    }

    private void OnToggleClick(object sender, RoutedEventArgs e) => ToggleRequested?.Invoke();

    private void Render()
    {
        var snapshot = App.Share.Snapshot;
        StatusText.Text = ShareTexts.StatusText(snapshot.State);
        ShareToggle.Content = ShareTexts.ToggleText(snapshot.State);
        ShareToggle.IsEnabled = snapshot.State is ShareState.Off or ShareState.On;

        var problem = ShareTexts.ForSnapshot(snapshot) ?? _startError;
        ProblemText.Text = problem ?? "";
        ProblemText.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;

        CodeText.Text = snapshot.AccessCode is { } code ? ShareTexts.AccessCodeLine(code) : "";
        CodeText.Visibility = snapshot.AccessCode is null ? Visibility.Collapsed : Visibility.Visible;

        var showAccess = snapshot.State == ShareState.On && snapshot.Addresses.Count > 0;
        AddressText.Text = string.Join('\n', snapshot.Addresses.Select(ShareTexts.AddressLine));
        AccessSection.Visibility = showAccess ? Visibility.Visible : Visibility.Collapsed;
        RenderQr(snapshot);
    }

    private void OnQrAddressChanged(object sender, SelectionChangedEventArgs e)
    {
        // 重填列表时也会触发，那时没有选中项
        if (QrAddressBox.SelectedItem is not ComboBoxItem { Tag: string url }) return;

        _qrUrl = url;
        DrawQr(url);
    }

    private void RenderQr(ShareSnapshot snapshot)
    {
        var url = QrMatrix.Pick(snapshot, _qrUrl);
        if (url is null) return;

        // 传输个数变化也会走到这里：地址没变就不动下拉框，免得打开着的列表被关掉
        var shown = QrAddressBox.Items.Cast<ComboBoxItem>().Select(i => (string)i.Content);
        var lines = snapshot.Addresses.Select(ShareTexts.AddressLine).ToArray();
        if (!shown.SequenceEqual(lines))
        {
            QrAddressBox.Items.Clear();
            foreach (var address in snapshot.Addresses)
                QrAddressBox.Items.Add(new ComboBoxItem { Content = ShareTexts.AddressLine(address), Tag = address.Url });
        }
        QrAddressBox.SelectedItem = QrAddressBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == url);
        QrAddressBox.Visibility = lines.Length > 1 ? Visibility.Visible : Visibility.Collapsed;

        _qrUrl = url;
        DrawQr(url);
    }

    private void DrawQr(string url)
    {
        if (url == _drawnUrl) return;

        var matrix = QrMatrix.Create(url);
        var size = matrix.GetLength(0);
        var modules = new GeometryGroup();
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            if (matrix[y, x])
                modules.Children.Add(new RectangleGeometry
                {
                    Rect = new Rect(x * ModuleSize, y * ModuleSize, ModuleSize, ModuleSize)
                });
        QrPath.Data = modules;
        // 固定大小：不让它按黑块的外框缩放
        QrPath.Width = QrPath.Height = size * ModuleSize;
        _drawnUrl = url;
    }
}
