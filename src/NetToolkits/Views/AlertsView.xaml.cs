using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetToolkits.Services;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

/// <summary>Row view model so the grid can show theme-aware badges without converters.</summary>
public sealed class AlertRow
{
    public required AlertRecord Source { get; init; }
    public string TimeText => Source.Time.ToString("MM-dd HH:mm:ss");
    public string SeverityText => Source.SeverityText;
    public string KindText => Source.KindText;
    public string ProcessName => Source.ProcessName;
    public string Title => Source.Title;
    public string Detail => Source.Detail;

    public Brush SeverityBackground => (Brush)Application.Current.FindResource(Source.Severity switch
    {
        AlertSeverity.High => "PillDangerBrush",
        AlertSeverity.Warning => "PillWarnBrush",
        _ => "PillInfoBrush",
    });

    public Brush SeverityForeground => (Brush)Application.Current.FindResource(Source.Severity switch
    {
        AlertSeverity.High => "DangerBrush",
        AlertSeverity.Warning => "AccentBrush",
        _ => "RxBrush",
    });
}

/// <summary>Threshold + PCDN alert configuration and history.</summary>
public partial class AlertsView : UserControl
{
    private bool _loading;
    private SettingsStore? _settings;

    public AlertsView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshList();
        App.Instance.Alerts.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshList);
    }

    public void Attach(SettingsStore settings)
    {
        _settings = settings;
        _loading = true;
        EnableBox.IsChecked = settings.AlertEnabled;
        TargetCombo.Text = settings.AlertTarget == "*" ? "全部进程" : settings.AlertTarget;
        DownloadBox.Text = settings.AlertDownloadKbps.ToString("0", CultureInfo.InvariantCulture);
        UploadBox.Text = settings.AlertUploadKbps.ToString("0", CultureInfo.InvariantCulture);
        SelectComboByTag(WindowCombo, settings.AlertWindowMinutes);
        SustainBox.Text = settings.AlertSustainSeconds.ToString(CultureInfo.InvariantCulture);
        CooldownBox.Text = settings.AlertCooldownMinutes.ToString(CultureInfo.InvariantCulture);
        NotifyBox.IsChecked = settings.AlertNotify;
        SoundBox.IsChecked = settings.AlertSound;
        PcdnBox.IsChecked = settings.PcdnEnabled;
        PcdnUploadBox.Text = settings.PcdnUploadKbps.ToString("0", CultureInfo.InvariantCulture);
        PcdnWindowBox.Text = settings.PcdnWindowMinutes.ToString(CultureInfo.InvariantCulture);
        PcdnRatioBox.Text = settings.PcdnRatio.ToString("0.#", CultureInfo.InvariantCulture);
        NightBox.IsChecked = settings.PcdnNightRule;
        _loading = false;
        RefreshList();
    }

    private static void SelectComboByTag(ComboBox combo, int value)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == value.ToString(CultureInfo.InvariantCulture))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static int ComboTag(ComboBox combo, int fallback)
    {
        if (combo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int value)) return value;
        return fallback;
    }

    private static double ParseDouble(TextBox box, double fallback) =>
        double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= 0
            ? value
            : fallback;

    private static int ParseInt(TextBox box, int fallback) =>
        int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 0
            ? value
            : fallback;

    private void OnConfigChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _settings == null) return;
        var alert = App.Instance.AlertOptions;
        alert.Enabled = EnableBox.IsChecked == true;
        var target = TargetCombo.Text?.Trim() ?? "*";
        alert.Target = string.IsNullOrEmpty(target) || target == "全部进程" ? "*" : target;
        alert.DownloadLimitKbps = ParseDouble(DownloadBox, 10240);
        alert.UploadLimitKbps = ParseDouble(UploadBox, 5120);
        alert.WindowMinutes = ComboTag(WindowCombo, 5);
        alert.SustainSeconds = ParseInt(SustainBox, 30);
        alert.CooldownMinutes = ParseInt(CooldownBox, 10);
        alert.Notify = NotifyBox.IsChecked == true;
        alert.SoundEnabled = SoundBox.IsChecked == true;
        alert.PcdnEnabled = PcdnBox.IsChecked == true;
        alert.PcdnUploadKbps = ParseDouble(PcdnUploadBox, 2048);
        alert.PcdnWindowMinutes = ParseInt(PcdnWindowBox, 10);
        alert.PcdnRatio = ParseDouble(PcdnRatioBox, 5) is var ratio && ratio > 0 ? ratio : 5;
        alert.NightRuleEnabled = NightBox.IsChecked == true;
        alert.Ignored = new HashSet<string>(_settings.AlertIgnored, StringComparer.OrdinalIgnoreCase);

        _settings.AlertEnabled = alert.Enabled;
        _settings.AlertTarget = alert.Target;
        _settings.AlertDownloadKbps = alert.DownloadLimitKbps;
        _settings.AlertUploadKbps = alert.UploadLimitKbps;
        _settings.AlertWindowMinutes = alert.WindowMinutes;
        _settings.AlertSustainSeconds = alert.SustainSeconds;
        _settings.AlertCooldownMinutes = alert.CooldownMinutes;
        _settings.AlertNotify = alert.Notify;
        _settings.AlertSound = alert.SoundEnabled;
        _settings.PcdnEnabled = alert.PcdnEnabled;
        _settings.PcdnUploadKbps = alert.PcdnUploadKbps;
        _settings.PcdnWindowMinutes = alert.PcdnWindowMinutes;
        _settings.PcdnRatio = alert.PcdnRatio;
        _settings.PcdnNightRule = alert.NightRuleEnabled;
    }

    private void OnConfigChanged(object sender, SelectionChangedEventArgs e) => OnConfigChanged(sender, (RoutedEventArgs)e);
    private void OnConfigChanged(object sender, TextChangedEventArgs e) => OnConfigChanged(sender, (RoutedEventArgs)e);

    private void RefreshList()
    {
        var alerts = App.Instance.Alerts;
        AlertGrid.ItemsSource = alerts.Alerts.Select(a => new AlertRow { Source = a }).ToList();
        CountText.Text = $"{alerts.Alerts.Count} 条";
        CountPill.Background = (Brush)FindResource(alerts.UnreadCount > 0 ? "PillDangerBrush" : "PillInfoBrush");
        CountText.Foreground = (Brush)FindResource(alerts.UnreadCount > 0 ? "DangerBrush" : "RxBrush");
    }

    private void OnMarkRead(object sender, RoutedEventArgs e) => App.Instance.Alerts.MarkAllRead();

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定清空所有告警记录？此操作不可恢复。", "NetToolkits",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        App.Instance.Alerts.Clear();
        RefreshList();
    }

    private void OnIgnoreProcess(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AlertRow row }) return;
        var ignored = _settings?.AlertIgnored ?? new List<string>();
        if (!ignored.Contains(row.ProcessName, StringComparer.OrdinalIgnoreCase))
        {
            ignored.Add(row.ProcessName);
        }
        if (_settings != null) _settings.AlertIgnored = ignored;
        App.Instance.AlertOptions.Ignored = new HashSet<string>(ignored, StringComparer.OrdinalIgnoreCase);
        App.Instance.Alerts.Clear();
        RefreshList();
    }
}
