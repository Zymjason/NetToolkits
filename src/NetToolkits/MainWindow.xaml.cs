using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using NetToolkits.Controls;
using NetToolkits.Modules.NetMoniter.Native;
using NetToolkits.Modules.NetMoniter.Services;
using NetToolkits.Modules.NetMoniter.Views;
using NetToolkits.Services;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using UserControl = System.Windows.Controls.UserControl;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace NetToolkits;

/// <summary>Shell window: module switcher, borderless chrome, tray behaviour and page routing.</summary>
public partial class MainWindow : Window
{
    private bool _reallyClosing;
    private long _tick;
    private System.Windows.Interop.HwndSource? _hitTestSource;
    private System.Windows.Interop.HwndSource? _settingsSource;
    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private Rect _boundsBeforeFullScreen;
    private bool _fullScreen;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        Closing += OnClosing;
        Activated += (_, _) => UpdateModeCard();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public Modules.NetMoniter.Views.LiveView LivePanelControl => LivePanel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hitTestSource = NetToolkits.Native.WindowHitTest.Attach(this, CustomCaptionHeight);
        _settingsSource = NetToolkits.Native.WindowHitTest.HookSettingChange(this, () =>
        {
            if (App.Instance.Settings.Theme == "System")
            {
                ThemeManager.Apply(Services.ThemeMode.System);
                ApplyChromeColors();
            }
        });

        var version = App.Version;
        VersionText.Text = "v" + version;
        BetaBadge.Visibility = App.IsBeta ? Visibility.Visible : Visibility.Collapsed;

        ApplyChromeColors();
        UpdateToolbarState();
        Topmost = App.Instance.Settings.AlwaysOnTop;

        LivePanel.Bind(App.Instance.Traffic);
        StatsPanel.Store = App.Instance.Store;
        ReportsPanel.Store = App.Instance.Store;
        SettingsPanel.Settings = App.Instance.Settings;
        SettingsPanel.OnRestartRequested += RestartWithMode;
        AlertsPanel.Attach(App.Instance.Settings);
        ApplySidebarState(App.Instance.Settings.SidebarCollapsed);

        App.Instance.Traffic.Sample += OnSample;
        App.Instance.Traffic.StatusChanged += OnStatus;
        ThemeManager.ThemeChanged += (_, _) => ApplyChromeColors();

        UpdateModeCard();
        StatsPanel.RefreshAll();
        FooterText.Text = "数据目录：" + App.Instance.Settings.Root;
        Anim.FadeIn(PageHost);
    }

    /// <summary>The whole title bar strip counts as the caption for dragging, minus the buttons.</summary>
    private double CustomCaptionHeight(Point point)
    {
        // Only the title strip is a caption; the region under it must stay clickable (tabs, buttons).
        return 44;
    }


    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _fullScreen)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnToggleSidebar(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ApplyChromeColors()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Modules.NetMoniter.Native.WindowTheme.ApplyDark(handle, ThemeManager.IsDark);
    }

    private void UpdateToolbarState()
    {
        TopButton.Foreground = Topmost
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("MutedBrush");
        MaxButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private void OnSample(object? sender, SampleSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            LivePanel.Apply(snapshot);
            if (++_tick % 2 == 0)
            {
                App.Instance.UpdateTrayText($"NetToolkits  ↓{ByteFormat.Speed(snapshot.TotalRx)}  ↑{ByteFormat.Speed(snapshot.TotalTx)}");
            }
        });
    }

    private void OnStatus(object? sender, string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            FooterText.Text = message;
            UpdateModeCard();
        });
    }

    private void UpdateModeCard()
    {
        var traffic = App.Instance.Traffic;
        bool admin = Elevation.IsAdministrator();
        if (traffic.Mode == CollectionMode.Enhanced)
        {
            ModeTitle.Text = "增强模式 · ETW";
            ModeTitle.Foreground = (Brush)FindResource("TxBrush");
            ModeDetail.Text = "内核网络跟踪运行中，字节数精确到进程。";
            ElevateButton.Visibility = Visibility.Collapsed;
            StatusText.Text = traffic.IsPaused ? "已暂停" : "增强采集";
        }
        else
        {
            ModeTitle.Text = "标准模式";
            ModeTitle.Foreground = (Brush)FindResource("AccentBrush");
            ModeDetail.Text = admin
                ? "已在管理员权限下运行；点击下方按钮启用 ETW 精确采集。"
                : "按进程估算流量，无需管理员权限。升级为增强模式可获得精确字节数。";
            ElevateButton.Visibility = Visibility.Visible;
            StatusText.Text = traffic.IsPaused ? "已暂停" : "采集中";
        }
        StatusDot.Fill = (Brush)FindResource(traffic.IsPaused ? "AccentBrush" : "TxBrush");
        PauseButton.Content = traffic.IsPaused ? "继续" : "暂停";
    }

    internal void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        UpdateModeCard();
    }

    internal void CloseForReal()
    {
        _reallyClosing = true;
        Close();
    }

    private void OnElevateClick(object sender, RoutedEventArgs e) => RestartWithMode(CollectionMode.Enhanced);

    private void RestartWithMode(CollectionMode mode)
    {
        if (mode == CollectionMode.Enhanced && !Elevation.IsAdministrator())
        {
            var result = MessageBox.Show(this,
                "增强模式需要管理员权限，将以内核网络跟踪（ETW）精确统计每个进程的上传/下载流量。\n\n是否以管理员身份重新启动 NetToolkits？",
                "切换到增强模式", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;
            try
            {
                App.Instance.Settings.StartElevated = true;
                Elevation.RelaunchElevated("--elevated");
                CloseForReal();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法以管理员身份启动：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        App.Instance.Settings.StartElevated = mode == CollectionMode.Enhanced && Elevation.IsAdministrator();
        App.Instance.Traffic.Restart(mode);
        UpdateModeCard();
        FooterText.Text = mode == CollectionMode.Enhanced ? "已切换到增强模式（ETW 精确统计）" : "已切换到标准模式";
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        App.Instance.Traffic.TogglePause();
        UpdateModeCard();
    }

    // ---------- window chrome ----------

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase)
        {
            // Send the system move message so Aero Snap and multi-monitor gestures keep working;
            // DragMove() alone would fight the caption hit-test.
            try
            {
                ReleaseCapture();
                SendMessage(new System.Windows.Interop.WindowInteropHelper(this).Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
            }
            catch
            {
                try { DragMove(); } catch { }
            }
        }
    }

    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateToolbarState();
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnTopClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        App.Instance.Settings.AlwaysOnTop = Topmost;
        UpdateToolbarState();
        FooterText.Text = Topmost ? "窗口已置顶" : "已取消置顶";
    }

    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.Mode == Services.ThemeMode.Dark ? Services.ThemeMode.Light : Services.ThemeMode.Dark;
        ThemeManager.Apply(next);
        App.Instance.Settings.Theme = next.ToString();
        FooterText.Text = next == Services.ThemeMode.Dark ? "已切换到深色模式" : "已切换到浅色模式";
    }

    private void OnFloatingClick(object sender, RoutedEventArgs e) => App.Instance.ToggleFloatingWindow();

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (!_fullScreen)
        {
            _stateBeforeFullScreen = WindowState;
            _boundsBeforeFullScreen = new Rect(Left, Top, Width, Height);
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;

            var work = SystemParameters.WorkArea;
            var screen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            var area = screen.Bounds;
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
            double scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1;

            RootBorder.BorderThickness = new Thickness(0);
            WindowState = WindowState.Normal;
            Left = area.Left * scaleX;
            Top = area.Top * scaleY;
            Width = area.Width * scaleX;
            Height = area.Height * scaleY;
            Topmost = Topmost;
            _fullScreen = true;
            FooterText.Text = "全屏模式：按 F11 或 Esc 退出";
        }
        else
        {
            RootBorder.BorderThickness = new Thickness(1);
            WindowState = _stateBeforeFullScreen;
            if (_stateBeforeFullScreen == WindowState.Normal)
            {
                Left = _boundsBeforeFullScreen.X;
                Top = _boundsBeforeFullScreen.Y;
                Width = _boundsBeforeFullScreen.Width;
                Height = _boundsBeforeFullScreen.Height;
            }
            _fullScreen = false;
            FooterText.Text = "已退出全屏";
        }
        UpdateToolbarState();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && App.Instance.Settings.MinimizeToTray)
        {
            Hide();
        }
        UpdateToolbarState();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyClosing && App.Instance.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _reallyClosing = true;
    }

    // ---------- navigation ----------

    private void OnModuleChanged(object sender, RoutedEventArgs e)
    {
        if (MoniterNav == null) return;
        // These handlers also fire while the XAML tree is still being built, before later fields
        // exist. Bail out early so a half-constructed window never swallows navigation.
        if (PageHost == null || LivePanel == null || ModeCard == null || NoderNav == null || CaptureNav == null || ModuleLabel == null)
        {
            return;
        }
        bool moniter = ModMoniter.IsChecked == true;
        bool noder = ModNoder.IsChecked == true;

        MoniterNav.Visibility = moniter ? Visibility.Visible : Visibility.Collapsed;
        NoderNav.Visibility = noder ? Visibility.Visible : Visibility.Collapsed;
        CaptureNav.Visibility = (!moniter && !noder) ? Visibility.Visible : Visibility.Collapsed;
        ModeCard.Visibility = moniter ? Visibility.Visible : Visibility.Collapsed;
        ModuleLabel.Text = moniter ? "NetMoniter · 流量监控" : noder ? "NetNoder · 服务可用性" : "NetCapture · 抓包分析";

        App.Instance.ShowModule(moniter ? "moniter" : noder ? "noder" : "capture");
        ShowPage(moniter ? "live" : noder ? "noder-check" : "capture-live");
    }

    internal void ShowPage(string tag)
    {
        LivePanel.Visibility = tag == "live" ? Visibility.Visible : Visibility.Collapsed;
        StatsPanel.Visibility = tag == "stats" ? Visibility.Visible : Visibility.Collapsed;
        ReportsPanel.Visibility = tag == "reports" ? Visibility.Visible : Visibility.Collapsed;
        AlertsPanel.Visibility = tag == "alerts" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        // Every sidebar entry owns its own page: nothing is shared between two navigation items.
        NoderPanel.Visibility = tag == "noder-check" ? Visibility.Visible : Visibility.Collapsed;
        NoderReportsPanel.Visibility = tag == "noder-reports" ? Visibility.Visible : Visibility.Collapsed;
        CapturePanel.Visibility = tag == "capture-live" ? Visibility.Visible : Visibility.Collapsed;
        CaptureHttpsPanel.Visibility = tag == "capture-https" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "about") EnsureAboutPage();
        if (App.Instance.AboutPage != null)
        {
            App.Instance.AboutPage.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        }

        switch (tag)
        {
            case "live":
                PageTitle.Text = "实时监控";
                PageSubtitle.Text = "按进程统计上传与下载流量";
                break;
            case "stats":
                PageTitle.Text = "流量统计";
                PageSubtitle.Text = "按日 / 月查看各进程用量排名";
                StatsPanel.RefreshAll();
                break;
            case "reports":
                PageTitle.Text = "报告导出";
                PageSubtitle.Text = "导出 CSV / HTML / JSON 统计报告";
                ReportsPanel.RefreshPreview();
                break;
            case "settings":
                PageTitle.Text = "设置";
                PageSubtitle.Text = "采集模式、外观、历史保留与启动选项";
                break;
            case "alerts":
                PageTitle.Text = "告警中心";
                PageSubtitle.Text = "阈值告警与 PCDN 风险提示";
                break;
            case "noder-check":
                PageTitle.Text = "可用性检测";
                PageSubtitle.Text = "从本机观测节点验证白名单站点的可达性";
                break;
            case "noder-reports":
                PageTitle.Text = "观测记录";
                PageSubtitle.Text = "历次检测结果与贡献状态";
                break;
            case "capture-live":
                PageTitle.Text = "抓包会话";
                PageSubtitle.Text = "按进程查看网络会话（不含载荷解密）";
                break;
            case "capture-https":
                PageTitle.Text = "HTTPS 解密";
                PageSubtitle.Text = "本地代理与证书配置（需谨慎使用）";
                break;
            case "about":
                PageTitle.Text = "关于";
                PageSubtitle.Text = "版本、依赖、项目地址与贡献说明";
                break;
        }
        Anim.FadeIn(PageHost);
    }

    /// <summary>Collapses the sidebar to an icon-only rail and hides the mode card.</summary>
    private void ApplySidebarState(bool collapsed)
    {
        SidebarColumn.Width = new GridLength(collapsed ? 64 : 212);
        CollapseButton.Content = collapsed ? "▶" : "◀ 收起侧栏";
        CollapseButton.ToolTip = collapsed ? "展开侧栏 (Ctrl+B)" : "收起侧栏 (Ctrl+B)";
        ModuleLabel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ModeCard.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

        foreach (var button in new[] { NavLive, NavStats, NavReports, NavAlerts, NavSettings, NavAbout,
                     NavNoderCheck, NavNoderReports, NavCaptureLive, NavCaptureHttps })
        {
            button.Padding = collapsed ? new Thickness(11, 9, 11, 9) : new Thickness(14, 9, 14, 9);
            button.Margin = collapsed ? new Thickness(8, 2, 8, 2) : new Thickness(10, 2, 10, 2);
            if (button.Content is StackPanel panel)
            {
                // Keep only the glyph when collapsed, so the rail stays readable.
                for (int i = 1; i < panel.Children.Count; i++)
                {
                    if (panel.Children[i] is UIElement label) label.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        bool collapsed = !App.Instance.Settings.SidebarCollapsed;
        App.Instance.Settings.SidebarCollapsed = collapsed;
        ApplySidebarState(collapsed);
    }

    /// <summary>Opens Settings and scrolls to the certificate block.</summary>
    internal void ShowSettingsCertificates()
    {
        ShowPage("settings");
    }

    internal void ShowAboutPage()
    {
        if (NavAbout != null) NavAbout.IsChecked = true;
    }

    /// <summary>Creates the About page on first display and adds it to the page host.</summary>
    internal void EnsureAboutPage()
    {
        if (App.Instance.AboutPage != null) return;
        var page = App.Instance.CreateAboutPage();
        PageHost.Children.Add(page);
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (LivePanel == null) return;
        // Drive the page from the clicked radio's Tag so a new entry never falls through to Settings.
        var tag = (sender as System.Windows.Controls.RadioButton)?.Tag?.ToString();
        if (string.IsNullOrEmpty(tag))
        {
            tag = (NavLive.IsChecked == true ? "live"
                : NavStats.IsChecked == true ? "stats"
                : NavReports.IsChecked == true ? "reports"
                : NavAlerts.IsChecked == true ? "alerts"
                : NavNoderCheck.IsChecked == true ? "noder-check"
                : NavNoderReports.IsChecked == true ? "noder-reports"
                : NavCaptureLive.IsChecked == true ? "capture-live"
                : NavCaptureHttps.IsChecked == true ? "capture-https"
                : NavAbout.IsChecked == true ? "about"
                : "settings");
        }
        ShowPage(tag);
    }

    private void OnAboutClick(object sender, RoutedEventArgs e) => App.Instance.ShowAbout();
}
