using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Modules.NetMoniter.Views;

/// <summary>
/// Always-on-top mini readout opened by clicking the tray icon. Which parts it shows is user
/// configurable (rates / today / alert count / busiest process / always-on-top) in Settings.
/// </summary>
public partial class FloatingWindow : Window
{
    private SampleSnapshot? _lastSample;

    public FloatingWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += (_, e) =>
        {
            if (!App.Instance.IsShuttingDown)
            {
                e.Cancel = true;
                Hide();
                App.Instance.Settings.FloatingWindow = false;
            }
        };
        MouseDoubleClick += (_, _) => App.Instance.Bridge.ShowMainWindow();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var settings = App.Instance.Settings;
        if (settings.FloatingLeft >= 0 && settings.FloatingTop >= 0 &&
            settings.FloatingLeft < SystemParameters.VirtualScreenWidth &&
            settings.FloatingTop < SystemParameters.VirtualScreenHeight)
        {
            Left = settings.FloatingLeft;
            Top = settings.FloatingTop;
        }
        else
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 32;
            Top = area.Top + 80;
        }
        App.Instance.Traffic.Sample += OnSample;
        ApplySettings();
        UpdateAlerts(App.Instance.UnreadAlerts, App.Instance.RiskyAlerts);
    }

    /// <summary>Re-applies the content switches; called on show and whenever Settings changes.</summary>
    public void ApplySettings()
    {
        var settings = App.Instance.Settings;

        DownBlock.Visibility = settings.FloatingShowDown ? Visibility.Visible : Visibility.Collapsed;
        UpBlock.Visibility = settings.FloatingShowUp ? Visibility.Visible : Visibility.Collapsed;
        RateRow.Visibility = settings.FloatingShowDown || settings.FloatingShowUp
            ? Visibility.Visible
            : Visibility.Collapsed;
        RateRow.Margin = settings.FloatingShowDown && settings.FloatingShowUp
            ? new Thickness(0, 2, 0, 2)
            : new Thickness(0);

        TopProcessText.Visibility = settings.FloatingShowTopProcess ? Visibility.Visible : Visibility.Collapsed;
        TodayText.Visibility = settings.FloatingShowToday ? Visibility.Visible : Visibility.Collapsed;
        AlertBadge.Visibility = settings.FloatingShowAlerts && App.Instance.UnreadAlerts > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        Topmost = settings.FloatingTopmost;

        // Never render an empty shell: if every optional line is off, fall back to the two rates.
        if (!settings.FloatingShowDown && !settings.FloatingShowUp && !settings.FloatingShowToday &&
            !settings.FloatingShowTopProcess)
        {
            DownBlock.Visibility = Visibility.Visible;
            UpBlock.Visibility = Visibility.Visible;
            RateRow.Visibility = Visibility.Visible;
        }

        RefreshValues();
    }

    private void OnSample(object? sender, SampleSnapshot snapshot)
    {
        _lastSample = snapshot;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            DownText.Text = ByteFormat.Speed(snapshot.TotalRx);
            UpText.Text = ByteFormat.Speed(snapshot.TotalTx);
            if (TodayText.Visibility == Visibility.Visible)
                TodayText.Text = "今日 " + ByteFormat.Format(App.Instance.TodayTotal());
            UpdateTopProcess(snapshot);
        }));
    }

    private void RefreshValues()
    {
        if (_lastSample == null) return;
        DownText.Text = ByteFormat.Speed(_lastSample.TotalRx);
        UpText.Text = ByteFormat.Speed(_lastSample.TotalTx);
        UpdateTopProcess(_lastSample);
        if (TodayText.Visibility == Visibility.Visible)
            TodayText.Text = "今日 " + ByteFormat.Format(App.Instance.TodayTotal());
    }

    private void UpdateTopProcess(SampleSnapshot snapshot)
    {
        if (TopProcessText.Visibility != Visibility.Visible) return;
        var busiest = snapshot.Processes
            .OrderByDescending(p => p.RxRate + p.TxRate)
            .FirstOrDefault(p => p.RxRate + p.TxRate > 0);
        TopProcessText.Text = busiest == null
            ? "最忙：—"
            : $"最忙：{busiest.Name} · {ByteFormat.Speed(busiest.RxRate + busiest.TxRate)}";
    }

    public void UpdateAlerts(int unread, int risky)
    {
        if (!App.Instance.Settings.FloatingShowAlerts)
        {
            AlertBadge.Visibility = Visibility.Collapsed;
            return;
        }
        AlertBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertText.Text = unread > 99 ? "99+" : unread.ToString();
        AlertBadge.Background = (System.Windows.Media.Brush)FindResource(risky > 0 ? "PillDangerBrush" : "PillWarnBrush");
        AlertText.Foreground = (System.Windows.Media.Brush)FindResource(risky > 0 ? "DangerBrush" : "AccentBrush");
    }

    private void OnShellMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        App.Instance.Settings.FloatingWindow = false;
        Hide();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (IsLoaded && Visibility == Visibility.Visible)
        {
            App.Instance.Settings.FloatingLeft = Left;
            App.Instance.Settings.FloatingTop = Top;
        }
    }
}
