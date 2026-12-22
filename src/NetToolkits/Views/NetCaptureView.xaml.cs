using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NetToolkits.Services.NetCapture;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

/// <summary>NetCapture sessions page: connection metadata only. Unpacking lives on the HTTPS page.</summary>
public partial class NetCaptureView : UserControl
{
    private readonly ObservableCollection<CaptureSession> _sessions = new();

    /// <summary>Decoded HTTP/HTTPS exchanges, shared with the dedicated HTTPS page.</summary>
    public static readonly ObservableCollection<HttpExchange> SharedExchanges = new();

    private bool _running;

    public NetCaptureView()
    {
        InitializeComponent();
        SessionGrid.ItemsSource = _sessions;
        App.Instance.Capture.Updated += OnSessionsUpdated;
        Unloaded += (_, _) => App.Instance.Capture.Updated -= OnSessionsUpdated;
    }

    private void OnSessionsUpdated(object? sender, IReadOnlyList<CaptureSession> sessions)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_running) return;
            string filter = FilterBox.Text?.Trim() ?? string.Empty;
            _sessions.Clear();
            foreach (var session in sessions.OrderByDescending(s => s.Time).Take(500))
            {
                if (filter.Length > 0 &&
                    session.Process.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    session.Remote.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    !session.LocalPort.ToString().Contains(filter))
                {
                    continue;
                }
                _sessions.Add(session);
            }
            CaptureStatus.Text = $"抓取中 · {_sessions.Count} 个会话";
        });
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        _running = true;
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        App.Instance.Capture.Start();
        CaptureStatus.Text = "抓取中…";

        var proxy = App.Instance.Proxy;
        if (proxy != null)
        {
            proxy.ExchangeCaptured -= OnExchangeCaptured;
            proxy.ExchangeCaptured += OnExchangeCaptured;
        }
    }

    private void OnExchangeCaptured(object? sender, HttpExchange exchange)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SharedExchanges.Insert(0, exchange);
            while (SharedExchanges.Count > 300) SharedExchanges.RemoveAt(SharedExchanges.Count - 1);
        });
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _running = false;
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        CaptureStatus.Text = $"已停止 · 保留 {_sessions.Count} 个会话";
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _sessions.Clear();
        SharedExchanges.Clear();
        App.Instance.Capture.Clear();
        CaptureStatus.Text = "已清空";
    }

    private void OnFilter(object sender, TextChangedEventArgs e)
    {
        if (!_running) return;
        OnSessionsUpdated(null, App.Instance.Capture.Sessions);
    }

    /// <summary>Exports session metadata (no payloads) as a HAR-shaped JSON file.</summary>
    private void OnExportSessionsHar(object sender, RoutedEventArgs e)
    {
        if (_sessions.Count == 0)
        {
            MessageBox.Show("暂无可导出的会话，请先开始抓取。", "NetCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"nettoolkits-sessions-{DateTime.Now:yyyyMMdd-HHmm}.har",
            Filter = "HAR 文件 (*.har)|*.har|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var har = new
            {
                log = new
                {
                    version = "1.2",
                    creator = new { name = "NetToolkits", version = App.Version },
                    comment = "只包含会话元数据，未记录载荷",
                    entries = _sessions.Select(session => new
                    {
                        startedDateTime = session.Time.ToUniversalTime().ToString("o"),
                        time = 0,
                        request = new
                        {
                            method = session.Protocol,
                            url = $"{session.Protocol}://{session.Remote}",
                            headersText = $"进程: {session.Process}\n本地端口: {session.LocalPort}\n状态: {session.State}",
                            bodySize = session.BytesOut,
                        },
                        response = new
                        {
                            status = 0,
                            headersText = session.State,
                            bodySize = session.BytesIn,
                        },
                    }).ToList(),
                },
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(har, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(true));
            CaptureStatus.Text = "已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
