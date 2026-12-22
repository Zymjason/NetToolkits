using System;
using System.Linq;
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

    private void RefreshCertState()
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            if (!ca.Exists)
            {
                CertStatus.Text = "尚未生成根证书";
                return;
            }
            CertStatus.Text = ca.IsInstalledTrusted()
                ? $"根证书已安装（有效期至 {ca.NotAfter:yyyy-MM-dd}），用完请卸下"
                : "根证书已生成，尚未安装到受信任根";
        }
        catch
        {
            CertStatus.Text = "证书状态未知";
        }
    }

    private void OnCreateCertificate(object sender, RoutedEventArgs e)
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            ca.EnsureCreated();
            RefreshCertState();
            CertStatus.Text += " · 文件：" + ca.CertificatePath;
        }
        catch (Exception ex)
        {
            CertStatus.Text = "生成失败：" + ex.Message;
        }
    }

    private void OnInstallCertificate(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "安装后本机受信任的根证书会包含 NetToolkits 的本地 CA，任何持有其私钥的程序理论上都能解密本机 HTTPS。\n\n确定要安装吗？",
                "安装根证书", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        try
        {
            bool ok = App.Instance.CertificateAuthority.InstallTrusted();
            RefreshCertState();
            CertStatus.Text = ok ? "已加入当前用户的受信任根证书" : "安装未完成，可点「打开证书文件夹」后手动导入";
        }
        catch (Exception ex)
        {
            CertStatus.Text = "安装失败：" + ex.Message;
        }
    }

    private void OnRemoveCertificate(object sender, RoutedEventArgs e)
    {
        bool ok = App.Instance.CertificateAuthority.RemoveTrusted();
        RefreshCertState();
        CertStatus.Text = ok ? "已从受信任根证书中移除" : "移除未完成，可在 certmgr.msc 中手动删除";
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
