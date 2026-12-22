using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetToolkits.Services.NetCapture;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

/// <summary>NetCapture module: session metadata plus optional HTTPS header inspection.</summary>
public partial class NetCaptureView : UserControl
{
    private readonly ObservableCollection<CaptureSession> _sessions = new();
    private readonly ObservableCollection<HttpExchange> _exchanges = new();
    private bool _running;

    public NetCaptureView()
    {
        InitializeComponent();
        SessionGrid.ItemsSource = _sessions;
        ExchangeGrid.ItemsSource = _exchanges;
        App.Instance.Capture.Updated += OnSessionsUpdated;
        Loaded += (_, _) => RefreshCertificateState();
        Unloaded += (_, _) => App.Instance.Capture.Updated -= OnSessionsUpdated;
    }

    private void OnSessionsUpdated(object? sender, IReadOnlyList<CaptureSession> sessions)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_running) return;
            string filter = FilterBox.Text?.Trim() ?? string.Empty;
            _sessions.Clear();
            foreach (var session in sessions)
            {
                if (filter.Length > 0 &&
                    !session.Process.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !session.Remote.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !session.RemotePort.ToString().Contains(filter))
                {
                    continue;
                }
                _sessions.Add(session);
                if (_sessions.Count >= 500) break;
            }
            CaptureStatus.Text = $"抓取中 · {_sessions.Count} 个会话（仅元数据）";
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
            _exchanges.Insert(0, exchange);
            while (_exchanges.Count > 300) _exchanges.RemoveAt(_exchanges.Count - 1);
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
        _exchanges.Clear();
        App.Instance.Capture.Clear();
        CaptureStatus.Text = "已清空";
    }

    private void OnFilter(object sender, TextChangedEventArgs e)
    {
        if (!_running) return;
        OnSessionsUpdated(null, App.Instance.Capture.Sessions);
    }

    private void OnExchangeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ExchangeGrid.SelectedItem is not HttpExchange exchange)
        {
            RequestHeaders.Text = ResponseHeaders.Text = RequestBody.Text = ResponseBody.Text = TlsInfo.Text = string.Empty;
            return;
        }
        RequestHeaders.Text = exchange.RequestHeaders;
        ResponseHeaders.Text = exchange.ResponseHeaders;
        RequestBody.Text = string.IsNullOrEmpty(exchange.RequestBody) ? "（无请求体）" : exchange.RequestBody;
        ResponseBody.Text = string.IsNullOrEmpty(exchange.ResponseBody) ? "（无响应体）" : exchange.ResponseBody;
        TlsInfo.Text = exchange.TlsInfo + (string.IsNullOrEmpty(exchange.ContentType) ? string.Empty : " · " + exchange.ContentType);
    }

    // ---------------- HTTPS inspection ----------------

    private void OnToggleProxy(object sender, RoutedEventArgs e)
    {
        bool enable = App.Instance.Proxy == null;
        int port = int.TryParse(PortBox.Text, out int parsed) && parsed > 1024 && parsed < 65535 ? parsed : 8899;
        bool ok = App.Instance.ToggleProxy(enable, port, out string message);
        ProxyButton.Content = App.Instance.Proxy != null ? "停止本地代理" : "启动本地代理";
        CaStatus.Text = message;
        if (ok && App.Instance.Proxy != null)
        {
            App.Instance.Proxy.ExchangeCaptured += OnExchangeCaptured;
        }
    }

    private void RefreshCertificateState()
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            if (ca.Exists)
            {
                bool trusted = ca.IsInstalledTrusted();
                CaStatus.Text = trusted
                    ? $"根证书已安装（有效期至 {ca.NotAfter:yyyy-MM-dd}），用完后请卸载"
                    : "根证书已生成，尚未安装到受信任根";
            }
            else
            {
                CaStatus.Text = "尚未生成根证书";
            }
        }
        catch
        {
            CaStatus.Text = "证书状态未知";
        }
    }

    private void OnCreateCa(object sender, RoutedEventArgs e)
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            ca.EnsureCreated();
            RefreshCertificateState();
            CaStatus.Text += " · 文件：" + ca.CertificatePath;
        }
        catch (Exception ex)
        {
            CaStatus.Text = "生成失败：" + ex.Message;
        }
    }

    private void OnInstallCa(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "安装后本机受信任的根证书会包含 NetToolkits 的本地 CA，任何持有其私钥的程序理论上都能解密本机 HTTPS。\n\n确定要安装吗？",
                "安装根证书", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        bool ok = App.Instance.CertificateAuthority.InstallTrusted();
        RefreshCertificateState();
        CaStatus.Text = ok ? "已安装到当前用户的受信任根证书" : "安装失败（可能被系统策略阻止）";
    }

    private void OnRemoveCa(object sender, RoutedEventArgs e)
    {
        bool ok = App.Instance.CertificateAuthority.RemoveTrusted();
        RefreshCertificateState();
        CaStatus.Text = ok ? "已从受信任根证书中移除" : "移除失败，请手动在证书管理器中删除";
    }

    // ---------------- export ----------------

    private void OnExportHar(object sender, RoutedEventArgs e)
    {
        if (_exchanges.Count == 0)
        {
            MessageBox.Show("暂无可导出的解密记录。请先启动本地代理，并把应用指向 127.0.0.1 端口。", "NetCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            FileName = $"NetToolkits-capture-{DateTime.Now:yyyyMMdd-HHmm}.har",
            Filter = "HAR 文件|*.har|JSON 文件|*.json",
        };
        if (dialog.ShowDialog() != true) return;
        if (MessageBox.Show("导出的文件包含未加密的请求头与目标地址，请妥善保管。继续导出？", "确认导出",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var entries = _exchanges.Select(exchange => new
        {
            startedDateTime = exchange.Time.ToUniversalTime().ToString("o"),
            time = 0,
            request = new
            {
                method = exchange.Method,
                url = $"https://{exchange.Host}{exchange.Path}",
                headersText = exchange.RequestHeaders,
                bodySize = exchange.RequestLength,
                postData = new { mimeType = exchange.ContentType, text = exchange.RequestBody },
            },
            response = new
            {
                status = exchange.Status,
                headersText = exchange.ResponseHeaders,
                bodySize = exchange.ResponseLength,
                content = new { mimeType = exchange.ContentType, size = exchange.ResponseLength, text = exchange.ResponseBody },
            },
            _tls = exchange.TlsInfo,
        }).ToList();

        var json = JsonSerializer.Serialize(new
        {
            log = new
            {
                version = "1.2",
                creator = new { name = "NetToolkits NetCapture", version = App.Version },
                entries,
            },
        }, new JsonSerializerOptions { WriteIndented = true });

        try
        {
            File.WriteAllText(dialog.FileName, json, new UTF8Encoding(true));
            CaStatus.Text = "已导出：" + dialog.FileName;
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(dialog.FileName)!) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CaStatus.Text = "导出失败：" + ex.Message;
        }
    }
}
