using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NetToolkits.Services.NetCapture;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

/// <summary>Dedicated HTTPS unpacking page: local CA, inspection proxy and decoded exchanges.</summary>
public partial class CaptureHttpsView : UserControl
{
    private readonly ObservableCollection<HttpExchange> _exchanges = new();

    public CaptureHttpsView()
    {
        InitializeComponent();
        ExchangeGrid.ItemsSource = _exchanges;
        Loaded += (_, _) =>
        {
            RefreshProxyState();
            RefreshCertificateState();
            DetectSystemProxy();
            // Default to a free port: a system service holding 8899 must not silently break capture.
            if (string.IsNullOrWhiteSpace(PortBox.Text))
            {
                PortBox.Text = NetToolkits.Services.NetCapture.PortInspector.SuggestFree(8899).ToString();
            }
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured += OnExchangeCaptured;
        };
        Unloaded += (_, _) =>
        {
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
        };
    }

    private void OnExchangeCaptured(object? sender, HttpExchange exchange)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnExchangeCaptured(sender, exchange));
            return;
        }
        _exchanges.Add(exchange);
        while (_exchanges.Count > 500) _exchanges.RemoveAt(0);
        FooterLine.Text = $"已解包 {_exchanges.Count} 个请求（仅保存在内存中）" + (App.Instance.Proxy?.LastProblem is string p && p.Length > 0 ? " · 最近问题：" + p : string.Empty);
        LastProblemText.Text = App.Instance.Proxy?.LastProblem ?? string.Empty;
    }

    /// <summary>Reads the WinINET proxy setting so the user can see why traffic bypasses us.</summary>
    private void DetectSystemProxy()
    {
        string? system = SystemProxyReader.Current();
        if (string.IsNullOrEmpty(system))
        {
            UpstreamHint.Text = "系统未设置代理，直连即可";
            return;
        }
        UpstreamHint.Text = "系统代理：" + system + "（浏览器流量走这里，不经过本工具）";
        UpstreamBox.Text = system;
    }

    private void OnUseSystemProxy(object sender, RoutedEventArgs e)
    {
        string? system = SystemProxyReader.Current();
        if (string.IsNullOrEmpty(system))
        {
            UpstreamHint.Text = "系统未设置代理；" + PortBox.Text + " 端口留空上游即直连";
            UpstreamBox.Text = string.Empty;
            return;
        }
        UpstreamBox.Text = system;
        UpstreamHint.Text = "已填入系统代理，启动后请求将经它转发";
    }
    private void RefreshProxyState()
    {
        bool running = App.Instance.Proxy != null;
        ProxyButton.Content = running ? "停止本地代理" : "启动本地代理";
        ProxyStatus.Text = running ? "本地代理已启动：127.0.0.1:" + PortBox.Text : "本地代理未启动";
    }

    private void RefreshCertificateState()
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            ProxyStatus.Text = ca.Exists
                ? (ca.IsInstalledTrusted()
                    ? $"根证书已安装（有效期至 {ca.NotAfter:yyyy-MM-dd}），用完后请卸载"
                    : "根证书已生成，尚未安装到受信任根")
                : "尚未生成根证书";
        }
        catch
        {
            ProxyStatus.Text = "证书状态未知";
        }
    }

    private void OnToggleProxy(object sender, RoutedEventArgs e)
    {
        bool enable = App.Instance.Proxy == null;
        int port = int.TryParse(PortBox.Text, out int parsed) && parsed > 1024 && parsed < 65535 ? parsed : 8899;
        string upstream = UpstreamBox.Text?.Trim() ?? string.Empty;
        bool ok = App.Instance.ToggleProxy(enable, port, out string message);
        if (App.Instance.Proxy != null) App.Instance.Proxy.Upstream = upstream.Length == 0 ? null : upstream;
        RefreshProxyState();
        if (!string.IsNullOrEmpty(message)) ProxyStatus.Text = message;
        if (enable && !ok)
        {
            // Show the failure prominently and offer a free port instead of pretending to run.
            ProxyButton.Content = "启动本地代理";
            int free = NetToolkits.Services.NetCapture.PortInspector.SuggestFree(port + 1);
            ProxyStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            ProxyStatus.Text = message + (free != port + 1 ? $"（例如 {free}）" : string.Empty);
            PortBox.Text = free.ToString();
            return;
        }
        ProxyStatus.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        if (ok && App.Instance.Proxy != null)
        {
            App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
            App.Instance.Proxy.ExchangeCaptured += OnExchangeCaptured;
        }
    }

    private void OnCreateCa(object sender, RoutedEventArgs e)
    {
        try
        {
            var ca = App.Instance.CertificateAuthority;
            ca.EnsureCreated();
            RefreshCertificateState();
            ProxyStatus.Text += " · 文件：" + ca.CertificatePath;
        }
        catch (Exception ex)
        {
            ProxyStatus.Text = "生成失败：" + ex.Message;
        }
    }

    private void OnInstallCa(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "安装后本机受信任的根证书会包含 NetToolkits 的本地 CA，任何持有其私钥的程序理论上都能解密本机 HTTPS。\n\n确定要安装吗？",
                "安装根证书", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        bool ok = App.Instance.CertificateAuthority.InstallTrusted();
        RefreshCertificateState();
        ProxyStatus.Text = ok ? "已安装到当前用户的受信任根证书" : "安装失败（可能被系统策略阻止）";
    }

    private void OnRemoveCa(object sender, RoutedEventArgs e)
    {
        bool ok = App.Instance.CertificateAuthority.RemoveTrusted();
        RefreshCertificateState();
        ProxyStatus.Text = ok ? "已从受信任根证书中移除" : "移除失败，请手动在证书管理器中删除";
    }

    private void OnClearExchange(object sender, RoutedEventArgs e)
    {
        _exchanges.Clear();
        FooterLine.Text = "已清空本次解包记录。";
    }

    private void OnExchangeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ExchangeGrid.SelectedItem is not HttpExchange exchange)
        {
            RequestHeaders.Text = ResponseHeaders.Text = RequestBody.Text = ResponseBody.Text = string.Empty;
            return;
        }
        RequestHeaders.Text = exchange.RequestHeaders;
        ResponseHeaders.Text = exchange.ResponseHeaders;
        RequestBody.Text = string.IsNullOrEmpty(exchange.RequestBody) ? "（无请求体）" : exchange.RequestBody;
        ResponseBody.Text = string.IsNullOrEmpty(exchange.ResponseBody) ? "（无响应体）" : exchange.ResponseBody;
    }

    private void OnExportHar(object sender, RoutedEventArgs e)
    {
        if (_exchanges.Count == 0)
        {
            MessageBox.Show("暂无可导出的解密记录。请先启动本地代理，并把应用指向 127.0.0.1 端口。", "NetCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"nettoolkits-{DateTime.Now:yyyyMMdd-HHmm}.har",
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
                    entries = _exchanges.Select(exchange => new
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
                    }).ToList(),
                },
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(har, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(true));
            FooterLine.Text = "已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
