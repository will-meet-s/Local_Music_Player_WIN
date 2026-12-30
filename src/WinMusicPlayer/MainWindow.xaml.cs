using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicCore.ViewModels;
using MusicShare;
using WinMusicPlayer.Interop;
using WinMusicPlayer.Views;
using WinRT.Interop;
using Windows.Storage.Pickers;
using Windows.UI;

namespace WinMusicPlayer;

public sealed partial class MainWindow : Window
{
    private bool _sizingInitialized;
    private double _lastRasterizationScale;
    private bool _picking;
    private bool _togglingShare;

    private readonly DispatcherQueueTimer _noticeTimer;

    public MainWindow()
    {
        InitializeComponent();

        var applied = WindowBackdrop.Apply(this, RootLayer);
        CrashLog.WriteNote(applied ? "Backdrop-ok" : "Backdrop-fallback",
            WindowBackdrop.Diagnostics ?? "(无诊断信息)");

        Title = "音乐播放器";
        AppWindow.Title = "音乐播放器";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Resources", "AppIcon.ico"));

        // DEF-004：标题栏延伸进内容区，和内容区共用同一层亚克力/底色层，不再是系统画的那一块纯色
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ApplyTitleBarButtonColors();

        RootLayer.Loaded += OnRootLoaded;
        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnWindowActivated;

        // 主窗口只创建一次，不需要退订
        App.ViewModel.FolderPickRequested += async () => await PickFolderAsync();

        SharePanelView.ToggleRequested += async () => await ToggleShareAsync();
        App.Share.Changed += () => DispatcherQueue.TryEnqueue(UpdateShareButton);
        UpdateShareButton();
        // 网页传来的新歌进曲库（MPC-750 设计 4.5）
        App.Share.FilesUploaded += (folder, paths) =>
            DispatcherQueue.TryEnqueue(() => App.ViewModel.AddUploadedFiles(folder, paths));

        // Notice 提示条（T-008，界面接入方案 v1 §2.2）：3 秒后自动关闭，用户手动关闭时同样清空
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(3);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => ViewModel.Notice = null;
        ViewModel.PropertyChanged += OnNoticeViewModelPropertyChanged;
    }

    private void OnNoticeViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.Notice)) return;

        _noticeTimer.Stop();
        if (ViewModel.Notice is not null) _noticeTimer.Start();
    }

    private void OnNoticeCloseButtonClick(InfoBar sender, object args) => ViewModel.Notice = null;

    /// <summary>各视图统一通过它拿到唯一的 ViewModel 实例，再用 x:Bind 绑定。</summary>
    public PlayerViewModel ViewModel => App.ViewModel;

    /// <summary>供 T-002 的 FolderPicker 做 InitializeWithWindow 用。</summary>
    public IntPtr Hwnd => WindowNative.GetWindowHandle(this);

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        // 根 Grid 的 Loaded 是第一次能拿到 XamlRoot（从而拿到缩放比例）的地方
        if (_sizingInitialized) return;
        _sizingInitialized = true;

        _lastRasterizationScale = RootLayer.XamlRoot.RasterizationScale;
        WindowSizing.Initialize(AppWindow, _lastRasterizationScale);

        RootLayer.XamlRoot.Changed += OnXamlRootChanged;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale == _lastRasterizationScale) return;

        _lastRasterizationScale = sender.RasterizationScale;
        WindowSizing.ApplyMinimumSize(AppWindow, _lastRasterizationScale);
    }

    /// <summary>
    /// 关窗不退出：取消关闭并隐藏窗口，托盘图标还在，播放继续。真正退出走托盘菜单的
    /// 「退出」→ App.Quit()，那时 IsQuitting 已经是 true，这里不会再取消。
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!((App)Application.Current).IsQuitting)
        {
            args.Cancel = true;
            sender.Hide();
        }
    }

    /// <summary>
    /// 右上角三个系统按钮背景透明，前景色用我们自己的文字色——
    /// 否则延伸进内容区以后，这三个按钮还是系统默认的浅色，和深色主题不搭。
    /// </summary>
    private void ApplyTitleBarButtonColors()
    {
        var foreground = ViewFormat.ResourceColor("TextBrush", Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1F));
        var inactiveForeground = ViewFormat.ResourceColor("SecondaryTextBrush", Color.FromArgb(0xFF, 0x45, 0x45, 0x4E));
        var hoverBackground = ViewFormat.ResourceColor("TitleBarButtonHoverColor", Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
        var pressedBackground = ViewFormat.ResourceColor("TitleBarButtonPressedColor", Color.FromArgb(0x1A, 0x00, 0x00, 0x00));

        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = foreground;
        tb.ButtonInactiveForegroundColor = inactiveForeground;
        tb.ButtonHoverBackgroundColor = hoverBackground;
        tb.ButtonHoverForegroundColor = foreground;
        tb.ButtonPressedBackgroundColor = pressedBackground;
        tb.ButtonPressedForegroundColor = foreground;
        // 关闭按钮悬停时的红色由系统自己处理，不用设置
    }

    /// <summary>失焦时标题文字退化成二级文字色，和系统标题栏的习惯一致。</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        AppTitleText.Foreground = args.WindowActivationState == WindowActivationState.Deactivated
            ? ViewFormat.ResourceBrush("SecondaryTextBrush", Color.FromArgb(0xFF, 0x45, 0x45, 0x4E))
            : ViewFormat.ResourceBrush("TextBrush", Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1F));
    }

    private void OnDismissError(object sender, RoutedEventArgs e) => ViewModel.ErrorMessage = null;

    /// <returns>用户选定的文件夹；取消、出错或选择框已经开着时为 null。</returns>
    private async Task<string?> PickFolderAsync()
    {
        if (_picking) return null;     // 防止连点弹出两个选择框
        _picking = true;
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                SettingsIdentifier = "WinMusicPlayer.MusicFolder",
                CommitButtonText = "选择此文件夹"
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, Hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return null;                        // 点「取消」，什么都不做
            if (!await ConfirmSwitchAsync(folder.Path)) return null;

            // 先让网页传歌换到新文件夹，再重扫曲库（MPC-750 设计 4.8）
            await App.Share.SwitchFolderAsync(folder.Path);
            ViewModel.Scan(folder.Path);
            return folder.Path;
        }
        catch (Exception e)
        {
            ViewModel.ErrorMessage = $"无法打开文件夹选择框：{e.Message}";
            CrashLog.Write("FolderPicker", e);
            return null;
        }
        finally { _picking = false; }
    }

    /// <summary>有传输时换文件夹会打断它们，先问一下。重选同一个文件夹不打断，不问。</summary>
    private async Task<bool> ConfirmSwitchAsync(string folder)
    {
        var transfers = App.Share.Snapshot.ActiveTransfers;
        if (transfers == 0 || string.Equals(folder, ViewModel.FolderPath, StringComparison.OrdinalIgnoreCase))
            return true;

        return await ConfirmShareDialogAsync(ShareTexts.SwitchFolderConfirm(transfers), ShareTexts.SwitchFolderButton,
            ContentDialogButton.Close);
    }

    private async Task<bool> ConfirmShareDialogAsync(string message, string primaryButton,
        ContentDialogButton defaultButton)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootLayer.XamlRoot,
            Title = ShareTexts.Title,
            Content = message,
            PrimaryButtonText = primaryButton,
            CloseButtonText = ShareTexts.CancelButton,
            DefaultButton = defaultButton
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ToggleShareAsync()
    {
        if (_togglingShare) return;
        _togglingShare = true;
        try
        {
            SharePanelView.ShowStartError(null);
            if (App.Share.Snapshot.State == ShareState.On)
            {
                await App.Share.StopAsync();
                return;
            }

            var error = await App.Share.StartAsync(ViewModel.FolderPath ?? "");
            if (error == ShareStartError.FolderMissing)
            {
                // 弹窗前先关掉浮层，两个弹出层叠在一起会互相遮挡
                ShareFlyout.Hide();
                if (!await ConfirmShareDialogAsync(ShareTexts.ChooseFolderFirst, ShareTexts.ChooseFolderButton,
                        ContentDialogButton.Primary)) return;
                if (await PickFolderAsync() is not { } folder) return;

                // 选好后自动继续开启（设计 4.1）
                error = await App.Share.StartAsync(folder);
                ShareFlyout.ShowAt(ShareButton);
            }

            if (error != ShareStartError.None) SharePanelView.ShowStartError(ShareTexts.ForStartError(error));
        }
        catch (Exception e)
        {
            ViewModel.ErrorMessage = ShareTexts.ForStartError(ShareStartError.Unknown);
            CrashLog.WriteNote("Share", $"开关操作失败: {e.GetType().Name}");
        }
        finally { _togglingShare = false; }
    }

    private void UpdateShareButton() => ShareButtonText.Text = ShareTexts.ButtonLabel(App.Share.Snapshot.State);
}
