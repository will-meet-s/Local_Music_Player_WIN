using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicShare;

namespace WinMusicPlayer.Views;

public sealed partial class SharePanel : UserControl
{
    private string? _startError;

    public SharePanel()
    {
        InitializeComponent();
        TitleText.Text = ShareTexts.Title;
        CertificateText.Text = ShareTexts.CertificateNote;
        FirewallText.Text = ShareTexts.FirewallNote;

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
    }
}
