using System;
using System.Windows;
using System.Windows.Input;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Modules.NetMoniter.Views;

/// <summary>Always-on-top mini readout: live rates, today's total and the unread alert count.</summary>
public partial class FloatingWindow : Window
{
    public FloatingWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += (_, e) => { if (!App.Instance.IsShuttingDown) { e.Cancel = true; Hide(); App.Instance.Settings.FloatingWindow = false; } };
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
        UpdateAlerts(App.Instance.UnreadAlerts, App.Instance.RiskyAlerts);
    }

    private void OnSample(object? sender, SampleSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            DownText.Text = ByteFormat.Speed(snapshot.TotalRx);
            UpText.Text = ByteFormat.Speed(snapshot.TotalTx);
            TodayText.Text = "今日 " + ByteFormat.Format(App.Instance.TodayTotal());
        });
    }

    public void UpdateAlerts(int unread, int risky)
    {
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
