using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using NetToolkits.Modules.NetMoniter.Native;
using NetToolkits.Modules.NetMoniter.Services;
using UserControl = System.Windows.Controls.UserControl;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;

using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialogWin = Microsoft.Win32.SaveFileDialog;
namespace NetToolkits.Modules.NetMoniter.Views;

public partial class SettingsView : UserControl
{
    private SettingsStore? _settings;
    private bool _syncing;

    public SettingsView() => InitializeComponent();

    public event Action<CollectionMode>? OnRestartRequested;

    public SettingsStore? Settings
    {
        get => _settings;
        set
        {
            _settings = value;
            if (value == null) return;
            _syncing = true;
            StartElevatedBox.IsChecked = value.StartElevated;
            TrayBox.IsChecked = value.MinimizeToTray;
            AutoStartBox.IsChecked = value.AutoStart;
            DebugModeBox.IsChecked = value.DebugMode;
            CertPromptBox.IsChecked = value.CertPromptEnabled;
            CapturePortBox.Text = value.CaptureProxyPort.ToString();
            AutoRecordBox.IsChecked = value.CaptureAutoRecord;
            TrafficScopeBox.IsChecked = value.TrafficOnlyDefaultAdapter;
            ShowIdleBox.IsChecked = value.ShowIdleProcesses;
            FloatingDownBox.IsChecked = value.FloatingShowDown;
            FloatingUpBox.IsChecked = value.FloatingShowUp;
            FloatingTodayBox.IsChecked = value.FloatingShowToday;
            FloatingAlertsBox.IsChecked = value.FloatingShowAlerts;
            FloatingTopBox.IsChecked = value.FloatingShowTopProcess;
            FloatingTopmostBox.IsChecked = value.FloatingTopmost;
            AnimationsBox.IsChecked = value.EnableAnimations;
            var mode = NetToolkits.Services.ThemeManager.Mode;
            ThemeDark.IsChecked = mode == NetToolkits.Services.ThemeMode.Dark;
            ThemeLight.IsChecked = mode == NetToolkits.Services.ThemeMode.Light;
            ThemeSystem.IsChecked = mode == NetToolkits.Services.ThemeMode.System;
            foreach (ComboBoxItem item in RetentionCombo.Items)
            {
                if (item.Tag?.ToString() == value.RetentionDays.ToString())
                {
                    RetentionCombo.SelectedItem = item;
                    break;
                }
            }
            RefreshTokenState();
            RefreshCertState();
            RefreshAdapterDiagnostics();
            RefreshInstallInfo();
            RefreshWfpStatus();
            DataPathText.Text = "数据目录：" + value.Root + "\n数据库文件：" + value.DatabasePath + "\n当前权限：" + (Elevation.IsAdministrator() ? "管理员" : "普通用户");
            _syncing = false;
            SyncModeRadios();
        }
    }

    private void SyncModeRadios()
    {
        _syncing = true;
        bool admin = Elevation.IsAdministrator();
        bool enhanced = App.Instance.Traffic.Mode == CollectionMode.Enhanced;
        ModeEnhancedMark.Visibility = enhanced ? Visibility.Visible : Visibility.Collapsed;
        ModeStandardMark.Visibility = enhanced ? Visibility.Collapsed : Visibility.Visible;
        ModeStatus.Text = enhanced
            ? "当前状态：增强模式运行中 · " + App.Instance.Traffic.EtwState
            : (admin
                ? "当前状态：标准模式（已具备管理员权限，可直接启用 ETW）"
                : "当前状态：标准模式（未以管理员身份运行，增强模式会提示 UAC）");
        _syncing = false;
    }

    private void OnThemeChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        var tag = (sender as RadioButton)?.Tag?.ToString() ?? "Dark";
        var mode = tag switch
        {
            "Light" => NetToolkits.Services.ThemeMode.Light,
            "System" => NetToolkits.Services.ThemeMode.System,
            _ => NetToolkits.Services.ThemeMode.Dark,
        };
        NetToolkits.Services.ThemeManager.Apply(mode);
        _settings.Theme = tag;
    }

    private void OnAnimationsChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        bool enabled = AnimationsBox.IsChecked == true;
        NetToolkits.Controls.Anim.Enabled = enabled;
        _settings.EnableAnimations = enabled;
    }

    private void OnShowEula(object sender, RoutedEventArgs e) => App.Instance.ShowLicence();

    private void OnShowAbout(object sender, RoutedEventArgs e) => App.Instance.ShowAbout();
    private void OnSwitchEnhanced(object sender, RoutedEventArgs e) => RequestMode(CollectionMode.Enhanced);

    private void OnSwitchStandard(object sender, RoutedEventArgs e) => RequestMode(CollectionMode.Standard);

    private void RequestMode(CollectionMode mode)
    {
        if (mode == CollectionMode.Enhanced && !Elevation.IsAdministrator())
        {
            var result = MessageBox.Show(Window.GetWindow(this),
                "增强模式需要管理员权限（内核网络 ETW）。\n\n是否以管理员身份重新启动 NetToolkits？",
                "NetToolkits", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result == MessageBoxResult.Yes)
            {
                OnRestartRequested?.Invoke(mode);
            }
            else
            {
                SyncModeRadios();
            }
            return;
        }
        OnRestartRequested?.Invoke(mode);
        SyncModeRadios();
        // Explain a failed switch instead of silently staying on the previous mode.
        var traffic = App.Instance.Traffic;
        if (mode == CollectionMode.Enhanced && traffic.Mode != CollectionMode.Enhanced)
        {
            MessageBox.Show(Window.GetWindow(this),
                "无法启用增强模式：" + (traffic.LastError ?? traffic.EtwState) +
                "\n\n可尝试：点击左下角「以管理员身份重启」，或检查安全软件是否拦截了 ETW 内核网络会话。",
                "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnStartElevated(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.StartElevated = StartElevatedBox.IsChecked == true;
    }

    private void OnTrayChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.MinimizeToTray = TrayBox.IsChecked == true;
    }

    private void OnAutoStart(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.AutoStart = AutoStartBox.IsChecked == true;
    }

    // ---------------- certificate authority (HTTPS decryption) ----------------

    /// <summary>One immutable read of the local CA so the UI never blocks on the certificate store.</summary>
    private sealed record CertSnapshot(bool Ok, bool Installed, string CommonName, string Thumbprint,
        DateTime NotBefore, DateTime NotAfter, string CerPath, string Error);

    private bool _certBusy;

    private async void RefreshCertState() => await RefreshCertStateAsync();

    /// <summary>
    /// Creates the CA on first use and reports whether it already sits in the current user's trusted
    /// root. Everything that can block (key container, certutil, store I/O) runs off the UI thread.
    /// </summary>
    private async Task<CertSnapshot> RefreshCertStateAsync()
    {
        var ca = App.Instance.CertificateAuthority;
        _certBusy = true;
        CertInstallButton.IsEnabled = false;
        CertRemoveButton.IsEnabled = false;
        CertStatePill.Background = Brush("PillWarnBrush");
        CertStateTitle.Foreground = Brush("MutedBrush");
        CertStateTitle.Text = "正在检测证书状态…";
        CertStatus.Text = "首次使用时会自动生成根证书，无需手动创建";

        var snapshot = await Task.Run(() =>
        {
            try
            {
                var root = ca.EnsureCreated();
                bool installed = ca.IsInstalledTrusted();
                return new CertSnapshot(true, installed, ca.CommonName, root.Thumbprint,
                    root.NotBefore, root.NotAfter, ca.CertificatePath, string.Empty);
            }
            catch (Exception ex)
            {
                return new CertSnapshot(false, false, string.Empty, string.Empty,
                    DateTime.MinValue, DateTime.MinValue, string.Empty, ex.Message);
            }
        });

        _certBusy = false;
        if (snapshot.Ok && snapshot.Installed)
        {
            CertStatePill.Background = Brush("PillOkBrush");
            CertStateTitle.Foreground = Brush("TxBrush");
            CertStateTitle.Text = "证书已安装 · HTTPS 可以被解密";
            CertStatus.Text =
                $"名称：{snapshot.CommonName}\n有效期：{snapshot.NotBefore:yyyy-MM-dd} ~ {snapshot.NotAfter:yyyy-MM-dd}\n" +
                $"指纹：{snapshot.Thumbprint}\n证书文件：{snapshot.CerPath}（只含公钥）";
            CertInstallButton.Visibility = Visibility.Collapsed;
            CertRemoveButton.Visibility = Visibility.Visible;
            CertRemoveButton.IsEnabled = true;
        }
        else if (snapshot.Ok)
        {
            CertStatePill.Background = Brush("PillWarnBrush");
            CertStateTitle.Foreground = Brush("DangerBrush");
            CertStateTitle.Text = "证书未安装 · 现在还不能解密 HTTPS";
            CertStatus.Text =
                $"点「一键安装证书」写入当前用户的受信任根，无需管理员权限。\n名称：{snapshot.CommonName}　" +
                $"有效期至：{snapshot.NotAfter:yyyy-MM-dd}\n证书文件：{snapshot.CerPath}";
            CertInstallButton.Visibility = Visibility.Visible;
            CertInstallButton.IsEnabled = !_certBusy;
            CertRemoveButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            CertStatePill.Background = Brush("PillDangerBrush");
            CertStateTitle.Foreground = Brush("DangerBrush");
            CertStateTitle.Text = "证书状态异常";
            CertStatus.Text = "读取本地根证书失败：" + snapshot.Error +
                              "\n可点「重置证书」重新生成；若仍失败，请用「打开证书文件夹」手动导入 .cer。";
            CertInstallButton.Visibility = Visibility.Visible;
            CertInstallButton.IsEnabled = true;
            CertRemoveButton.Visibility = Visibility.Collapsed;
        }
        return snapshot;
    }

    /// <summary>Looks a themed brush up defensively: a missing key must not crash the settings page.</summary>
    private System.Windows.Media.Brush Brush(string key) =>
        TryFindResource(key) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;

    private async void OnInstallCertificate(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "安装后本机「当前用户的受信任根证书」会包含 NetToolkits 的本地 CA，任何能读取其私钥的程序理论上都可解密本机 HTTPS。\n\n" +
                "建议只在自有设备上临时使用，分析完点「卸下证书」即可完全撤销。\n\n确定现在安装吗？",
                "一键安装根证书", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (_certBusy) return;

        _certBusy = true;
        CertInstallButton.IsEnabled = false;
        CertStateTitle.Text = "正在安装证书…";
        CertStatus.Text = "调用 certutil 写入当前用户的受信任根，通常一秒内完成，不会弹出 UAC。";
        try
        {
            var result = await Task.Run(() => App.Instance.CertificateAuthority.InstallTrusted());
            await RefreshCertStateAsync();
            CertStatus.Text += result.Success
                ? $"\n\n安装成功（{result.Method}）：{result.Detail}"
                : $"\n\n安装失败（{result.Method}）：{result.Detail}";
            if (!result.Success)
            {
                MessageBox.Show("自动安装没有完成：\n" + result.Detail +
                                "\n\n可点「打开证书文件夹」，双击 .cer 后选择「受信任的根证书颁发机构」手动导入。",
                    "安装证书失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            CertStateTitle.Text = "安装失败";
            CertStatus.Text = "安装证书时出错：" + ex.Message;
        }
        finally
        {
            _certBusy = false;
            CertInstallButton.IsEnabled = CertInstallButton.Visibility == Visibility.Visible;
        }
    }

    private async void OnRemoveCertificate(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定把 NetToolkits 的根证书从「当前用户的受信任根」中移除吗？\n\n移除后经本地代理的 HTTPS 会重新出现证书告警。",
                "卸下根证书", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_certBusy) return;

        _certBusy = true;
        CertRemoveButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => App.Instance.CertificateAuthority.RemoveTrusted());
            await RefreshCertStateAsync();
            CertStatus.Text += result.Success
                ? $"\n\n已卸下（{result.Method}）：{result.Detail}"
                : $"\n\n卸下未完成（{result.Method}）：{result.Detail}";
        }
        catch (Exception ex)
        {
            CertStatus.Text = "卸下证书时出错：" + ex.Message;
        }
        finally
        {
            _certBusy = false;
            CertRemoveButton.IsEnabled = CertRemoveButton.Visibility == Visibility.Visible;
        }
    }

    private async void OnResetCertificate(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("重置会丢弃当前根证书并重新生成一张新的：已安装的旧证书需要卸下并重新安装，旧证书签发的域名证书也会全部失效。\n\n仅在证书损坏或怀疑私钥泄露时使用。继续吗？",
                "重置根证书", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (_certBusy) return;

        _certBusy = true;
        try
        {
            await Task.Run(() => App.Instance.CertificateAuthority.Reset());
            await RefreshCertStateAsync();
            CertStatus.Text += "\n\n已生成新的根证书，请重新点「一键安装证书」。";
        }
        catch (Exception ex)
        {
            CertStatus.Text = "重置证书失败：" + ex.Message;
        }
        finally
        {
            _certBusy = false;
        }
    }

    private void OnCertPromptChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.CertPromptEnabled = CertPromptBox.IsChecked == true;
    }

    // ---------------- NetCapture port & recording ----------------

    private void OnCapturePortChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        if (int.TryParse(CapturePortBox.Text, out int port) && port >= 1025 && port <= 65535)
        {
            _settings.CaptureProxyPort = port;
            CapturePortHint.Text = "已保存：" + port + "，下次启动代理时生效";
        }
        else
        {
            CapturePortHint.Text = "端口需在 1025–65535 之间，当前输入未被保存";
        }
    }

    private void OnAutoRecordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.CaptureAutoRecord = AutoRecordBox.IsChecked == true;
    }

    private void OnOpenRecordFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = NetToolkits.Services.NetCapture.CaptureStore.SessionsDirectory(App.Instance.Settings.Root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开记录目录失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------- traffic accounting scope ----------------

    // ---------------- tray mini window ----------------

    private void OnFloatingContentChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.FloatingShowDown = FloatingDownBox.IsChecked == true;
        _settings.FloatingShowUp = FloatingUpBox.IsChecked == true;
        _settings.FloatingShowToday = FloatingTodayBox.IsChecked == true;
        _settings.FloatingShowAlerts = FloatingAlertsBox.IsChecked == true;
        _settings.FloatingShowTopProcess = FloatingTopBox.IsChecked == true;
        _settings.FloatingTopmost = FloatingTopmostBox.IsChecked == true;
        App.Instance.Floating?.ApplySettings();
    }

    private void OnPreviewFloating(object sender, RoutedEventArgs e) => App.Instance.ToggleFloatingWindow(forceShow: true);

    // ---------------- install / uninstall ----------------

    private const string AppUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NetToolkits";

    private void RefreshInstallInfo()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AppUninstallKey, false);
            string? location = key?.GetValue("InstallLocation") as string;
            string? version = key?.GetValue("DisplayVersion") as string;
            if (key == null || string.IsNullOrWhiteSpace(location))
            {
                InstallInfoText.Text = "当前不是通过安装包安装的（便携版），没有卸载项；直接删除程序目录即可。";
                return;
            }
            InstallInfoText.Text = $"已安装：{location}\n版本：{(string.IsNullOrWhiteSpace(version) ? "未知" : version)}";
        }
        catch (Exception ex)
        {
            InstallInfoText.Text = "读取安装信息失败：" + ex.Message;
        }
    }

    private void OnOpenInstallFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AppUninstallKey, false);
            string? location = key?.GetValue("InstallLocation") as string;
            if (string.IsNullOrWhiteSpace(location) || !System.IO.Directory.Exists(location))
                location = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "NetToolkits");
            if (System.IO.Directory.Exists(location))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(location) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开安装目录失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        string? uninstall;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AppUninstallKey, false);
            uninstall = key?.GetValue("UninstallString") as string;
        }
        catch (Exception ex)
        {
            MessageBox.Show("读取卸载信息失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(uninstall))
        {
            MessageBox.Show("没有找到卸载项（可能是便携版）。直接删除程序目录即可。", "NetToolkits",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show("将卸载 NetToolkits 并关闭当前程序。\n\n流量历史（%LOCALAPPDATA%\\NetToolkits）会保留。是否继续？",
                "卸载 NetToolkits", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + uninstall)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动卸载程序失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnTrafficScopeChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.TrafficOnlyDefaultAdapter = TrafficScopeBox.IsChecked == true;
        NetToolkits.Modules.NetMoniter.Services.TrafficService.ApplyAdapterScope();
        RefreshAdapterDiagnostics();
    }

    private void OnShowIdleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.ShowIdleProcesses = ShowIdleBox.IsChecked == true;
    }

    private void OnRefreshAdapters(object sender, RoutedEventArgs e) => RefreshAdapterDiagnostics();

    /// <summary>Reports whether WFP is reachable and why it is (not) used for byte counting.</summary>
    private void RefreshWfpStatus()
    {
        try
        {
            var result = NetToolkits.Modules.NetMoniter.Native.WfpProbe.Probe();
            WfpStatus.Text = "流量来源：" + (result.Available ? "ETW + WFP 诊断" : "内核网络 ETW") +
                             "　·　" + result.Message;
        }
        catch (Exception ex)
        {
            WfpStatus.Text = "WFP 探测失败：" + ex.Message;
        }
    }

    /// <summary>Shows exactly which NICs are summed, so an inflated rate can be traced to one adapter.</summary>
    private void RefreshAdapterDiagnostics()
    {
        try
        {
            NetToolkits.Modules.NetMoniter.Services.TrafficService.ApplyAdapterScope();
            AdapterDiag.Text = NetToolkits.Modules.NetMoniter.Native.IpHelper.DescribeAdapters();
        }
        catch (Exception ex)
        {
            AdapterDiag.Text = "读取网卡读数失败：" + ex.Message;
        }
    }

    private void OnOpenCertificateFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            ca.EnsureCreated();
            string? dir = System.IO.Path.GetDirectoryName(ca.CertificatePath);
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
                CertStatus.Text = "证书文件夹：" + dir;
            }
        }
        catch (Exception ex)
        {
            CertStatus.Text = "打开失败：" + ex.Message;
        }
    }
    private void OnDebugModeChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        _settings.DebugMode = DebugModeBox.IsChecked == true;
        App.Instance.Traffic.ClearDebugRows();
    }

    private void OnRetentionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _settings == null) return;
        if (RetentionCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int days))
        {
            _settings.RetentionDays = days;
        }
    }

    private void OnPurgeClick(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        int removed = App.Instance.Store.PurgeOlderThan(DateTime.Now.AddDays(-_settings.RetentionDays));
        MessageBox.Show($"已清理 {removed} 条过期会话记录（保留最近 {_settings.RetentionDays} 天）。", "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Information);
        App.Instance.Bridge.RefreshTotals();
    }

    // ---------------- GitHub account ----------------

    private global::NetToolkits.Services.ReportSubmitter? _submitter;

    private void RefreshTokenState()
    {
        try
        {
            _submitter ??= new global::NetToolkits.Services.ReportSubmitter(App.Instance.Settings.Root);
            bool has = _submitter.HasToken;
            TokenStatus.Text = has ? "已登录：令牌已加密保存在本机，可随时移除" : "未登录";
            
        }
        catch
        {
            TokenStatus.Text = "令牌状态未知";
        }
    }

    private void OnGitHubLogin(object sender, RoutedEventArgs e)
    {
        var dialog = new global::NetToolkits.Views.GitHubTokenDialog { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
        RefreshTokenState();
    }

    private void OnGitHubLogout(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("移除后，实名上报与 NetNoder 贡献将无法提交。确定移除本机保存的令牌？",
                "GitHub 账号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _submitter?.SignOut();
        RefreshTokenState();
    }
    private void OnOpenData(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        StatsView.OpenFile(_settings.Root);
    }

    private void OnClearData(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(Window.GetWindow(this), "确定要清空所有历史流量数据吗？此操作不可撤销。", "NetToolkits",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;
        App.Instance.Store.ClearAll();
        App.Instance.Traffic.ResetSession();
        App.Instance.Bridge.RefreshTotals();
        MessageBox.Show("历史数据已清空。", "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
